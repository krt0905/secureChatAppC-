using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Chat.Client.Infrastructure;
using Xunit;

namespace Chat.Client.Tests;

/// <summary>
/// Focused tests for the LAN deployment configuration (M7):
/// - CHATAPP_SERVER_HOST resolution (default loopback, configured host).
/// - TLS policy retention on both channels when dialing a LAN host:
///   correct pin + matching SAN accepted; wrong pin rejected;
///   correct pin with SAN mismatch rejected.
/// All TLS tests run against real in-memory TLS loopback listeners on
/// 127.0.0.1 (ephemeral ports) with self-signed certificates generated
/// in isolated memory — no files, no real network, every read/write
/// timeout-bounded and all resources disposed.
/// </summary>
public sealed class LanDeploymentConfigTests
{
    private static readonly DateTimeOffset Now =
        new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);

    // ------------------------------------------------------------------
    // CHATAPP_SERVER_HOST resolution
    // ------------------------------------------------------------------

    [Fact]
    public void ResolveServerHost_Unset_ReturnsLoopbackDefault()
    {
        string? saved = Environment.GetEnvironmentVariable("CHATAPP_SERVER_HOST");
        try
        {
            Environment.SetEnvironmentVariable("CHATAPP_SERVER_HOST", null);

            Assert.Equal("127.0.0.1", MainWindowHostResolver.ResolveServerHost());
        }
        finally
        {
            Environment.SetEnvironmentVariable("CHATAPP_SERVER_HOST", saved);
        }
    }

    [Fact]
    public void ResolveServerHost_Whitespace_ReturnsLoopbackDefault()
    {
        string? saved = Environment.GetEnvironmentVariable("CHATAPP_SERVER_HOST");
        try
        {
            Environment.SetEnvironmentVariable("CHATAPP_SERVER_HOST", "   ");

            Assert.Equal("127.0.0.1", MainWindowHostResolver.ResolveServerHost());
        }
        finally
        {
            Environment.SetEnvironmentVariable("CHATAPP_SERVER_HOST", saved);
        }
    }

    [Fact]
    public void ResolveServerHost_ConfiguredLanIp_IsTrimmedAndUsed()
    {
        string? saved = Environment.GetEnvironmentVariable("CHATAPP_SERVER_HOST");
        try
        {
            Environment.SetEnvironmentVariable(
                "CHATAPP_SERVER_HOST", "  192.168.1.50  ");

            Assert.Equal("192.168.1.50", MainWindowHostResolver.ResolveServerHost());
        }
        finally
        {
            Environment.SetEnvironmentVariable("CHATAPP_SERVER_HOST", saved);
        }
    }

    [Fact]
    public void ResolveServerHost_ConfiguredDnsName_IsTrimmedAndUsed()
    {
        string? saved = Environment.GetEnvironmentVariable("CHATAPP_SERVER_HOST");
        try
        {
            Environment.SetEnvironmentVariable(
                "CHATAPP_SERVER_HOST", " chatapp.lan ");

            Assert.Equal("chatapp.lan", MainWindowHostResolver.ResolveServerHost());
        }
        finally
        {
            Environment.SetEnvironmentVariable("CHATAPP_SERVER_HOST", saved);
        }
    }

    // ------------------------------------------------------------------
    // TLS policy retention on a LAN-style host string
    // ------------------------------------------------------------------
    // The listener always binds 127.0.0.1 (ephemeral port). The TCP dial
    // uses the loopback IP (a unit test cannot resolve a fake DNS
    // name), but the TLS TargetHost/pinning host is the LAN-style name
    // "chatapp.lan" — mirroring a hosts-file LAN deployment where the
    // certificate SAN covers the dialed name. The pin is computed from
    // the same in-memory cert.

    [Fact]
    public async Task ControlChannel_CorrectPinAndMatchingSan_Accepts()
    {
        using var server = new TlsLoopbackServer(
            sanDnsNames: new[] { "localhost", "chatapp.lan" });

        string pin = DevCertificatePinning.ComputeSha256Fingerprint(
            server.Certificate);

        await using var connection = new TlsChatConnection(pin);
        await connection.ConnectCoreAsync("127.0.0.1", server.Port, default, "chatapp.lan");

        Assert.True(connection.IsConnected);
    }

    [Fact]
    public async Task ControlChannel_WrongPin_IsRejected()
    {
        using var server = new TlsLoopbackServer(
            sanDnsNames: new[] { "localhost", "chatapp.lan" });

        string wrongPin = new('a', 64);

        await using var connection = new TlsChatConnection(wrongPin);
        await Assert.ThrowsAnyAsync<Exception>(
            () => connection.ConnectCoreAsync("127.0.0.1", server.Port, default, "chatapp.lan"));
    }

    [Fact]
    public async Task ControlChannel_CorrectPinWithMismatchedSan_IsRejected()
    {
        // Certificate covers ONLY "other.host" — validating against
        // "chatapp.lan" must fail closed even with the correct pin.
        using var server = new TlsLoopbackServer(
            sanDnsNames: new[] { "other.host" });

        string pin = DevCertificatePinning.ComputeSha256Fingerprint(
            server.Certificate);

        await using var connection = new TlsChatConnection(pin);
        await Assert.ThrowsAnyAsync<Exception>(
            () => connection.ConnectCoreAsync("127.0.0.1", server.Port, default, "chatapp.lan"));
    }

    [Fact]
    public async Task TransferChannel_CorrectPinAndMatchingSan_Accepts()
    {
        using var server = new TlsLoopbackServer(
            sanDnsNames: new[] { "localhost", "chatapp.lan" });

        string pin = DevCertificatePinning.ComputeSha256Fingerprint(
            server.Certificate);

        await using var transfer = new FileTransferClient(pin);
        await transfer.ConnectAsync("127.0.0.1", server.Port, tlsHost: "chatapp.lan");
    }

    [Fact]
    public async Task TransferChannel_WrongPin_IsRejected()
    {
        using var server = new TlsLoopbackServer(
            sanDnsNames: new[] { "localhost", "chatapp.lan" });

        string wrongPin = new('b', 64);

        await using var transfer = new FileTransferClient(wrongPin);
        await Assert.ThrowsAnyAsync<Exception>(
            () => transfer.ConnectAsync("127.0.0.1", server.Port, tlsHost: "chatapp.lan"));
    }

    [Fact]
    public async Task TransferChannel_CorrectPinWithMismatchedSan_IsRejected()
    {
        using var server = new TlsLoopbackServer(
            sanDnsNames: new[] { "other.host" });

        string pin = DevCertificatePinning.ComputeSha256Fingerprint(
            server.Certificate);

        await using var transfer = new FileTransferClient(pin);
        await Assert.ThrowsAnyAsync<Exception>(
            () => transfer.ConnectAsync("127.0.0.1", server.Port, tlsHost: "chatapp.lan"));
    }

    // ------------------------------------------------------------------
    // Helper: in-memory TLS loopback listener (isolated, timeout-bounded)
    // ------------------------------------------------------------------

    /// <summary>
    /// A minimal TLS echo listener bound to 127.0.0.1 on an ephemeral
    /// port. Accepts one connection, performs the server side of the
    /// TLS handshake, then closes. The certificate is generated in
    /// memory with the requested SAN DNS names.
    /// </summary>
    private sealed class TlsLoopbackServer : IDisposable
    {
        private readonly TcpListener _listener =
            new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _acceptTask;

        public TlsLoopbackServer(IEnumerable<string> sanDnsNames)
        {
            Certificate = CreateSelfSigned(sanDnsNames);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _acceptTask = AcceptAndHandshakeAsync(_cts.Token);
        }

        public X509Certificate2 Certificate { get; }

        public int Port { get; }

        /// <summary>Server-side handshake exception, if any (diagnostics).</summary>
        public Exception? ServerError { get; private set; }

        private async Task AcceptAndHandshakeAsync(CancellationToken ct)
        {
            try
            {
                TcpClient client = await _listener.AcceptTcpClientAsync(ct);
                using (client)
                {
                    using var ssl = new SslStream(client.GetStream());
                    using var timeout = CancellationTokenSource
                        .CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(TimeSpan.FromSeconds(10));
                    await ssl.AuthenticateAsServerAsync(
                        new SslServerAuthenticationOptions
                        {
                            ServerCertificate = Certificate
                        },
                        timeout.Token);

                    // TLS 1.3 servers send post-handshake messages
                    // (session tickets) after the handshake completes.
                    // Disposing immediately would surface as EOF on the
                    // client mid-handshake, so hold the connection open
                    // briefly to let the client finish cleanly.
                    await Task.Delay(TimeSpan.FromMilliseconds(500),
                        timeout.Token);
                }
            }
            catch (OperationCanceledException)
            {
                // Normal shutdown.
            }
            catch (Exception ex)
            {
                // Client-side rejection surfaces on the client; the
                // server side just ends the connection. Kept for
                // diagnostics when an accept test fails unexpectedly.
                ServerError = ex;
            }
        }

        private static X509Certificate2 CreateSelfSigned(
            IEnumerable<string> sanDnsNames)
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
                new X509KeyUsageExtension(
                    X509KeyUsageFlags.DigitalSignature |
                    X509KeyUsageFlags.KeyEncipherment,
                    true));
            request.CertificateExtensions.Add(
                new X509EnhancedKeyUsageExtension(
                    new OidCollection { new("1.3.6.1.5.5.7.3.1") },
                    true));

            var san = new SubjectAlternativeNameBuilder();
            foreach (string dns in sanDnsNames)
                san.AddDnsName(dns);
            request.CertificateExtensions.Add(san.Build());

            X509Certificate2 created = request.CreateSelfSigned(
                Now.AddMinutes(-5), Now.AddYears(1));

            // TLS 1.3 on Windows cannot use ephemeral RSA keys directly
            // from CreateSelfSigned ("the platform does not support
            // ephemeral keys"). Re-importing through a PFX round-trip
            // materializes the key in a temporary key store, which the
            // platform's TLS provider accepts. Test-only helper; the
            // production generator (PfxDiagnostic) already exports to
            // PFX files on disk.
            byte[] pfx = created.Export(
                X509ContentType.Pfx, "test-only-password");
            created.Dispose();

            // X509CertificateLoader is .NET 9+; the classic constructor
            // performs the same PFX import on .NET 8.
            return new X509Certificate2(pfx, "test-only-password");
        }

        public void Dispose()
        {
            _cts.Cancel();
            _listener.Stop();
            try { _acceptTask.Wait(TimeSpan.FromSeconds(2)); }
            catch { /* handshake may have failed client-side */ }
            _cts.Dispose();
            Certificate.Dispose();
        }
    }
}

/// <summary>
/// Test accessor for MainWindow.ResolveServerHost (exposed via
/// InternalsVisibleTo from Chat.Client.Wpf).
/// </summary>
public static class MainWindowHostResolver
{
    public static string ResolveServerHost()
        => Chat.Client.Wpf.MainWindow.ResolveServerHost();
}
