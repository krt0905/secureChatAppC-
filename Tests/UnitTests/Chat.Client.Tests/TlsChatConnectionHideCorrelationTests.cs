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
/// DEL01 regression test: a successful conversations.hide_result from
/// the server must be correlated to the pending HideConversationAsync
/// waiter via the envelope RequestId.
///
/// Root cause (delete-conversation bug): the client's receive loop
/// whitelisted every profile-response type EXCEPT
/// conversations.hide_result. The server's success response fell
/// through to MessageReceived, the pending waiter was never resolved,
/// and HideConversationAsync timed out after 15 s — the UI reported
/// failure and never raised ConversationHidden even though the server
/// had committed the hide row (server log: "User imb hid conversation
/// 13.").
///
/// Uses a real TLS loopback (in-memory self-signed certificate,
/// ephemeral 127.0.0.1 port). Every read/write is bounded by a hard
/// timeout and all resources are disposed so a failure fails fast
/// instead of hanging.
/// </summary>
public sealed class TlsChatConnectionHideCorrelationTests
{
    private static readonly TimeSpan TestTimeout =
        TimeSpan.FromSeconds(10);

    [Fact]
    public async Task HideConversationAsync_ServerSuccessResult_IsCorrelated()
    {
        using X509Certificate2 cert = CreateSelfSigned();
        (TlsChatConnection client, LoopbackServer server) =
            await ConnectAsync(cert, pin: DevCertificatePinning
                .ComputeSha256Fingerprint(cert));

        try
        {
            Task<Contracts.ConversationsHideResult> hideTask =
                client.HideConversationAsync(13);

            ChatMessage request = await server.ReadNextMessageAsync(
                TestTimeout);

            Assert.Equal(MessageTypes.ConversationsHide, request.Type);
            Assert.False(string.IsNullOrEmpty(request.RequestId));

            // The server echoes the envelope's RequestId in
            // conversations.hide_result — exactly what the real
            // ConversationsHideHandler.SendResult does.
            await server.SendHideResultAsync(
                request.RequestId,
                success: true,
                TestTimeout);

            Contracts.ConversationsHideResult response =
                await hideTask.WaitAsync(TestTimeout);

            Assert.True(response.Success);
            Assert.Equal(Contracts.ConversationHideStatus.Ok,
                response.ErrorCode);
        }
        finally
        {
            await server.DisposeAsync();
            await client.DisposeAsync();
        }
    }

    [Fact]
    public async Task HideConversationAsync_ServerFailureResult_IsCorrelated()
    {
        using X509Certificate2 cert = CreateSelfSigned();
        (TlsChatConnection client, LoopbackServer server) =
            await ConnectAsync(cert, pin: DevCertificatePinning
                .ComputeSha256Fingerprint(cert));

        try
        {
            Task<Contracts.ConversationsHideResult> hideTask =
                client.HideConversationAsync(13);

            ChatMessage request = await server.ReadNextMessageAsync(
                TestTimeout);

            await server.SendHideResultAsync(
                request.RequestId,
                success: false,
                TestTimeout);

            Contracts.ConversationsHideResult response =
                await hideTask.WaitAsync(TestTimeout);

            Assert.False(response.Success);
            Assert.Equal(Contracts.ConversationHideStatus.NotFound,
                response.ErrorCode);
        }
        finally
        {
            await server.DisposeAsync();
            await client.DisposeAsync();
        }
    }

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
        X509Certificate2 certificate,
        string pin)
    {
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

        /// <summary>Sends a conversations.hide_result echoing the
        /// request id (mirrors ConversationsHideHandler.SendResult).</summary>
        public async Task SendHideResultAsync(
            string requestId,
            bool success,
            TimeSpan timeout)
        {
            await MessageFraming.WriteAsync(
                _stream ?? throw new InvalidOperationException(
                    "Server not authenticated."),
                ChatMessageExtensions.Create(
                    MessageTypes.ConversationsHideResult,
                    requestId,
                    new Contracts.ConversationsHideResult(
                        success,
                        success
                            ? Contracts.ConversationHideStatus.Ok
                            : Contracts.ConversationHideStatus.NotFound,
                        success
                            ? "Conversation hidden."
                            : "Conversation not found.")),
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
