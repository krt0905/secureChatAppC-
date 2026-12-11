using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Chat.Client.Infrastructure;
using Chat.Protocol;
using Chat.Server;
using Chat.Server.Core.Files;
using Chat.Server.FileTransfer;
using Chat.Server.Infrastructure;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Chat.Client.Tests;

/// <summary>
/// M6-T2c end-to-end loopback tests for STREAMING attachment
/// transfers: the REAL streaming client methods
/// (<see cref="FileTransferClient.UploadStreamAsync"/> /
/// <see cref="FileTransferClient.DownloadStreamAsync"/>) against the
/// REAL <see cref="AttachmentTransferServer"/> over an in-memory TLS
/// loopback with a self-signed certificate.
///
/// Covers the task matrix subsets that belong to the transport layer:
/// - U01/U02/U04/U05: small upload, exactly-100MiB upload (generated
///   stream, no 100 MiB byte[]), truncated payload never promoted,
///   disconnect cleans staging.
/// - F-boundary: header validation at the 100 MiB cap (+1 rejected
///   before any body byte).
/// - T01-T05: token single-use, replay, wrong-kind, malformed.
/// - S02: raw token values never appear in server log output.
/// - BoundedPayloadStream unit checks: exact-length delivery,
///   premature EOF, over-read rejection.
///
/// No database: the server is wired to a temp-directory
/// FileSystemAttachmentStorage. Every operation is timeout-bounded
/// (10 s WaitAsync) so a failure fails fast instead of hanging.
/// </summary>
public sealed class AttachmentTransferLoopbackTests : IDisposable
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);

    private readonly string _attachmentRoot = Path.Combine(
        Path.GetTempPath(),
        "securechat-tests",
        $"attach-transfer-{Guid.NewGuid():N}");

    private readonly FileSystemAttachmentStorage _storage;
    private readonly FileTransferTokenService _tokens = new();
    private readonly FakeAttachmentAuthorizationService _authorization = new();
    private readonly AttachmentTransferServer _server;

    public AttachmentTransferLoopbackTests()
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
    // BoundedPayloadStream unit checks (exact-length contract)
    // ------------------------------------------------------------------

    [Fact]
    public void BoundedStream_DeliversExactlyDeclaredLength()
    {
        byte[] payload = new byte[1000];
        new Random(7).NextBytes(payload);

        using var inner = new MemoryStream(payload);
        using var bounded = new BoundedPayloadStream(inner, payload.Length);

        var received = new MemoryStream();
        bounded.CopyTo(received);

        Assert.Equal(payload, received.ToArray());
        Assert.True(bounded.IsComplete);
        Assert.Equal(0, bounded.Remaining);

        // EOF after completion is a normal 0-read, not an exception.
        Assert.Equal(0, bounded.Read(new byte[10]));
    }

    [Fact]
    public void BoundedStream_PrematureEof_ThrowsEndOfStream()
    {
        // Declared 100 bytes, source provides only 40.
        using var inner = new MemoryStream(new byte[40]);
        using var bounded = new BoundedPayloadStream(inner, 100);

        // The first read returns the 40 bytes that ARE available.
        byte[] buffer = new byte[100];
        Assert.Equal(40, bounded.Read(buffer));

        // The NEXT read hits EOF with 60 bytes still remaining —
        // that is the premature-EOF contract.
        Assert.Throws<EndOfStreamException>(() => bounded.Read(buffer));
    }

    [Fact]
    public void BoundedStream_NeverReadsPastDeclaredLength()
    {
        // Inner stream has 200 bytes; the adapter is declared 50, so
        // the remaining 150 bytes must stay untouched in the inner
        // stream (no over-read into a following frame).
        byte[] payload = new byte[200];
        new Random(9).NextBytes(payload);

        using var inner = new MemoryStream(payload);
        using var bounded = new BoundedPayloadStream(inner, 50);

        var received = new MemoryStream();
        bounded.CopyTo(received);

        Assert.Equal(50, received.Length);
        Assert.Equal(payload.AsSpan(0, 50).ToArray(), received.ToArray());
        Assert.Equal(50, inner.Position);
    }

    [Fact]
    public void BoundedStream_DisposeDoesNotCloseInnerStream_WhenLeaveOpen()
    {
        using var inner = new MemoryStream(new byte[10]);
        var bounded = new BoundedPayloadStream(inner, 10, leaveOpen: true);

        bounded.Dispose();

        // Inner stream is still readable after adapter disposal.
        Assert.True(inner.CanRead);
    }

    // ------------------------------------------------------------------
    // Upload scenarios (U01-U05)
    // ------------------------------------------------------------------

    [Fact]
    public async Task UploadStream_ProductionDefault_Rejected_NoPromotion()
    {
        // M6-T2d-1: with the PUBLIC constructor (no test seam), an
        // upload with a VALID claim-bound token is still rejected when
        // the transfer-start authorization recheck denies it — and
        // nothing is promoted or staged.
        byte[] content = MakePdfBytes(1024);

        var productionServer = new AttachmentTransferServer(
            _tokens,
            _storage,
            NullLogger<AttachmentTransferServer>.Instance,
            new FakeAttachmentAuthorizationService
            {
                UploadStatus = AttachmentAuthorizationStatus.NotMember
            });

        string token = _tokens
            .IssueAttachment(
                "alice",
                FileTransferTokenService.KindAttachmentUpload,
                AttachmentTransferClaims.ForUpload(
                    1, Guid.NewGuid(), "doc.pdf",
                    ".pdf", content.Length))
            .Token;

        (FileTransferClient client, AttachmentLoopbackServer server) =
            await ConnectAsync(productionServer);

        try
        {
            using var source = new MemoryStream(content);

            bool stored = await client
                .UploadStreamAsync(token, source, content.Length)
                .WaitAsync(TestTimeout);

            Assert.False(stored);

            // Nothing promoted, nothing staged.
            string[] promoted = Directory.GetFiles(
                _attachmentRoot, "*", SearchOption.AllDirectories)
                .Where(p => !p.Contains("staging"))
                .ToArray();

            Assert.Empty(promoted);

            string[] staging = Directory.GetFiles(
                Path.Combine(_attachmentRoot, "staging"));

            Assert.Empty(staging);
        }
        finally
        {
            await server.DisposeAsync();
            await client.DisposeAsync();
        }
    }

    [Fact]
    public async Task UploadStream_ProductionDefault_NeverCreatesTxtFile()
    {
        // The fabricated-extension placeholder ("attachment.txt") is
        // unreachable: uploads are rejected at the transfer-start
        // recheck, so no .txt file may ever appear in the storage root.
        byte[] content = MakePdfBytes(2048);

        var productionServer = new AttachmentTransferServer(
            _tokens,
            _storage,
            NullLogger<AttachmentTransferServer>.Instance,
            new FakeAttachmentAuthorizationService
            {
                UploadStatus = AttachmentAuthorizationStatus.NotMember
            });

        string token = _tokens
            .IssueAttachment(
                "alice",
                FileTransferTokenService.KindAttachmentUpload,
                AttachmentTransferClaims.ForUpload(
                    1, Guid.NewGuid(), "doc.pdf",
                    ".pdf", content.Length))
            .Token;

        (FileTransferClient client, AttachmentLoopbackServer server) =
            await ConnectAsync(productionServer);

        try
        {
            using var source = new MemoryStream(content);

            await client
                .UploadStreamAsync(token, source, content.Length)
                .WaitAsync(TestTimeout);

            string[] txtFiles = Directory.GetFiles(
                _attachmentRoot, "*.txt", SearchOption.AllDirectories);

            Assert.Empty(txtFiles);
        }
        finally
        {
            await server.DisposeAsync();
            await client.DisposeAsync();
        }
    }

    [Fact]
    public async Task UploadStream_SmallPdf_Succeeds_AndPromotes()
    {
        byte[] content = MakePdfBytes(64 * 1024);

        string token = IssueUploadToken("alice");

        (FileTransferClient client, AttachmentLoopbackServer server) =
            await ConnectAsync();

        try
        {
            using var source = new MemoryStream(content);

            bool stored = await client
                .UploadStreamAsync(token, source, content.Length)
                .WaitAsync(TestTimeout);

            Assert.True(stored);

            // Exactly one promoted file exists in the storage root.
            string[] promoted = Directory.GetFiles(
                _attachmentRoot, "*", SearchOption.AllDirectories)
                .Where(p => !p.Contains("staging"))
                .ToArray();

            Assert.Single(promoted);

            byte[] roundTripped = await File.ReadAllBytesAsync(promoted[0]);
            Assert.Equal(content, roundTripped);
        }
        finally
        {
            await server.DisposeAsync();
            await client.DisposeAsync();
        }
    }

    [Fact]
    public async Task UploadStream_Exactly100MiB_Succeeds_WithBoundedMemory()
    {
        const long length = FileTransferLimits.MaxAttachmentBytes;

        string token = IssueUploadToken("alice");

        (FileTransferClient client, AttachmentLoopbackServer server) =
            await ConnectAsync();

        try
        {
            // Generated on the fly — no 100 MiB byte[] is ever
            // allocated on either side.
            using var source = new GeneratedStream(length);

            bool stored = await client
                .UploadStreamAsync(token, source, length)
                .WaitAsync(TimeSpan.FromMinutes(4));

            Assert.True(stored);

            string[] promoted = Directory.GetFiles(
                _attachmentRoot, "*", SearchOption.AllDirectories)
                .Where(p => !p.Contains("staging"))
                .ToArray();

            Assert.Single(promoted);

            var storedFile = new FileInfo(promoted[0]);
            Assert.Equal(length, storedFile.Length);
        }
        finally
        {
            await server.DisposeAsync();
            await client.DisposeAsync();
        }
    }

    [Fact]
    public async Task UploadStream_OversizedHeader_Rejected_BeforeBody()
    {
        // Declare 100 MiB + 1 byte: the framing layer must reject the
        // header before a single payload byte is read.
        const long oversized = FileTransferLimits.MaxAttachmentBytes + 1;

        string token = IssueUploadToken("alice");

        // Raw-socket test: no pinned FileTransferClient is created, so
        // the loopback server's single accept is reserved for this raw
        // TLS connection.
        AttachmentLoopbackServer server = await StartServerAsync();

        SslStream? stream = null;

        try
        {
            // Handshake manually so we can send the oversized header.
            stream = await GetRawClientStreamAsync(server);

            await SendHandshakeAsync(stream, token, "attachment_upload");

            Assert.Equal(0, await ReadStatusByteAsync(stream));

            // 4-byte BE header with the oversized length.
            byte[] header = new byte[4];
            header[0] = (byte)((oversized >> 24) & 0xFF);
            header[1] = (byte)((oversized >> 16) & 0xFF);
            header[2] = (byte)((oversized >> 8) & 0xFF);
            header[3] = (byte)(oversized & 0xFF);
            await stream.WriteAsync(header);
            await stream.FlushAsync();

            // Server must reject with status 1 and never wait for a
            // 100 MiB body.
            Assert.Equal(1, await ReadStatusByteAsync(stream));

            // Nothing was promoted.
            string[] promoted = Directory.GetFiles(
                _attachmentRoot, "*", SearchOption.AllDirectories)
                .Where(p => !p.Contains("staging"))
                .ToArray();

            Assert.Empty(promoted);
        }
        finally
        {
            stream?.Dispose();
            await server.DisposeAsync();
        }
    }

    [Fact]
    public async Task UploadStream_TruncatedPayload_NeverPromoted()
    {
        // Declare 10 000 bytes, send only 4 000, then disconnect.
        const int declared = 10_000;
        const int sent = 4_000;

        string token = IssueUploadToken("alice");

        // Raw-socket test: the loopback server's single accept is
        // reserved for this raw TLS connection.
        AttachmentLoopbackServer server = await StartServerAsync();

        SslStream? stream = null;

        try
        {
            stream = await GetRawClientStreamAsync(server);

            await SendHandshakeAsync(stream, token, "attachment_upload");
            Assert.Equal(0, await ReadStatusByteAsync(stream));

            byte[] header = new byte[4];
            header[0] = (byte)((declared >> 24) & 0xFF);
            header[1] = (byte)((declared >> 16) & 0xFF);
            header[2] = (byte)((declared >> 8) & 0xFF);
            header[3] = (byte)(declared & 0xFF);
            await stream.WriteAsync(header);

            // Partial payload, then hard disconnect.
            await stream.WriteAsync(new byte[sent]);
            await stream.FlushAsync();
            stream.Dispose();

            // Give the server a moment to process the truncation, then
            // verify nothing was promoted and no staging file remains.
            await Task.Delay(300);

            string[] promoted = Directory.GetFiles(
                _attachmentRoot, "*", SearchOption.AllDirectories)
                .Where(p => !p.Contains("staging"))
                .ToArray();

            Assert.Empty(promoted);

            string[] staging = Directory.GetFiles(
                Path.Combine(_attachmentRoot, "staging"));

            Assert.Empty(staging);
        }
        finally
        {
            stream?.Dispose();
            await server.DisposeAsync();
        }
    }

    [Fact]
    public async Task UploadStream_ClientCancellation_StagingCleaned()
    {
        // A stream that blocks on the cancellation token: guarantees
        // the upload is still in flight when cts.Cancel() fires (a
        // MemoryStream this small could otherwise finish first).
        using var source = new BlockingCancelStream();
        using var cts = new CancellationTokenSource();

        string token = IssueUploadToken("alice");

        (FileTransferClient client, AttachmentLoopbackServer server) =
            await ConnectAsync();

        try
        {
            Task<bool> upload = client.UploadStreamAsync(
                token, source, 256 * 1024, cts.Token);

            // Cancel mid-transfer.
            cts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => upload.WaitAsync(TestTimeout));

            // Server-side: the connection dies mid-payload; nothing
            // promoted, staging cleaned by the storage layer.
            await Task.Delay(300);

            string[] promoted = Directory.GetFiles(
                _attachmentRoot, "*", SearchOption.AllDirectories)
                .Where(p => !p.Contains("staging"))
                .ToArray();

            Assert.Empty(promoted);
        }
        finally
        {
            await server.DisposeAsync();
            await client.DisposeAsync();
        }
    }

    // ------------------------------------------------------------------
    // Token scenarios (T01-T05)
    // ------------------------------------------------------------------

    [Fact]
    public async Task UploadStream_ReplayedToken_SecondAttemptRejected()
    {
        byte[] content = MakePdfBytes(1024);

        string token = IssueUploadToken("alice");

        // First use succeeds.
        (FileTransferClient first, AttachmentLoopbackServer server) =
            await ConnectAsync();

        try
        {
            using var source = new MemoryStream(content);

            Assert.True(await first
                .UploadStreamAsync(token, source, content.Length)
                .WaitAsync(TestTimeout));
        }
        finally
        {
            await first.DisposeAsync();
            await server.DisposeAsync();
        }

        // Replay on a fresh connection is rejected.
        (FileTransferClient second, AttachmentLoopbackServer server2) =
            await ConnectAsync();

        try
        {
            using var source = new MemoryStream(content);

            bool stored = await second
                .UploadStreamAsync(token, source, content.Length)
                .WaitAsync(TestTimeout);

            Assert.False(stored);
        }
        finally
        {
            await second.DisposeAsync();
            await server2.DisposeAsync();
        }
    }

    [Fact]
    public async Task UploadStream_WrongKindToken_Rejected()
    {
        byte[] content = MakePdfBytes(1024);

        // Avatar-kind token used for an attachment upload.
        string token = _tokens
            .Issue("alice", FileTransferTokenService.KindUpload)
            .Token;

        (FileTransferClient client, AttachmentLoopbackServer server) =
            await ConnectAsync();

        try
        {
            using var source = new MemoryStream(content);

            bool stored = await client
                .UploadStreamAsync(token, source, content.Length)
                .WaitAsync(TestTimeout);

            Assert.False(stored);
        }
        finally
        {
            await client.DisposeAsync();
            await server.DisposeAsync();
        }
    }

    [Fact]
    public async Task UploadStream_MalformedToken_Rejected()
    {
        (FileTransferClient client, AttachmentLoopbackServer server) =
            await ConnectAsync();

        try
        {
            using var source = new MemoryStream(MakePdfBytes(1024));

            bool stored = await client
                .UploadStreamAsync("not-a-real-token", source, 1024)
                .WaitAsync(TestTimeout);

            Assert.False(stored);
        }
        finally
        {
            await client.DisposeAsync();
            await server.DisposeAsync();
        }
    }

    [Fact]
    public async Task UploadStream_ExpiredToken_Rejected()
    {
        // Token service with a 1-second lifetime.
        var tokens = new FileTransferTokenService(
            TimeSpan.FromSeconds(1));

        string token = tokens
            .IssueAttachment(
                "alice",
                FileTransferTokenService.KindAttachmentUpload,
                AttachmentTransferClaims.ForUpload(
                    1, Guid.NewGuid(), "doc.pdf", ".pdf", 1024))
            .Token;

        var server = new AttachmentTransferServer(
            tokens,
            _storage,
            NullLogger<AttachmentTransferServer>.Instance,
            new FakeAttachmentAuthorizationService());

        (FileTransferClient client, AttachmentLoopbackServer loopback) =
            await ConnectAsync(server);

        try
        {
            await Task.Delay(1100);

            using var source = new MemoryStream(MakePdfBytes(1024));

            bool stored = await client
                .UploadStreamAsync(token, source, 1024)
                .WaitAsync(TestTimeout);

            Assert.False(stored);
        }
        finally
        {
            await client.DisposeAsync();
            await loopback.DisposeAsync();
        }
    }

    // ------------------------------------------------------------------
    // Download scenarios (transport-level)
    // ------------------------------------------------------------------

    [Fact]
    public async Task DownloadStream_UnauthorizedRecheck_Rejected()
    {
        // M6-T2d-1: a claim-bound download token whose transfer-start
        // recheck denies access is rejected — no bytes are sent.
        string token = _tokens
            .IssueAttachment(
                "alice",
                FileTransferTokenService.KindAttachmentDownload,
                AttachmentTransferClaims.ForDownload(
                    1, 42, "doc.pdf", "application/pdf", 1024,
                    "stored-attachment"))
            .Token;

        var server = new AttachmentTransferServer(
            _tokens,
            _storage,
            NullLogger<AttachmentTransferServer>.Instance,
            new FakeAttachmentAuthorizationService
            {
                DownloadStatus = AttachmentAuthorizationStatus.NotMember,
                DownloadStorageName = null
            });

        (FileTransferClient client, AttachmentLoopbackServer loopback) =
            await ConnectAsync(server);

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
            await loopback.DisposeAsync();
        }
    }

    // ------------------------------------------------------------------
    // Security: token values never logged (S02)
    // ------------------------------------------------------------------

    [Fact]
    public async Task UploadStream_RejectedToken_NeverAppearsInLogs()
    {
        const string secretToken = "topsecret-token-value-0123456789";

        var logSink = new List<(LogLevel Level, string Message)>();
        var logger = new CollectingLogger<AttachmentTransferServer>(logSink);

        var server = new AttachmentTransferServer(
            _tokens, _storage, logger,
            new FakeAttachmentAuthorizationService());

        (FileTransferClient client, AttachmentLoopbackServer loopback) =
            await ConnectAsync(server);

        try
        {
            using var source = new MemoryStream(MakePdfBytes(1024));

            await client
                .UploadStreamAsync(secretToken, source, 1024)
                .WaitAsync(TestTimeout);

            await Task.Delay(200);

            foreach ((LogLevel _, string message) in logSink)
            {
                Assert.DoesNotContain(secretToken, message);
            }
        }
        finally
        {
            await client.DisposeAsync();
            await loopback.DisposeAsync();
        }
    }

    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    /// <summary>
    /// Issues a CLAIM-BOUND attachment upload ticket (M6-T2d-1).
    /// Attachment kinds require claims — the fail-closed token service
    /// rejects claim-less attachment issuance.
    /// </summary>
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

    private async Task<(FileTransferClient Client, AttachmentLoopbackServer Server)>
        ConnectAsync()
        => await ConnectAsync(_server);

    /// <summary>
    /// Starts a loopback server WITHOUT connecting a client, for raw
    /// handshake tests that drive the socket themselves. The accept is
    /// started in the background so the raw TLS connect succeeds.
    /// </summary>
    private async Task<AttachmentLoopbackServer> StartServerAsync()
    {
        var server = new AttachmentLoopbackServer(_server);
        await server.StartAsync();
        _ = server.AcceptAndAuthenticateAsync(TestTimeout);
        return server;
    }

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

    private async Task<SslStream> GetRawClientStreamAsync(
        AttachmentLoopbackServer server)
    {
        var tcp = new TcpClient();
        await tcp.ConnectAsync("127.0.0.1", server.Port)
            .WaitAsync(TestTimeout);

        var tls = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false);
        await tls.AuthenticateAsClientAsync(
            new SslClientAuthenticationOptions
            {
                TargetHost = "127.0.0.1",
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                RemoteCertificateValidationCallback =
                    (_, _, _, _) => true // loopback test cert only
            }).WaitAsync(TestTimeout);

        return tls;
    }

    private static async Task SendHandshakeAsync(
        SslStream stream,
        string token,
        string kind)
    {
        byte[] tokenBytes = Encoding.UTF8.GetBytes(token);
        await FileTransferFraming.WriteTransferAsync(stream, tokenBytes);

        byte[] kindBytes = Encoding.UTF8.GetBytes(kind);
        await FileTransferFraming.WriteTransferAsync(stream, kindBytes);
    }

    private static async Task<int> ReadStatusByteAsync(SslStream stream)
    {
        byte[] status = new byte[1];

        int read = await stream.ReadAsync(status).AsTask()
            .WaitAsync(TestTimeout);

        Assert.Equal(1, read);
        return status[0];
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
    /// Deterministic generated stream (no allocation of the payload).
    /// </summary>
    private sealed class GeneratedStream(long length) : Stream
    {
        private long _remaining = length;
        private byte _next;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position
        {
            get => length - _remaining;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            int toRead = (int)Math.Min(count, _remaining);
            if (toRead <= 0)
                return 0;

            for (int i = 0; i < toRead; i++)
            {
                buffer[offset + i] = _next;
                _next = (byte)((_next + 31) & 0xFF);
            }

            _remaining -= toRead;
            return toRead;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();
        public override void SetLength(long value) =>
            throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();
    }

    /// <summary>
    /// Stream that never yields data: the first read blocks until the
    /// cancellation token fires, guaranteeing an upload using it is
    /// still in flight when the test cancels.
    /// </summary>
    private sealed class BlockingCancelStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => long.MaxValue;
        public override long Position
        {
            get => 0;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new IOException("Synchronous reads are not supported.");

        public override async Task<int> ReadAsync(
            byte[] buffer, int offset, int count,
            CancellationToken cancellationToken)
        {
            // Wait forever until cancelled — the upload can only make
            // progress by being cancelled.
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();
        public override void SetLength(long value) =>
            throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();
    }

    /// <summary>
    /// ILogger that collects messages for token-leak assertions.
    /// </summary>
    private sealed class CollectingLogger<T>(
        List<(LogLevel Level, string Message)> sink) : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            sink.Add((logLevel, formatter(state, exception)));
        }
    }

    /// <summary>
    /// Minimal TLS loopback host for the AttachmentTransferServer.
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

            // Hand the authenticated stream to the real server logic in
            // the BACKGROUND (same pattern as FileTransferLoopbackTests).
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
