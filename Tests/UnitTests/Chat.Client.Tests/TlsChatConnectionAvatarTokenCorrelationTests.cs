using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Chat.Client.Core;
using Chat.Client.Infrastructure;
using Chat.Protocol;
using Xunit;

namespace Chat.Client.Tests;

/// <summary>
/// Regression tests for avatar token request/response correlation in
/// TlsChatConnection (M3-T4.2).
///
/// Defect being locked in: the receive loop originally correlated only
/// users.profile_result into the pending-request map, so
/// users.avatar_token_result fell through to the generic
/// MessageReceived event and every avatar token request timed out even
/// though the server had replied (M3-T4 final verification, commit
/// c75d4a4).
///
/// These tests use the real TlsChatConnection over a bounded TLS
/// loopback (in-memory self-signed certificate, ephemeral 127.0.0.1
/// port). Every read/write is bounded by a hard timeout and all
/// resources are disposed so a failure fails fast instead of hanging.
/// </summary>
public sealed class TlsChatConnectionAvatarTokenCorrelationTests
{
    private static readonly TimeSpan TestTimeout =
        TimeSpan.FromSeconds(10);

    // ------------------------------------------------------------------
    // users.avatar_token_result correlation (the fixed defect)
    // ------------------------------------------------------------------

    [Fact]
    public async Task RequestAvatarUploadTokenAsync_MatchingRequestId_Completes()
    {
        using X509Certificate2 cert = CreateSelfSigned();
        (TlsChatConnection client, LoopbackServer server) =
            await ConnectAsync(cert);

        try
        {
            Task<Contracts.UsersAvatarTokenResult> tokenTask =
                client.RequestAvatarUploadTokenAsync();

            ChatMessage request = await server.ReadNextMessageAsync(
                TestTimeout);

            Assert.Equal(
                MessageTypes.UsersAvatarUploadToken, request.Type);
            Assert.False(string.IsNullOrEmpty(request.RequestId));

            await server.SendAvatarTokenResultAsync(
                request.RequestId,
                success: true,
                transferToken: "transfer-token-1",
                TestTimeout);

            Contracts.UsersAvatarTokenResult response =
                await tokenTask.WaitAsync(TestTimeout);

            Assert.True(response.Success);
            Assert.Equal("transfer-token-1", response.TransferToken);
        }
        finally
        {
            await server.DisposeAsync();
            await client.DisposeAsync();
        }
    }

    [Fact]
    public async Task RequestAvatarDownloadTokenAsync_MatchingRequestId_Completes()
    {
        using X509Certificate2 cert = CreateSelfSigned();
        (TlsChatConnection client, LoopbackServer server) =
            await ConnectAsync(cert);

        try
        {
            Task<Contracts.UsersAvatarTokenResult> tokenTask =
                client.RequestAvatarDownloadTokenAsync("bob");

            ChatMessage request = await server.ReadNextMessageAsync(
                TestTimeout);

            Assert.Equal(
                MessageTypes.UsersAvatarDownloadToken, request.Type);

            await server.SendAvatarTokenResultAsync(
                request.RequestId,
                success: true,
                transferToken: "download-token-1",
                TestTimeout);

            Contracts.UsersAvatarTokenResult response =
                await tokenTask.WaitAsync(TestTimeout);

            Assert.True(response.Success);
            Assert.Equal("download-token-1", response.TransferToken);
        }
        finally
        {
            await server.DisposeAsync();
            await client.DisposeAsync();
        }
    }

    [Fact]
    public async Task RequestAvatarUploadTokenAsync_MismatchedRequestId_TimesOut()
    {
        using X509Certificate2 cert = CreateSelfSigned();
        (TlsChatConnection client, LoopbackServer server) =
            await ConnectAsync(cert);

        try
        {
            Task<Contracts.UsersAvatarTokenResult> tokenTask =
                client.RequestAvatarUploadTokenAsync();

            ChatMessage request = await server.ReadNextMessageAsync(
                TestTimeout);

            // Server replies with a different request id: the pending
            // waiter for the original id must NOT complete.
            await server.SendAvatarTokenResultAsync(
                "unrelated-avatar-id",
                success: true,
                transferToken: "wrong-token",
                TestTimeout);

            await Assert.ThrowsAsync<TimeoutException>(() =>
                tokenTask.WaitAsync(TimeSpan.FromSeconds(3)));
        }
        finally
        {
            await server.DisposeAsync();
            await client.DisposeAsync();
        }
    }

    [Fact]
    public async Task RequestAvatarUploadTokenAsync_LateResponseAfterTimeout_DoesNotCompleteUnrelatedRequest()
    {
        using X509Certificate2 cert = CreateSelfSigned();
        (TlsChatConnection client, LoopbackServer server) =
            await ConnectAsync(cert);

        try
        {
            // First request: the server never answers it, so it times
            // out and its waiter is removed from the pending map.
            Task<Contracts.UsersAvatarTokenResult> firstTask =
                client.RequestAvatarUploadTokenAsync();

            ChatMessage firstRequest = await server.ReadNextMessageAsync(
                TestTimeout);

            await Assert.ThrowsAsync<TimeoutException>(() =>
                firstTask.WaitAsync(TimeSpan.FromSeconds(3)));

            // A second, unrelated request is issued afterwards.
            Task<Contracts.UsersAvatarTokenResult> secondTask =
                client.RequestAvatarUploadTokenAsync();

            ChatMessage secondRequest = await server.ReadNextMessageAsync(
                TestTimeout);

            Assert.NotEqual(
                firstRequest.RequestId, secondRequest.RequestId);

            // The LATE response for the abandoned first request must
            // not complete the second pending request.
            await server.SendAvatarTokenResultAsync(
                firstRequest.RequestId,
                success: true,
                transferToken: "late-token",
                TestTimeout);

            await Assert.ThrowsAsync<TimeoutException>(() =>
                secondTask.WaitAsync(TimeSpan.FromSeconds(3)));

            // The correct response still completes the second request.
            await server.SendAvatarTokenResultAsync(
                secondRequest.RequestId,
                success: true,
                transferToken: "second-token",
                TestTimeout);

            Contracts.UsersAvatarTokenResult response =
                await secondTask.WaitAsync(TestTimeout);

            Assert.Equal("second-token", response.TransferToken);
        }
        finally
        {
            await server.DisposeAsync();
            await client.DisposeAsync();
        }
    }

    [Fact]
    public async Task Disconnect_ClearsPendingAvatarTokenRequest()
    {
        using X509Certificate2 cert = CreateSelfSigned();
        (TlsChatConnection client, LoopbackServer server) =
            await ConnectAsync(cert);

        try
        {
            Task<Contracts.UsersAvatarTokenResult> tokenTask =
                client.RequestAvatarUploadTokenAsync();

            await server.ReadNextMessageAsync(TestTimeout);

            // Server drops the connection before answering: the pending
            // waiter must fail fast with IOException instead of hanging
            // until the 15 s client timeout.
            await server.DisposeAsync();

            IOException failure = await Assert.ThrowsAsync<IOException>(
                () => tokenTask.WaitAsync(TestTimeout));

            Assert.Contains(
                "disconnected", failure.Message,
                StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            await client.DisposeAsync();
        }
    }

    // ------------------------------------------------------------------
    // Neighbouring correlation paths must keep working
    // ------------------------------------------------------------------

    [Fact]
    public async Task GetProfileAsync_MatchingRequestId_StillCompletes()
    {
        using X509Certificate2 cert = CreateSelfSigned();
        (TlsChatConnection client, LoopbackServer server) =
            await ConnectAsync(cert);

        try
        {
            Task<Contracts.UsersProfileResult> profileTask =
                client.GetProfileAsync("alice");

            ChatMessage request = await server.ReadNextMessageAsync(
                TestTimeout);

            Assert.Equal(MessageTypes.UsersGetProfile, request.Type);

            await server.SendProfileResultAsync(
                request.RequestId, TestTimeout);

            Contracts.UsersProfileResult response =
                await profileTask.WaitAsync(TestTimeout);

            Assert.True(response.Success);
            Assert.Equal("alice", response.Username);
        }
        finally
        {
            await server.DisposeAsync();
            await client.DisposeAsync();
        }
    }

    [Fact]
    public async Task AuthenticateAsync_MatchingRequestId_StillCompletes()
    {
        using X509Certificate2 cert = CreateSelfSigned();
        (TlsChatConnection client, LoopbackServer server) =
            await ConnectAsync(cert);

        try
        {
            Task<AuthResponse> authTask = client.AuthenticateAsync(
                "auth.login", "alice", "secret");

            ChatMessage request = await server.ReadNextMessageAsync(
                TestTimeout);

            Assert.Equal("auth.login", request.Type);

            await server.SendAuthResultAsync(
                request.RequestId, success: true, TestTimeout);

            AuthResponse response = await authTask.WaitAsync(TestTimeout);

            Assert.True(response.Success);
            Assert.Equal("alice", response.Username);
        }
        finally
        {
            await server.DisposeAsync();
            await client.DisposeAsync();
        }
    }

    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    private static X509Certificate2 CreateSelfSigned()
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

        // Windows SChannel cannot use ephemeral keys for the server
        // side of a TLS handshake; round-tripping through PFX gives the
        // certificate a persisted key handle.
        byte[] pfx = created.Export(X509ContentType.Pfx);
        return new X509Certificate2(
            pfx,
            (string?)null,
            X509KeyStorageFlags.Exportable |
            X509KeyStorageFlags.MachineKeySet |
            X509KeyStorageFlags.PersistKeySet);
    }

    private static async Task<(
        TlsChatConnection Client,
        LoopbackServer Server)> ConnectAsync(
        X509Certificate2 certificate)
    {
        string pin = DevCertificatePinning
            .ComputeSha256Fingerprint(certificate);

        var server = new LoopbackServer(certificate);
        await server.StartAsync();

        // The client's TLS handshake blocks until the server side
        // accepts and authenticates, so both sides must run
        // concurrently.
        Task acceptTask = server.AcceptAndAuthenticateAsync(TestTimeout);

        var client = new TlsChatConnection(pin);
        await client.ConnectAsync("127.0.0.1", server.Port)
            .WaitAsync(TestTimeout);

        await acceptTask.WaitAsync(TestTimeout);

        return (client, server);
    }

    /// <summary>
    /// Minimal TLS loopback server: accepts one client, completes the
    /// TLS handshake, then reads/writes framed protocol messages on
    /// demand. All operations are timeout-bounded.
    /// </summary>
    private sealed class LoopbackServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly X509Certificate2 _certificate;
        private SslStream? _stream;
        private TcpClient? _client;

        public int Port { get; private set; }

        public LoopbackServer(X509Certificate2 certificate)
        {
            _certificate = certificate;
            _listener = new TcpListener(IPAddress.Loopback, 0);
        }

        public Task StartAsync()
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            return Task.CompletedTask;
        }

        public async Task AcceptAndAuthenticateAsync(
            TimeSpan timeout)
        {
            _client = await _listener.AcceptTcpClientAsync()
                .WaitAsync(timeout);

            var inner = _client.GetStream();
            var tls = new SslStream(inner, leaveInnerStreamOpen: false);

            await tls.AuthenticateAsServerAsync(
                new SslServerAuthenticationOptions
                {
                    ServerCertificate = _certificate,
                    EnabledSslProtocols =
                        SslProtocols.Tls12 | SslProtocols.Tls13,
                    ClientCertificateRequired = false
                }).WaitAsync(timeout);

            _stream = tls;
        }

        public async Task<ChatMessage> ReadNextMessageAsync(
            TimeSpan timeout)
        {
            ChatMessage? message = await MessageFraming.ReadAsync(
                _stream ?? throw new InvalidOperationException(
                    "Server not authenticated."),
                CancellationToken.None).WaitAsync(timeout);

            return message ?? throw new EndOfStreamException(
                "Loopback server closed before receiving a message.");
        }

        /// <summary>
        /// Sends a users.avatar_token_result envelope. Payload shape
        /// mirrors the server's AvatarUploadTokenMessageHandler /
        /// AvatarDownloadTokenMessageHandler (camelCase).
        /// </summary>
        public async Task SendAvatarTokenResultAsync(
            string requestId,
            bool success,
            string? transferToken,
            TimeSpan timeout)
        {
            await MessageFraming.WriteAsync(
                _stream ?? throw new InvalidOperationException(
                    "Server not authenticated."),
                ChatMessageExtensions.Create(
                    MessageTypes.UsersAvatarTokenResult,
                    requestId,
                    new
                    {
                        success,
                        errorCode = success ? "ok" : "not_found",
                        message = "Loopback avatar token response.",
                        transferToken,
                        host = (string?)null,
                        port = (int?)null,
                        avatarPath = (string?)null,
                        contentType = (string?)null,
                        sizeBytes = (long?)null
                    }),
                CancellationToken.None).WaitAsync(timeout);
        }

        /// <summary>Sends a users.profile_result envelope.</summary>
        public async Task SendProfileResultAsync(
            string requestId,
            TimeSpan timeout)
        {
            await MessageFraming.WriteAsync(
                _stream ?? throw new InvalidOperationException(
                    "Server not authenticated."),
                ChatMessageExtensions.Create(
                    MessageTypes.UsersProfileResult,
                    requestId,
                    new
                    {
                        success = true,
                        errorCode = "ok",
                        message = "Loopback profile response.",
                        username = "alice",
                        displayName = "Alice",
                        avatarPath = (string?)null,
                        bio = (string?)null
                    }),
                CancellationToken.None).WaitAsync(timeout);
        }

        public async Task SendAuthResultAsync(
            string requestId,
            bool success,
            TimeSpan timeout)
        {
            await MessageFraming.WriteAsync(
                _stream ?? throw new InvalidOperationException(
                    "Server not authenticated."),
                ChatMessageExtensions.Create(
                    MessageTypes.AuthResult,
                    requestId,
                    new
                    {
                        success,
                        code = success
                            ? "authenticated"
                            : "invalid_credentials",
                        message = "Loopback response.",
                        username = "alice"
                    }),
                CancellationToken.None).WaitAsync(timeout);
        }

        public async ValueTask DisposeAsync()
        {
            _stream?.Dispose();
            _client?.Dispose();
            _listener.Stop();
            await Task.CompletedTask;
        }
    }
}
