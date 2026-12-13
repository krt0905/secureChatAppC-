using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Chat.Client.Infrastructure;
using Chat.Server;
using Chat.Server.Core.Files;
using Chat.Server.FileTransfer;
using Chat.Server.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Chat.Client.Tests;

/// <summary>
/// M6-T2d-3 (Phase B) loopback tests for the DOWNLOAD integration:
/// the REAL <see cref="FileTransferClient.DownloadStreamAsync"/>
/// against the REAL <see cref="AttachmentTransferServer"/> over an
/// in-memory TLS loopback, with a temp-directory
/// <see cref="FileSystemAttachmentStorage"/>.
///
/// Covers the Phase B matrix:
/// - Happy path: upload a small PDF, then download it back and verify
///   content type + byte-for-byte round trip (PRIVATE scope; the fake
///   authorization service is scope-agnostic — real PRIVATE/GROUP
///   boundary logic is covered by AttachmentTokenAuthorizationTests).
/// - Missing stored file → rejected, target untouched.
/// - Wrong-kind token (avatar "download" token for
///   "attachment_download") → rejected.
/// - Replayed download token → second attempt rejected.
/// - Expired download token → rejected.
/// - GROUP-scope download allowed (fake auth) with observed
///   authorization call.
/// - Interrupted download: a failing target stream makes the copy
///   throw; the method never reports success and the caller discards
///   the partial bytes (contract of DownloadStreamAsync).
///
/// No database. Every awaited operation is timeout-bounded so a
/// failure fails fast instead of hanging (testing rules).
/// </summary>
public sealed class AttachmentDownloadLoopbackTests : IDisposable
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);

    private readonly string _attachmentRoot = Path.Combine(
        Path.GetTempPath(),
        "securechat-tests",
        $"attach-download-{Guid.NewGuid():N}");

    private readonly FileSystemAttachmentStorage _storage;
    private readonly FileTransferTokenService _tokens = new();
    private readonly FakeAttachmentAuthorizationService _authorization = new();
    private readonly AttachmentTransferServer _server;

    public AttachmentDownloadLoopbackTests()
    {
        _storage = new FileSystemAttachmentStorage(_attachmentRoot);
        _server = AttachmentTransferServer.CreateForTests(
            _tokens,
            _storage,
            NullLogger<AttachmentTransferServer>.Instance,
            _authorization);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_attachmentRoot))
                Directory.Delete(_attachmentRoot, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    // ------------------------------------------------------------------
    // Happy path: upload → download round trip
    // ------------------------------------------------------------------

    [Fact]
    public async Task DownloadStream_HappyPath_RoundTripsContentAndType()
    {
        byte[] content = MakePdfBytes(256 * 1024);

        // 1. Upload a small PDF through the real streaming path.
        string uploadToken = IssueUploadToken("alice");

        (FileTransferClient uploader, AttachmentLoopbackServer server1) =
            await ConnectAsync();

        string storageName;
        try
        {
            using var source = new MemoryStream(content);
            Assert.True(await uploader
                .UploadStreamAsync(uploadToken, source, content.Length)
                .WaitAsync(TestTimeout));
        }
        finally
        {
            await uploader.DisposeAsync();
            await server1.DisposeAsync();
        }

        // 2. Resolve the promoted storage name (server-generated).
        string[] promoted = Directory.GetFiles(
            _attachmentRoot, "*", SearchOption.AllDirectories)
            .Where(p => !p.Contains("staging"))
            .ToArray();
        Assert.Single(promoted);
        storageName = Path.GetFileName(promoted[0]);

        // 3. Download it back with a claim-bound download ticket whose
        //    authorization resolves to that storage name.
        _authorization.DownloadStorageName = storageName;

        string downloadToken = _tokens
            .IssueAttachment(
                "alice",
                FileTransferTokenService.KindAttachmentDownload,
                AttachmentTransferClaims.ForDownload(
                    conversationId: 1,
                    messageId: 42,
                    originalFileName: "doc.pdf",
                    contentType: "application/pdf",
                    sizeBytes: content.Length,
                    storageName))
            .Token;

        (FileTransferClient downloader, AttachmentLoopbackServer server2) =
            await ConnectAsync();

        try
        {
            using var target = new MemoryStream();

            (string ContentType, long BytesWritten)? result = await downloader
                .DownloadStreamAsync(downloadToken, target)
                .WaitAsync(TestTimeout);

            Assert.NotNull(result);
            Assert.Equal("application/pdf", result.Value.ContentType);
            Assert.Equal(content.Length, result.Value.BytesWritten);
            Assert.Equal(content, target.ToArray());

            // The authorization recheck ran exactly once for the
            // download (transfer-start linearization point).
            Assert.Equal(1, _authorization.DownloadCalls);
        }
        finally
        {
            await downloader.DisposeAsync();
            await server2.DisposeAsync();
        }
    }

    [Fact]
    public async Task DownloadStream_MissingStoredFile_Rejected_TargetUntouched()
    {
        // Valid-format storage name (32 hex + approved extension) that
        // does not exist on disk: authorization allows it, but the
        // storage open must fail closed.
        string missingStorageName = new string('c', 32) + ".pdf";

        _authorization.DownloadStorageName = missingStorageName;

        string token = IssueDownloadToken("alice", messageId: 7, missingStorageName);

        (FileTransferClient client, AttachmentLoopbackServer server) =
            await ConnectAsync();

        try
        {
            using var target = new MemoryStream();

            var result = await client
                .DownloadStreamAsync(token, target)
                .WaitAsync(TestTimeout);

            Assert.Null(result);
            Assert.Equal(0, target.Length);
        }
        finally
        {
            await client.DisposeAsync();
            await server.DisposeAsync();
        }
    }

    [Fact]
    public async Task DownloadStream_WrongKindToken_Rejected()
    {
        // Avatar-kind "download" token used on the attachment download
        // path: kind validation must reject it before any byte flows.
        string token = _tokens
            .Issue("alice", FileTransferTokenService.KindDownload)
            .Token;

        (FileTransferClient client, AttachmentLoopbackServer server) =
            await ConnectAsync();

        try
        {
            using var target = new MemoryStream();

            var result = await client
                .DownloadStreamAsync(token, target)
                .WaitAsync(TestTimeout);

            Assert.Null(result);
            Assert.Equal(0, target.Length);
            Assert.Equal(0, _authorization.DownloadCalls);
        }
        finally
        {
            await client.DisposeAsync();
            await server.DisposeAsync();
        }
    }

    [Fact]
    public async Task DownloadStream_ReplayedToken_SecondAttemptRejected()
    {
        byte[] content = MakePdfBytes(64 * 1024);

        // Upload once so a real stored file exists.
        string storageName = await UploadAsync("alice", content);

        _authorization.DownloadStorageName = storageName;

        string token = IssueDownloadToken("alice", messageId: 11, storageName);

        // First use succeeds.
        (FileTransferClient first, AttachmentLoopbackServer server1) =
            await ConnectAsync();

        try
        {
            using var target1 = new MemoryStream();
            Assert.NotNull(await first
                .DownloadStreamAsync(token, target1)
                .WaitAsync(TestTimeout));
        }
        finally
        {
            await first.DisposeAsync();
            await server1.DisposeAsync();
        }

        // Replay on a fresh connection is rejected (single-use gate).
        (FileTransferClient second, AttachmentLoopbackServer server2) =
            await ConnectAsync();

        try
        {
            using var target2 = new MemoryStream();

            var result = await second
                .DownloadStreamAsync(token, target2)
                .WaitAsync(TestTimeout);

            Assert.Null(result);
            Assert.Equal(0, target2.Length);
        }
        finally
        {
            await second.DisposeAsync();
            await server2.DisposeAsync();
        }
    }

    [Fact]
    public async Task DownloadStream_ExpiredToken_Rejected()
    {
        // Token service with a 1-second lifetime.
        var tokens = new FileTransferTokenService(TimeSpan.FromSeconds(1));

        var storage = new FileSystemAttachmentStorage(_attachmentRoot);
        var server = new AttachmentTransferServer(
            tokens,
            storage,
            NullLogger<AttachmentTransferServer>.Instance,
            new FakeAttachmentAuthorizationService());

        string token = tokens
            .IssueAttachment(
                "alice",
                FileTransferTokenService.KindAttachmentDownload,
                AttachmentTransferClaims.ForDownload(
                    1, 42, "doc.pdf", "application/pdf", 1024,
                    new string('d', 32) + ".pdf"))
            .Token;

        (FileTransferClient client, AttachmentLoopbackServer loopback) =
            await ConnectAsync(server);

        try
        {
            await Task.Delay(1100);

            using var target = new MemoryStream();

            var result = await client
                .DownloadStreamAsync(token, target)
                .WaitAsync(TestTimeout);

            Assert.Null(result);
            Assert.Equal(0, target.Length);
        }
        finally
        {
            await client.DisposeAsync();
            await loopback.DisposeAsync();
        }
    }

    [Fact]
    public async Task DownloadStream_GroupScope_Allowed_WithAuthorizationCall()
    {
        // GROUP-scope download: the fake authorization service is
        // scope-agnostic, so "Allowed" models an active member with
        // history access. The real group boundary logic (membership,
        // history-access cutoff vs message creation time) is covered
        // by AttachmentTokenAuthorizationTests; this test verifies the
        // transport honors an allowed GROUP download end-to-end.
        byte[] content = MakePdfBytes(32 * 1024);
        string storageName = await UploadAsync("alice", content);

        _authorization.DownloadStorageName = storageName;

        // messageId 999 stands in for a group attachment message.
        string token = IssueDownloadToken("alice", messageId: 999, storageName);

        (FileTransferClient client, AttachmentLoopbackServer server) =
            await ConnectAsync();

        try
        {
            using var target = new MemoryStream();

            var result = await client
                .DownloadStreamAsync(token, target)
                .WaitAsync(TestTimeout);

            Assert.NotNull(result);
            Assert.Equal("application/pdf", result.Value.ContentType);
            Assert.Equal(content.Length, result.Value.BytesWritten);
            Assert.Equal(content, target.ToArray());

            Assert.Equal(1, _authorization.DownloadCalls);
            Assert.Contains(
                "download:alice:999",
                _authorization.CallOrder);
        }
        finally
        {
            await client.DisposeAsync();
            await server.DisposeAsync();
        }
    }

    [Fact]
    public async Task DownloadStream_InterruptedCopy_NeverReportsSuccess()
    {
        // A target stream that accepts a few bytes then fails: the
        // chunked copy must surface the failure (no silent partial
        // success) and the method must throw — the caller's contract
        // is to discard everything written so far.
        byte[] content = MakePdfBytes(512 * 1024);
        string storageName = await UploadAsync("alice", content);

        _authorization.DownloadStorageName = storageName;

        string token = IssueDownloadToken("alice", messageId: 5, storageName);

        (FileTransferClient client, AttachmentLoopbackServer server) =
            await ConnectAsync();

        try
        {
            using var target = new FailingTargetStream(failAfterBytes: 64 * 1024);

            await Assert.ThrowsAnyAsync<Exception>(
                () => client
                    .DownloadStreamAsync(token, target)
                    .WaitAsync(TestTimeout));
        }
        finally
        {
            await client.DisposeAsync();
            await server.DisposeAsync();
        }
    }

    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    private string IssueUploadToken(string username)
        => _tokens.IssueAttachment(
            username,
            FileTransferTokenService.KindAttachmentUpload,
            AttachmentTransferClaims.ForUpload(
                conversationId: 1,
                operationId: Guid.NewGuid(),
                originalFileName: "doc.pdf",
                contentType: ".pdf",
                declaredSizeBytes: 1024)).Token;

    private string IssueDownloadToken(
        string username,
        long messageId,
        string storageName)
        => _tokens.IssueAttachment(
            username,
            FileTransferTokenService.KindAttachmentDownload,
            AttachmentTransferClaims.ForDownload(
                conversationId: 1,
                messageId,
                "doc.pdf",
                "application/pdf",
                sizeBytes: 1024,
                storageName)).Token;

    /// <summary>
    /// Uploads <paramref name="content"/> through the real streaming
    /// path and returns the promoted storage name.
    /// </summary>
    private async Task<string> UploadAsync(string username, byte[] content)
    {
        string token = IssueUploadToken(username);

        (FileTransferClient client, AttachmentLoopbackServer server) =
            await ConnectAsync();

        try
        {
            using var source = new MemoryStream(content);

            Assert.True(await client
                .UploadStreamAsync(token, source, content.Length)
                .WaitAsync(TestTimeout));
        }
        finally
        {
            await client.DisposeAsync();
            await server.DisposeAsync();
        }

        string[] promoted = Directory.GetFiles(
            _attachmentRoot, "*", SearchOption.AllDirectories)
            .Where(p => !p.Contains("staging"))
            .ToArray();

        Assert.Single(promoted);
        return Path.GetFileName(promoted[0]);
    }

    private async Task<(FileTransferClient Client, AttachmentLoopbackServer Server)>
        ConnectAsync()
        => await ConnectAsync(_server);

    private async Task<(FileTransferClient Client, AttachmentLoopbackServer Server)>
        ConnectAsync(AttachmentTransferServer transferServer)
    {
        var server = new AttachmentLoopbackServer(transferServer);
        await server.StartAsync();

        Task acceptTask = server.AcceptAndAuthenticateAsync(TestTimeout);

        string pin = DevCertificatePinning.ComputeSha256Fingerprint(
            server.Certificate);

        var client = new FileTransferClient(pin);
        await client.ConnectAsync("127.0.0.1", server.Port)
            .WaitAsync(TestTimeout);

        await acceptTask.WaitAsync(TestTimeout);

        return (client, server);
    }

    private static byte[] MakePdfBytes(int length)
    {
        byte[] bytes = new byte[length];
        ReadOnlySpan<byte> header = "%PDF-1.4\n"u8;
        header.CopyTo(bytes);
        new Random(length).NextBytes(bytes.AsSpan(header.Length));
        return bytes;
    }

    /// <summary>
    /// Writable stream that throws once more than
    /// <see cref="_failAfterBytes"/> have been written — models a disk
    /// failure mid-download.
    /// </summary>
    private sealed class FailingTargetStream(int failAfterBytes) : Stream
    {
        private long _written;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _written;
        public override long Position
        {
            get => _written;
            set => throw new NotSupportedException();
        }

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new IOException("Simulated disk failure.");

        public override async Task WriteAsync(
            byte[] buffer, int offset, int count,
            CancellationToken cancellationToken)
        {
            _written += count;

            if (_written > failAfterBytes)
            {
                throw new IOException("Simulated disk failure.");
            }

            await Task.CompletedTask;
        }

        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();
        public override void SetLength(long value) =>
            throw new NotSupportedException();
    }

    /// <summary>
    /// Minimal TLS loopback host for the AttachmentTransferServer
    /// (same pattern as AttachmentTransferLoopbackTests).
    /// </summary>
    private sealed class AttachmentLoopbackServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly AttachmentTransferServer _transfer;
        private readonly List<TcpClient> _clients = [];
        private readonly List<SslStream> _streams = [];
        private readonly X509Certificate2 _certificate;

        public int Port { get; private set; }

        public X509Certificate2 Certificate => _certificate;

        public AttachmentLoopbackServer(AttachmentTransferServer transfer)
        {
            _transfer = transfer;
            _certificate = CreateLoopbackCertificate();
            _listener = new TcpListener(IPAddress.Loopback, 0);
        }

        public Task StartAsync()
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            return Task.CompletedTask;
        }

        public async Task AcceptAndAuthenticateAsync(TimeSpan timeout)
        {
            TcpClient client = await _listener.AcceptTcpClientAsync()
                .WaitAsync(timeout);
            _clients.Add(client);

            var tls = new SslStream(
                client.GetStream(), leaveInnerStreamOpen: false);
            _streams.Add(tls);

            await tls.AuthenticateAsServerAsync(
                new SslServerAuthenticationOptions
                {
                    ServerCertificate = _certificate,
                    EnabledSslProtocols =
                        SslProtocols.Tls12 | SslProtocols.Tls13,
                    ClientCertificateRequired = false
                }).WaitAsync(timeout);

            _ = _transfer.HandleConnectionAsync(tls, CancellationToken.None);
        }

        public async ValueTask DisposeAsync()
        {
            foreach (SslStream stream in _streams)
                stream.Dispose();

            foreach (TcpClient client in _clients)
                client.Dispose();

            _listener.Stop();
            await Task.CompletedTask;
        }
    }

    private static X509Certificate2 CreateLoopbackCertificate()
    {
        using RSA rsa = RSA.Create(2048);

        var request = new CertificateRequest(
            "CN=localhost",
            rsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);

        request.CertificateExtensions.Add(
            new X509BasicConstraintsExtension(false, false, 0, true));

        request.CertificateExtensions.Add(
            new X509EnhancedKeyUsageExtension(
                new OidCollection { new("1.3.6.1.5.5.7.3.1") },
                true));

        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        san.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(san.Build());

        X509Certificate2 created = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddMinutes(-5),
            DateTimeOffset.UtcNow.AddYears(1));

        byte[] pfx = created.Export(X509ContentType.Pfx);
        return new X509Certificate2(
            pfx,
            (string?)null,
            X509KeyStorageFlags.Exportable |
            X509KeyStorageFlags.MachineKeySet |
            X509KeyStorageFlags.PersistKeySet);
    }
}
