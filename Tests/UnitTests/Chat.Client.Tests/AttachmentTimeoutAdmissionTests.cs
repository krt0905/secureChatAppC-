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
/// M6-T2c FINAL VERIFICATION: targeted timeout and admission tests for
/// the streaming attachment transport.
///
/// All durations are INJECTED via <see cref="TransferTimeoutPolicy"/>
/// and <see cref="TransferAdmissionPolicy"/> â€” no test waits 60 s or
/// 75 min, and no test creates an infinite wait (every await is
/// bounded by <see cref="TestTimeout"/> or an injected budget).
///
/// Timeout matrix:
/// - Control timeout: client connects but never sends the token frame.
/// - Payload idle timeout: client stalls mid-payload (no bytes).
/// - Payload total timeout: client drips bytes slowly (progress keeps
///   resetting the idle deadline) until the total budget expires.
/// - Slow-but-active transfer: bytes keep arriving within the idle
///   window, so the transfer SUCCEEDS despite a tiny idle budget.
/// - Cancellation during transfer: client cancels; server cleans up.
/// - Timeout cleanup: after every timeout, nothing is promoted and no
///   staging file remains.
///
/// Admission matrix:
/// - 4 concurrent transfers admitted; 5th rejected within a bounded
///   time.
/// - Permit released after success / failure / cancellation.
/// - DiskCapacityGate: sufficient space allowed, insufficient space
///   rejected, undeterminable capacity fails closed.
/// </summary>
public sealed class AttachmentTimeoutAdmissionTests : IDisposable
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(15);

    private readonly string _attachmentRoot = Path.Combine(
        Path.GetTempPath(),
        "securechat-tests",
        $"attach-timeout-{Guid.NewGuid():N}");

    private readonly FileSystemAttachmentStorage _storage;
    private readonly FileTransferTokenService _tokens = new();

    public AttachmentTimeoutAdmissionTests()
    {
        _storage = new FileSystemAttachmentStorage(_attachmentRoot);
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

    private AttachmentTransferServer CreateServer(
        TransferTimeoutPolicy? timeouts = null,
        TransferAdmissionPolicy? admission = null)
        => new(
            _tokens,
            _storage,
            NullLogger<AttachmentTransferServer>.Instance,
            admission,
            _attachmentRoot,
            timeouts)
        {
            AllowPromotingUploadsForTests = true
        };

    // ------------------------------------------------------------------
    // Timeout scenarios
    // ------------------------------------------------------------------

    [Fact]
    public async Task ControlTimeout_NeverSentToken_ConnectionReaped()
    {
        // Control budget 500 ms: a client that connects but never sends
        // the token frame must be reaped without holding resources.
        // The loopback harness owns the SslStream and keeps it open
        // after HandleConnectionAsync returns, so the client cannot
        // observe the reap on the wire — the server-side log is the
        // authoritative signal.
        var logSink = new List<(LogLevel Level, string Message)>();
        var logger = new CollectingLogger<AttachmentTransferServer>(logSink);

        var server = new AttachmentTransferServer(
            _tokens,
            _storage,
            logger,
            timeouts: new TransferTimeoutPolicy
            {
                ControlPhase = TimeSpan.FromMilliseconds(500)
            });

        AttachmentLoopbackServer loopback = await StartServerAsync(server);

        try
        {
            await GetRawClientStreamAsync(loopback);

            // Bounded poll for the control-timeout reap log (500 ms
            // budget + generous slack — never an unbounded wait).
            for (int attempt = 0; attempt < 50 && logSink.Count == 0; attempt++)
                await Task.Delay(100);

            Assert.Contains(
                logSink,
                entry => entry.Message.Contains("control phase timed out"));
        }
        finally
        {
            await loopback.DisposeAsync();
        }
    }

    [Fact]
    public async Task PayloadIdleTimeout_StalledUpload_RejectedAndCleaned()
    {
        // Idle budget 500 ms: a client that stops sending mid-payload
        // must be reaped; nothing promoted, no staging residue.
        var server = CreateServer(new TransferTimeoutPolicy
        {
            PayloadIdle = TimeSpan.FromMilliseconds(500)
        });

        string token = _tokens
            .Issue("alice", FileTransferTokenService.KindAttachmentUpload)
            .Token;

        (FileTransferClient client, AttachmentLoopbackServer loopback) =
            await ConnectAsync(server);

        try
        {
            // Declare 10 000 bytes, send 1 000, then stall forever.
            using var source = new StallAfterStream(1_000);

            // The server aborts on idle; the client sees the connection
            // die mid-upload (EndOfStreamException from the framing
            // layer) â€” never a false "stored".
            await Assert.ThrowsAnyAsync<Exception>(() => client
                .UploadStreamAsync(token, source, 10_000)
                .WaitAsync(TestTimeout));

            // Give the server a moment to finish cleanup.
            await Task.Delay(300);

            await AssertNoPromotedOrStagedFilesAsync();
        }
        finally
        {
            await client.DisposeAsync();
            await loopback.DisposeAsync();
        }
    }

    [Fact]
    public async Task PayloadTotalTimeout_SlowDrip_RejectedDespiteProgress()
    {
        // Idle 2 s (progress keeps resetting it), total 1 s: a slow
        // drip that never finishes must be reaped by the TOTAL budget
        // even though every drip resets the idle deadline.
        var server = CreateServer(new TransferTimeoutPolicy
        {
            PayloadIdle = TimeSpan.FromSeconds(2),
            PayloadTotal = TimeSpan.FromSeconds(1)
        });

        string token = _tokens
            .Issue("alice", FileTransferTokenService.KindAttachmentUpload)
            .Token;

        (FileTransferClient client, AttachmentLoopbackServer loopback) =
            await ConnectAsync(server);

        try
        {
            // Drip 100 bytes every 100 ms â€” always within the idle
            // window, but the declared 100 000 bytes can never finish
            // inside the 1 s total budget.
            using var source = new SlowDripStream(
                bytesPerRead: 100, delayMs: 100);

            await Assert.ThrowsAnyAsync<Exception>(() => client
                .UploadStreamAsync(token, source, 100_000)
                .WaitAsync(TestTimeout));

            await Task.Delay(300);

            await AssertNoPromotedOrStagedFilesAsync();
        }
        finally
        {
            await client.DisposeAsync();
            await loopback.DisposeAsync();
        }
    }

    [Fact]
    public async Task SlowButActiveTransfer_Succeeds_WithTinyIdleBudget()
    {
        // Idle 300 ms, total 30 s: a transfer that keeps making
        // progress (each read well inside the idle window) must
        // SUCCEED â€” progress resets ONLY the idle deadline.
        var server = CreateServer(new TransferTimeoutPolicy
        {
            PayloadIdle = TimeSpan.FromMilliseconds(300),
            PayloadTotal = TimeSpan.FromSeconds(30)
        });

        string token = _tokens
            .Issue("alice", FileTransferTokenService.KindAttachmentUpload)
            .Token;

        (FileTransferClient client, AttachmentLoopbackServer loopback) =
            await ConnectAsync(server);

        try
        {
            const int length = 8_000;

            using var source = new SlowDripStream(
                bytesPerRead: 500, delayMs: 30);

            bool stored = await client
                .UploadStreamAsync(token, source, length)
                .WaitAsync(TestTimeout);

            Assert.True(stored);

            string[] promoted = Directory.GetFiles(
                _attachmentRoot, "*", SearchOption.AllDirectories)
                .Where(p => !p.Contains("staging"))
                .ToArray();

            Assert.Single(promoted);
        }
        finally
        {
            await client.DisposeAsync();
            await loopback.DisposeAsync();
        }
    }

    [Fact]
    public async Task CancellationDuringTransfer_ServerCleansUp()
    {
        // Client cancels mid-payload; the server must reap the
        // connection and leave no promoted file or staging residue.
        var server = CreateServer(new TransferTimeoutPolicy
        {
            PayloadIdle = TimeSpan.FromSeconds(10),
            PayloadTotal = TimeSpan.FromSeconds(30)
        });

        string token = _tokens
            .Issue("alice", FileTransferTokenService.KindAttachmentUpload)
            .Token;

        (FileTransferClient client, AttachmentLoopbackServer loopback) =
            await ConnectAsync(server);

        try
        {
            using var source = new StallAfterStream(500);
            using var cts = new CancellationTokenSource();

            Task uploadTask = client
                .UploadStreamAsync(token, source, 10_000, cts.Token)
                .WaitAsync(TestTimeout);

            // Let some bytes flow, then cancel.
            await Task.Delay(200);
            cts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => uploadTask);

            // Dispose the client so the server observes EOF and runs
            // its cleanup path deterministically instead of waiting out
            // the idle budget.
            await client.DisposeAsync();

            await AssertNoPromotedOrStagedFilesAsync();
        }
        finally
        {
            await client.DisposeAsync();
            await loopback.DisposeAsync();
        }
    }

    // ------------------------------------------------------------------
    // Admission scenarios
    // ------------------------------------------------------------------

    [Fact]
    public async Task Admission_FourConcurrentAdmitted_FifthRejected()
    {
        // 4 slots. Four uploads stall mid-payload (holding their
        // permits); the fifth must be rejected within a bounded time.
        // Long idle/total budgets keep the held permits firmly held
        // while the fifth attempt waits out its 5 s admission window.
        var admission = new TransferAdmissionPolicy(maxConcurrent: 4);

        var server = CreateServer(
            new TransferTimeoutPolicy
            {
                PayloadIdle = TimeSpan.FromSeconds(30),
                PayloadTotal = TimeSpan.FromSeconds(30)
            },
            admission);

        // Each upload needs its own client connection: FileTransferClient
        // is one transfer per instance, and concurrent uploads on one
        // TLS stream would interleave frames.
        List<(FileTransferClient Client, AttachmentLoopbackServer Server)>
            held = [];

        try
        {
            // Four uploads that stall after 500 bytes (permits held).
            List<Task> heldUploads = [];
            for (int i = 0; i < 4; i++)
            {
                string heldToken = _tokens
                    .Issue($"holder{i}", FileTransferTokenService.KindAttachmentUpload)
                    .Token;

                (FileTransferClient hc, AttachmentLoopbackServer hs) =
                    await ConnectAsync(server);

                held.Add((hc, hs));

                heldUploads.Add(hc.UploadStreamAsync(
                    heldToken, new StallAfterStream(500), 10_000));
            }

            // Wait (bounded) until all four permits are actually held
            // — a fixed delay would race the staggered TLS handshakes.
            for (int attempt = 0;
                attempt < 100 && admission.AvailableSlots > 0;
                attempt++)
            {
                await Task.Delay(100);
            }

            Assert.Equal(0, admission.AvailableSlots);

            // Fifth upload: must be rejected (false) within a bounded
            // time — the admission wait is 5 s in production; here the
            // TestTimeout bounds the assertion.
            string fifthToken = _tokens
                .Issue("fifth", FileTransferTokenService.KindAttachmentUpload)
                .Token;

            (FileTransferClient fc, AttachmentLoopbackServer fs) =
                await ConnectAsync(server);

            try
            {
                bool fifthStored = await fc
                    .UploadStreamAsync(
                        fifthToken, new MemoryStream(MakePdfBytes(1024)), 1024)
                    .WaitAsync(TestTimeout);

                Assert.False(fifthStored);
            }
            finally
            {
                await fc.DisposeAsync();
                await fs.DisposeAsync();
            }
        }
        finally
        {
            foreach ((FileTransferClient hc, AttachmentLoopbackServer hs) in held)
            {
                await hc.DisposeAsync();
                await hs.DisposeAsync();
            }
        }
    }

    [Fact]
    public async Task Admission_PermitReleasedAfterSuccess()
    {
        var admission = new TransferAdmissionPolicy(maxConcurrent: 1);

        var server = CreateServer(
            new TransferTimeoutPolicy
            {
                PayloadIdle = TimeSpan.FromSeconds(10),
                PayloadTotal = TimeSpan.FromSeconds(30)
            },
            admission);

        (FileTransferClient client, AttachmentLoopbackServer loopback) =
            await ConnectAsync(server);

        try
        {
            // First upload succeeds and must release the single permit.
            string token1 = _tokens
                .Issue("alice", FileTransferTokenService.KindAttachmentUpload)
                .Token;

            bool first = await client
                .UploadStreamAsync(
                    token1, new MemoryStream(MakePdfBytes(4096)), 4096)
                .WaitAsync(TestTimeout);

            Assert.True(first);

            // The client can observe the final status byte before the
            // server's finally block releases the permit â€” poll with a
            // bounded wait instead of asserting immediately.
            await WaitForPermitReleaseAsync(admission);

            // Second upload must therefore also succeed. A fresh
            // client is required: FileTransferClient is one transfer
            // per instance, and the loopback server accepts one
            // connection per accept call.
            (FileTransferClient client2, AttachmentLoopbackServer loopback2) =
                await ConnectAsync(server);

            try
            {
                string token2 = _tokens
                    .Issue("alice", FileTransferTokenService.KindAttachmentUpload)
                    .Token;

                bool second = await client2
                    .UploadStreamAsync(
                        token2, new MemoryStream(MakePdfBytes(4096)), 4096)
                    .WaitAsync(TestTimeout);

                Assert.True(second);
                await WaitForPermitReleaseAsync(admission);
            }
            finally
            {
                await client2.DisposeAsync();
                await loopback2.DisposeAsync();
            }
        }
        finally
        {
            await client.DisposeAsync();
            await loopback.DisposeAsync();
        }
    }

    [Fact]
    public async Task Admission_PermitReleasedAfterFailure()
    {
        var admission = new TransferAdmissionPolicy(maxConcurrent: 1);

        var server = CreateServer(
            new TransferTimeoutPolicy
            {
                PayloadIdle = TimeSpan.FromSeconds(10),
                PayloadTotal = TimeSpan.FromSeconds(30)
            },
            admission);

        (FileTransferClient client, AttachmentLoopbackServer loopback) =
            await ConnectAsync(server);

        try
        {
            // Upload that fails server-side (truncated payload: declare
            // 10 000, the source provides only 1 000 then ends).
            string token = _tokens
                .Issue("alice", FileTransferTokenService.KindAttachmentUpload)
                .Token;

            await Assert.ThrowsAnyAsync<Exception>(() => client
                .UploadStreamAsync(
                    token, new MemoryStream(new byte[1_000]), 10_000)
                .WaitAsync(TestTimeout));

            // Dispose the client so the server observes EOF instead of
            // waiting out its idle budget — the permit is then released
            // deterministically via the truncated-payload path.
            await client.DisposeAsync();

            // The permit must have been released despite the failure.
            await WaitForPermitReleaseAsync(admission);

            // A subsequent upload must be admitted â€” fresh client and
            // fresh accept (one transfer per client instance).
            (FileTransferClient client2, AttachmentLoopbackServer loopback2) =
                await ConnectAsync(server);

            try
            {
                string token2 = _tokens
                    .Issue("alice", FileTransferTokenService.KindAttachmentUpload)
                    .Token;

                bool second = await client2
                    .UploadStreamAsync(
                        token2, new MemoryStream(MakePdfBytes(2048)), 2048)
                    .WaitAsync(TestTimeout);

                Assert.True(second);
            }
            finally
            {
                await client2.DisposeAsync();
                await loopback2.DisposeAsync();
            }
        }
        finally
        {
            await client.DisposeAsync();
            await loopback.DisposeAsync();
        }
    }

    [Fact]
    public async Task Admission_PermitReleasedAfterCancellation()
    {
        var admission = new TransferAdmissionPolicy(maxConcurrent: 1);

        var server = CreateServer(
            new TransferTimeoutPolicy
            {
                PayloadIdle = TimeSpan.FromSeconds(10),
                PayloadTotal = TimeSpan.FromSeconds(30)
            },
            admission);

        (FileTransferClient client, AttachmentLoopbackServer loopback) =
            await ConnectAsync(server);

        try
        {
            using var source = new StallAfterStream(500);
            using var cts = new CancellationTokenSource();

            string token = _tokens
                .Issue("alice", FileTransferTokenService.KindAttachmentUpload)
                .Token;

            Task uploadTask = client
                .UploadStreamAsync(token, source, 10_000, cts.Token)
                .WaitAsync(TestTimeout);

            await Task.Delay(200);
            cts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => uploadTask);

            // Dispose the client so the server observes EOF instead of
            // waiting out its idle budget — the permit is then released
            // deterministically via the truncated-payload path.
            await client.DisposeAsync();

            // Wait for the server to observe the disconnect and run the
            // finally block that releases the permit.
            await WaitForPermitReleaseAsync(admission);
        }
        finally
        {
            await client.DisposeAsync();
            await loopback.DisposeAsync();
        }
    }

    // ------------------------------------------------------------------
    // DiskCapacityGate
    // ------------------------------------------------------------------

    [Fact]
    public void DiskGate_SufficientSpace_Allowed()
    {
        // The temp volume realistically has far more than the minimum;
        // use a tiny requirement so the assertion is deterministic.
        Assert.True(DiskCapacityGate.HasFreeSpace(
            _attachmentRoot, minFreeBytes: 1));
    }

    [Fact]
    public void DiskGate_InsufficientSpace_Rejected()
    {
        // Require more free space than any realistic volume has.
        Assert.False(DiskCapacityGate.HasFreeSpace(
            _attachmentRoot, minFreeBytes: long.MaxValue / 2));
    }

    [Fact]
    public void DiskGate_UndeterminableCapacity_FailsClosed()
    {
        // A path that cannot resolve to a drive must fail closed.
        Assert.False(DiskCapacityGate.HasFreeSpace(
            @"\\.\nonexistent-unc-path-{D8}", minFreeBytes: 1));
    }

    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    private async Task AssertNoPromotedOrStagedFilesAsync()
    {
        // The server may still be running its cleanup path when the
        // client observes the failure â€” poll briefly for the staging
        // directory to drain before asserting.
        string stagingDir = Path.Combine(_attachmentRoot, "staging");

        for (int attempt = 0; attempt < 20; attempt++)
        {
            string[] staging = Directory.Exists(stagingDir)
                ? Directory.GetFiles(stagingDir)
                : [];

            if (staging.Length == 0)
                break;

            await Task.Delay(100);
        }

        string[] promoted = Directory.GetFiles(
            _attachmentRoot, "*", SearchOption.AllDirectories)
            .Where(p => !p.Contains("staging"))
            .ToArray();

        Assert.Empty(promoted);

        string[] remaining = Directory.Exists(stagingDir)
            ? Directory.GetFiles(stagingDir)
            : [];

        Assert.Empty(remaining);
    }

    /// <summary>
    /// Polls until the admission policy reports all slots free. The
    /// client can observe the final status byte before the server's
    /// finally block runs, so an immediate assert would race.
    /// </summary>
    private static async Task WaitForPermitReleaseAsync(
        TransferAdmissionPolicy admission)
    {
        int maxConcurrent = admission.MaxConcurrent;

        for (int attempt = 0; attempt < 100; attempt++)
        {
            if (admission.AvailableSlots == maxConcurrent)
                return;

            await Task.Delay(50);
        }

        Assert.Equal(maxConcurrent, admission.AvailableSlots);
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

    private async Task<AttachmentLoopbackServer> StartServerAsync(
        AttachmentTransferServer transferServer)
    {
        var server = new AttachmentLoopbackServer(transferServer);
        await server.StartAsync();
        _ = server.AcceptAndAuthenticateAsync(TestTimeout);
        return server;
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

    private static byte[] MakePdfBytes(int length)
    {
        byte[] bytes = new byte[length];
        ReadOnlySpan<byte> header = "%PDF-1.4\n"u8;
        header.CopyTo(bytes);
        new Random(length).NextBytes(bytes.AsSpan(header.Length));
        return bytes;
    }

    /// <summary>
    /// Stream that provides <paramref name="bytesBeforeStall"/> bytes,
    /// then blocks forever on the next read (bounded only by the
    /// caller's cancellation token â€” never an unbounded wait in the
    /// test itself, since the server-side timeout or the test's
    /// WaitAsync always fires first).
    /// </summary>
    private sealed class StallAfterStream(int bytesBeforeStall) : Stream
    {
        private int _remaining = bytesBeforeStall;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => long.MaxValue;
        public override long Position { get => 0; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new IOException("Synchronous reads are not supported.");

        public override async Task<int> ReadAsync(
            byte[] buffer, int offset, int count,
            CancellationToken cancellationToken)
        {
            if (_remaining <= 0)
            {
                // Stall until cancelled (server idle timeout or test
                // teardown cancels the client's connection).
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            int toRead = Math.Min(count, _remaining);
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
    /// Stream that drips <paramref name="bytesPerRead"/> bytes with a
    /// delay between reads â€” simulates a slow-but-active sender.
    /// </summary>
    private sealed class SlowDripStream(int bytesPerRead, int delayMs) : Stream
    {
        private long _sent;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => long.MaxValue;
        public override long Position { get => 0; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new IOException("Synchronous reads are not supported.");

        public override async Task<int> ReadAsync(
            byte[] buffer, int offset, int count,
            CancellationToken cancellationToken)
        {
            await Task.Delay(delayMs, cancellationToken);

            int toRead = (int)Math.Min(
                Math.Min(count, bytesPerRead), long.MaxValue - _sent);

            _sent += toRead;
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
    /// ILogger that collects messages for server-side assertions
    /// (e.g. the control-timeout reap, which the client cannot observe
    /// because the loopback harness keeps the SslStream open).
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
    /// Minimal TLS loopback host (same pattern as
    /// AttachmentTransferLoopbackTests).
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
            _certificate.Dispose();
            await Task.CompletedTask;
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
}
