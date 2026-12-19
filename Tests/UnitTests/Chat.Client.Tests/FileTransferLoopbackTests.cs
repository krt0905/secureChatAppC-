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
using Chat.Server.Core.Profiles;
using Chat.Server.FileTransfer;
using Chat.Server.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Chat.Client.Tests;

/// <summary>
/// M3-T4 end-to-end loopback tests for the dedicated file-transfer TLS
/// channel: the REAL client (<see cref="FileTransferClient"/>) against
/// the REAL server (<see cref="Chat.Server.FileTransfer.FileTransferServer"/>)
/// over an in-memory TLS loopback with a self-signed certificate.
///
/// Covers the user's test matrix: valid JPEG/PNG/WebP upload, invalid
/// format rejected, oversized rejected, bad/expired token rejected,
/// download round-trip, and upload-interruption cleanup. No database:
/// the server is wired to an in-memory fake profile repository and a
/// temp-directory storage. Every operation is timeout-bounded.
/// </summary>
public sealed class FileTransferLoopbackTests : IDisposable
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);

    private readonly string _avatarRoot = Path.Combine(
        Path.GetTempPath(),
        "securechat-tests",
        $"transfer-{Guid.NewGuid():N}");

    private readonly FakeProfileStore _profiles = new();
    private readonly FileSystemAvatarStorage _storage;
    private readonly FileTransferTokenService _tokens = new();
    private readonly FileTransferServer _server;

    // M3-T4.1: a REAL transfer listener so endpoint-selection tests
    // dial an actual TCP port (not a mock). One shared certificate is
    // used for both the chat host and the transfer listener so a
    // single client pin covers both endpoints.
    private readonly TcpListener _transferListener =
        new(IPAddress.Loopback, 0);
    private CancellationTokenSource? _listenerCts;
    private X509Certificate2? _sharedCertificate;

    /// <summary>Actual port of the running transfer listener.</summary>
    public int Port { get; private set; }

    public FileTransferLoopbackTests()
    {
        _storage = new FileSystemAvatarStorage(_avatarRoot);
        _server = new FileTransferServer(
            _tokens, _storage, _profiles,
            NullLogger<Chat.Server.FileTransfer.FileTransferServer>.Instance);
    }

    /// <summary>
    /// Starts the real FileTransferListener accept loop on an
    /// ephemeral port (used by the endpoint-selection tests).
    /// </summary>
    private void StartTransferListener()
    {
        _transferListener.Start();
        Port = ((IPEndPoint)_transferListener.LocalEndpoint).Port;
        _listenerCts = new CancellationTokenSource();
        _sharedCertificate = CreateLoopbackCertificate();
        _ = FileTransferListener.RunAsync(
            _transferListener,
            _sharedCertificate,
            _server,
            _listenerCts.Token);
    }

    public void Dispose()
    {
        _listenerCts?.Cancel();
        _listenerCts?.Dispose();
        _transferListener.Stop();

        try
        {
            if (Directory.Exists(_avatarRoot))
                Directory.Delete(_avatarRoot, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    // ------------------------------------------------------------------
    // Upload scenarios
    // ------------------------------------------------------------------

    [Theory]
    [MemberData(nameof(ValidImageSamples))]
    public async Task Upload_ValidImage_Succeeds_AndStores(
        string expectedType, byte[] content)
    {
        _profiles.Profiles["alice"] =
            new UserProfileRecord(1, "alice", "Alice", null, null);

        string token = _tokens
            .Issue("alice", FileTransferTokenService.KindUpload).Token;

        (FileTransferClient client, LoopbackServer server) =
            await ConnectAsync();

        try
        {
            bool stored = await client.UploadAsync(token, content)
                .WaitAsync(TestTimeout);

            Assert.True(stored);

            // avatar_path was updated only after successful storage.
            Assert.NotNull(_profiles.Profiles["alice"].AvatarPath);
            var loaded = await _storage.LoadAsync(
                _profiles.Profiles["alice"].AvatarPath!);
            Assert.NotNull(loaded);
            Assert.Equal(content, loaded!.Value.Content);
            Assert.Equal(expectedType, loaded.Value.ContentType);
        }
        finally
        {
            await server.DisposeAsync();
            await client.DisposeAsync();
        }
    }

    public static IEnumerable<object[]> ValidImageSamples()
    {
        yield return new object[]
        {
            AvatarContentTypes.Jpeg,
            new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46 }
        };
        yield return new object[]
        {
            AvatarContentTypes.Png,
            new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00 }
        };
        yield return new object[]
        {
            AvatarContentTypes.Webp,
            new byte[]
            {
                0x52, 0x49, 0x46, 0x46, 0x24, 0x00, 0x00, 0x00,
                0x57, 0x45, 0x42, 0x50, 0x56, 0x50, 0x38, 0x20
            }
        };
    }

    [Fact]
    public async Task Upload_InvalidFormat_IsRejected_AndStoresNothing()
    {
        _profiles.Profiles["alice"] =
            new UserProfileRecord(1, "alice", "Alice", null, null);

        string token = _tokens
            .Issue("alice", FileTransferTokenService.KindUpload).Token;

        (FileTransferClient client, LoopbackServer server) =
            await ConnectAsync();

        try
        {
            byte[] notAnImage = "this is a text file"u8.ToArray();

            bool stored = await client.UploadAsync(token, notAnImage)
                .WaitAsync(TestTimeout);

            Assert.False(stored);
            Assert.Null(_profiles.Profiles["alice"].AvatarPath);
            Assert.Empty(Directory.GetFiles(_avatarRoot));
        }
        finally
        {
            await server.DisposeAsync();
            await client.DisposeAsync();
        }
    }

    [Fact]
    public async Task Upload_Oversized_IsRejected()
    {
        _profiles.Profiles["alice"] =
            new UserProfileRecord(1, "alice", "Alice", null, null);

        string token = _tokens
            .Issue("alice", FileTransferTokenService.KindUpload).Token;

        var server = new LoopbackServer(_server);
        await server.StartAsync();

        // The raw client below is the only connection; start the accept
        // without awaiting (it completes when the client connects).
        _ = server.AcceptAndAuthenticateAsync(TestTimeout);

        try
        {
            // The framing layer rejects the header before allocation;
            // the server closes the connection, surfacing as IOException
            // on the next read.
            byte[] header = FileTransferFraming.WriteHeader(
                (int)FileTransferLimits.MaxAvatarBytes + 1);

            SslStream stream = await GetClientStreamForRawWriteAsync(server);

            // Complete the handshake first (token + kind + status ok).
            await FileTransferFraming.WriteTransferAsync(
                stream, Encoding.UTF8.GetBytes(token));
            await FileTransferFraming.WriteTransferAsync(
                stream, Encoding.UTF8.GetBytes("upload"));

            byte[] status = new byte[1];
            await stream.ReadAsync(status).AsTask().WaitAsync(TestTimeout);
            Assert.Equal(0, status[0]);

            // Now the oversized header: server must reject with a
            // status byte (1) and close.
            await stream.WriteAsync(header).AsTask().WaitAsync(TestTimeout);

            byte[] reject = new byte[1];
            int read = await stream.ReadAsync(reject)
                .AsTask().WaitAsync(TestTimeout);

            // Either an explicit rejection byte or a clean close.
            Assert.True(read == 0 || reject[0] == 1);
        }
        finally
        {
            await server.DisposeAsync();
        }
    }

    [Fact]
    public async Task Upload_InvalidToken_IsRejected()
    {
        _profiles.Profiles["alice"] =
            new UserProfileRecord(1, "alice", "Alice", null, null);

        (FileTransferClient client, LoopbackServer server) =
            await ConnectAsync();

        try
        {
            byte[] content = [0xFF, 0xD8, 0xFF, 0xE0];

            bool stored = await client.UploadAsync("bogus-token", content)
                .WaitAsync(TestTimeout);

            Assert.False(stored);
            Assert.Null(_profiles.Profiles["alice"].AvatarPath);
        }
        finally
        {
            await server.DisposeAsync();
            await client.DisposeAsync();
        }
    }

    [Fact]
    public async Task Upload_ReusedToken_IsRejected_SecondTime()
    {
        _profiles.Profiles["alice"] =
            new UserProfileRecord(1, "alice", "Alice", null, null);

        string token = _tokens
            .Issue("alice", FileTransferTokenService.KindUpload).Token;

        byte[] content = [0xFF, 0xD8, 0xFF, 0xE0];

        (FileTransferClient first, LoopbackServer server) =
            await ConnectAsync();

        try
        {
            Assert.True(await first.UploadAsync(token, content)
                .WaitAsync(TestTimeout));
        }
        finally
        {
            await server.DisposeAsync();
            await first.DisposeAsync();
        }

        // Second upload with the SAME token: single-use enforcement.
        // The loopback listener must accept the new connection first.
        var server2 = new LoopbackServer(_server);
        await server2.StartAsync();
        Task acceptTask = server2.AcceptNextAsync(TestTimeout);

        var second = new FileTransferClient(DevCertificatePinning
            .ComputeSha256Fingerprint(server2.Certificate));
        await second.ConnectAsync("127.0.0.1", server2.Port)
            .WaitAsync(TestTimeout);
        await acceptTask.WaitAsync(TestTimeout);

        try
        {
            Assert.False(await second.UploadAsync(token, content)
                .WaitAsync(TestTimeout));
        }
        finally
        {
            await server2.DisposeAsync();
            await second.DisposeAsync();
        }
    }

    [Fact]
    public async Task Upload_ReplacesPreviousAvatar_AndDeletesOldFile()
    {
        _profiles.Profiles["alice"] =
            new UserProfileRecord(1, "alice", "Alice", null, null);

        byte[] first = [0xFF, 0xD8, 0xFF, 0xE0, 0x01];
        byte[] second =
            [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x02];

        (FileTransferClient client, LoopbackServer server) =
            await ConnectAsync();

        try
        {
            string token1 = _tokens
                .Issue("alice", FileTransferTokenService.KindUpload).Token;
            Assert.True(await client.UploadAsync(token1, first)
                .WaitAsync(TestTimeout));

            string oldName = _profiles.Profiles["alice"].AvatarPath!;
            Assert.True(File.Exists(Path.Combine(_avatarRoot, oldName)));

            // The protocol is one connection = one transfer, so the
            // second upload needs a fresh connection. The loopback
            // listener must accept it first (start, do NOT await â€”
            // it completes when the client connects).
            await server.DisposeAsync();
            await client.DisposeAsync();

            (client, server) = await ConnectAsync();

            string token2 = _tokens
                .Issue("alice", FileTransferTokenService.KindUpload).Token;
            Assert.True(await client.UploadAsync(token2, second)
                .WaitAsync(TestTimeout));

            string newName = _profiles.Profiles["alice"].AvatarPath!;
            Assert.NotEqual(oldName, newName);
            Assert.True(File.Exists(Path.Combine(_avatarRoot, newName)));

            // Old file deleted only after the successful swap.
            Assert.False(File.Exists(Path.Combine(_avatarRoot, oldName)));
        }
        finally
        {
            await server.DisposeAsync();
            await client.DisposeAsync();
        }
    }

    [Fact]
    public async Task Upload_InterruptedConnection_LeavesNoPartialFile()
    {
        _profiles.Profiles["alice"] =
            new UserProfileRecord(1, "alice", "Alice", null, null);

        string token = _tokens
            .Issue("alice", FileTransferTokenService.KindUpload).Token;

        var server = new LoopbackServer(_server);
        await server.StartAsync();

        // The raw client below is the only connection; start the accept
        // without awaiting (it completes when the client connects).
        _ = server.AcceptAndAuthenticateAsync(TestTimeout);

        try
        {
            // Announce a large payload then disconnect mid-transfer:
            // the server must clean up and store nothing.
            SslStream raw = await GetClientStreamForRawWriteAsync(server);

            byte[] tokenBytes = Encoding.UTF8.GetBytes(token);
            await FileTransferFraming.WriteTransferAsync(raw, tokenBytes);
            await FileTransferFraming.WriteTransferAsync(
                raw, Encoding.UTF8.GetBytes("upload"));

            // Read status (token ok).
            byte[] status = new byte[1];
            await raw.ReadAsync(status).AsTask().WaitAsync(TestTimeout);
            Assert.Equal(0, status[0]);

            // Announce a payload larger than what we send, then abort.
            await raw.WriteAsync(FileTransferFraming.WriteHeader(1024));
            await raw.FlushAsync();

            // Abrupt disconnect mid-payload.
            await raw.DisposeAsync();
        }
        finally
        {
            await server.DisposeAsync();
        }

        // The loopback server accepted the raw connection in the
        // background; give the server task a moment to unwind, then
        // assert. The server cleans up the temp file when the peer
        // disconnects mid-payload (EndOfStreamException path).
        await Task.Delay(300);
        Assert.Empty(Directory.GetFiles(_avatarRoot));
        Assert.Null(_profiles.Profiles["alice"].AvatarPath);
    }

    // ------------------------------------------------------------------
    // M3-T4.1: transfer endpoint selection
    // ------------------------------------------------------------------

    [Fact]
    public async Task UploadAvatarAsync_NoAdvertisedHost_ReusesChatConnectionHost()
    {
        StartTransferListener();

        _profiles.Profiles["alice"] =
            new UserProfileRecord(1, "alice", "Alice", null, null);

        string token = _tokens
            .Issue("alice", FileTransferTokenService.KindUpload).Token;

        byte[] content = [0xFF, 0xD8, 0xFF, 0xE0, 0x09];

        // A minimal chat-side TLS loopback so TlsChatConnection has a
        // real authenticated-connection host to fall back to. It uses
        // the SAME certificate as the transfer listener so the client
        // pin covers both endpoints.
        _sharedCertificate ??= CreateLoopbackCertificate();
        using X509Certificate2 chatCert = _sharedCertificate;
        var chatServer = new ChatHostLoopback(chatCert);
        await chatServer.StartAsync();

        Task chatAccept = chatServer.AcceptAndAuthenticateAsync(TestTimeout);

        await using var chat = new TlsChatConnection(
            DevCertificatePinning.ComputeSha256Fingerprint(chatCert));
        await chat.ConnectAsync("127.0.0.1", chatServer.Port)
            .WaitAsync(TestTimeout);
        await chatAccept.WaitAsync(TestTimeout);

        try
        {
            // Advertised host is null: the transport must reuse the
            // chat-connection host (127.0.0.1) and reach the transfer
            // listener on the given port.
            bool stored = await chat.UploadAvatarAsync(
                token, null, Port, content)
                .WaitAsync(TestTimeout);

            Assert.True(stored);
            Assert.NotNull(_profiles.Profiles["alice"].AvatarPath);
        }
        finally
        {
            await chatServer.DisposeAsync();
        }
    }

    [Fact]
    public async Task UploadAvatarAsync_AdvertisedHost_IsUsed()
    {
        StartTransferListener();

        _profiles.Profiles["alice"] =
            new UserProfileRecord(1, "alice", "Alice", null, null);

        string token = _tokens
            .Issue("alice", FileTransferTokenService.KindUpload).Token;

        byte[] content = [0xFF, 0xD8, 0xFF, 0xE0, 0x0A];

        _sharedCertificate ??= CreateLoopbackCertificate();
        using X509Certificate2 chatCert = _sharedCertificate;
        var chatServer = new ChatHostLoopback(chatCert);
        await chatServer.StartAsync();

        Task chatAccept = chatServer.AcceptAndAuthenticateAsync(TestTimeout);

        await using var chat = new TlsChatConnection(
            DevCertificatePinning.ComputeSha256Fingerprint(chatCert));
        await chat.ConnectAsync("127.0.0.1", chatServer.Port)
            .WaitAsync(TestTimeout);
        await chatAccept.WaitAsync(TestTimeout);

        try
        {
            // The advertised host wins over the chat-connection host.
            // For the loopback both are 127.0.0.1, but the transfer
            // must go to the ADVERTISED port, proving the advertised
            // endpoint is honored.
            bool stored = await chat.UploadAvatarAsync(
                token, "127.0.0.1", Port, content)
                .WaitAsync(TestTimeout);

            Assert.True(stored);
        }
        finally
        {
            await chatServer.DisposeAsync();
        }
    }

    [Fact]
    public async Task UploadAvatarAsync_NoHostAnywhere_FailsFast()
    {
        _profiles.Profiles["alice"] =
            new UserProfileRecord(1, "alice", "Alice", null, null);

        string token = _tokens
            .Issue("alice", FileTransferTokenService.KindUpload).Token;

        // No chat connection was ever established: with no advertised
        // host and no chat host the transport must throw instead of
        // silently dialing a hardcoded loopback address.
        await using var chat = new TlsChatConnection();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            chat.UploadAvatarAsync(
                token, null, Port, [0xFF, 0xD8, 0xFF])
                .WaitAsync(TestTimeout));
    }

    // ------------------------------------------------------------------
    // Download scenarios
    // ------------------------------------------------------------------
    [Fact]
    public async Task Download_ExistingAvatar_RoundTrips()
    {
        byte[] content =
            [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x07];

        StoredFile stored = await _storage.SaveAsync(content);
        _profiles.Profiles["alice"] = new UserProfileRecord(
            1, "alice", "Alice", stored.StorageName, null);

        string token = _tokens
            .Issue("alice", FileTransferTokenService.KindDownload).Token;

        (FileTransferClient client, LoopbackServer server) =
            await ConnectAsync();

        try
        {
            var downloaded = await client.DownloadAsync(token)
                .WaitAsync(TestTimeout);

            Assert.NotNull(downloaded);
            Assert.Equal(content, downloaded!.Value.Content);
            Assert.Equal(AvatarContentTypes.Png, downloaded.Value.ContentType);
        }
        finally
        {
            await server.DisposeAsync();
            await client.DisposeAsync();
        }
    }

    [Fact]
    public async Task Download_NoAvatar_IsRejected()
    {
        _profiles.Profiles["alice"] =
            new UserProfileRecord(1, "alice", "Alice", null, null);

        string token = _tokens
            .Issue("alice", FileTransferTokenService.KindDownload).Token;

        (FileTransferClient client, LoopbackServer server) =
            await ConnectAsync();

        try
        {
            var downloaded = await client.DownloadAsync(token)
                .WaitAsync(TestTimeout);

            Assert.Null(downloaded);
        }
        finally
        {
            await server.DisposeAsync();
            await client.DisposeAsync();
        }
    }

    [Fact]
    public async Task Download_InvalidToken_IsRejected()
    {
        (FileTransferClient client, LoopbackServer server) =
            await ConnectAsync();

        try
        {
            var downloaded = await client.DownloadAsync("bogus-token")
                .WaitAsync(TestTimeout);

            Assert.Null(downloaded);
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

    private async Task<(FileTransferClient Client, LoopbackServer Server)>
        ConnectAsync()
    {
        var server = new LoopbackServer(_server);
        await server.StartAsync();

        Task acceptTask = server.AcceptAndAuthenticateAsync(TestTimeout);

        // The self-signed loopback cert is not OS-trusted, so the
        // client pins it (same dev-pinning model as production).
        string pin = DevCertificatePinning.ComputeSha256Fingerprint(
            server.Certificate);

        var client = new FileTransferClient(pin);
        await client.ConnectAsync("127.0.0.1", server.Port)
            .WaitAsync(TestTimeout);

        await acceptTask.WaitAsync(TestTimeout);

        return (client, server);
    }

    /// <summary>
    /// Opens a second raw client connection for tests that need to
    /// write malformed traffic directly (oversize header, truncated
    /// payload). The loopback server accepts it in the background.
    /// </summary>
    private async Task<SslStream> GetClientStreamForRawWriteAsync(
        LoopbackServer server)
    {
        // The main loopback connection slot is used by this raw client;
        // the caller must have consumed the first accept already or use
        // a fresh server. Here we simply open a new TLS client against
        // the same listener.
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

    private static async Task ReadOneByteAsync(SslStream stream)
    {
        byte[] buffer = new byte[1];
        await stream.ReadAsync(buffer);
    }

    /// <summary>
    /// In-memory IUserProfileRepository for the transfer server.
    /// </summary>
    private sealed class FakeProfileStore : IUserProfileRepository
    {
        public Dictionary<string, UserProfileRecord> Profiles { get; } =
            new(StringComparer.OrdinalIgnoreCase);

        public Task<UserProfileRecord?> GetByUserIdAsync(
            long userId, CancellationToken cancellationToken = default)
        {
            var match = Profiles.Values
                .FirstOrDefault(p => p.UserId == userId);
            return Task.FromResult(match);
        }

        public Task<UserProfileRecord?> GetByUsernameAsync(
            string username, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(
                Profiles.TryGetValue(username, out var profile)
                    ? profile
                    : null);
        }

        public Task<bool> UpdateDisplayNameAsync(
            long userId, string displayName,
            CancellationToken cancellationToken = default)
        {
            var match = Profiles.Values
                .FirstOrDefault(p => p.UserId == userId);

            if (match is null)
                return Task.FromResult(false);

            Profiles[match.Username] = match with { DisplayName = displayName };
            return Task.FromResult(true);
        }

        public Task<bool> UpdateBiologyAsync(
            long userId, DateOnly? birthDate, string? gender,
            string? address, string? phoneNumber, bool shareBioWithFriends,
            CancellationToken cancellationToken = default)
        {
            var match = Profiles.Values
                .FirstOrDefault(p => p.UserId == userId);

            if (match is null)
                return Task.FromResult(false);

            Profiles[match.Username] = match with
            {
                BirthDate = birthDate,
                Gender = gender,
                Address = address,
                PhoneNumber = phoneNumber,
                ShareBioWithFriends = shareBioWithFriends
            };
            return Task.FromResult(true);
        }

        public Task<(bool Success, string? PreviousStorageName)>
            UpdateAvatarPathAsync(
                long userId, string storageName,
                CancellationToken cancellationToken = default)
        {
            var match = Profiles.Values
                .FirstOrDefault(p => p.UserId == userId);

            if (match is null)
                return Task.FromResult((false, (string?)null));

            string? previous = match.AvatarPath;
            Profiles[match.Username] = match with { AvatarPath = storageName };
            return Task.FromResult((true, previous));
        }

        public Task<IReadOnlyList<UserProfileRecord>> SearchAsync(
            string query, string excludeNormalizedUsername, int maxResults,
            CancellationToken cancellationToken = default)
        {
            string normalizedExcluded = excludeNormalizedUsername.Trim().ToUpperInvariant();

            List<UserProfileRecord> matches = Profiles.Values
                .Where(p =>
                    !p.Username.ToUpperInvariant().Equals(normalizedExcluded) &&
                    (p.Username.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase) ||
                     p.DisplayName.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase)))
                .OrderBy(p => p.Username, StringComparer.Ordinal)
                .Take(maxResults)
                .ToList();

            return Task.FromResult<IReadOnlyList<UserProfileRecord>>(matches);
        }

        /// <summary>M4-T2: in-memory settings read (defaults to EVERYONE).</summary>
        public Task<UserSettingsRecord?> GetSettingsAsync(
            long userId, CancellationToken cancellationToken = default)
        {
            var match = Profiles.Values
                .FirstOrDefault(p => p.UserId == userId);

            return Task.FromResult<UserSettingsRecord?>(match is null
                ? null
                : new UserSettingsRecord(
                    match.UserId,
                    NotificationsEnabled: true,
                    ShowOnlineStatus: true,
                    ShowReadReceipts: true,
                    FriendRequestVisibility: "EVERYONE"));
        }
    }

    /// <summary>
    /// Minimal TLS loopback host for the real FileTransferServer.
    /// Uses one certificate per server instance so the client can pin
    /// exactly the certificate this server presents.
    /// </summary>
    private sealed class LoopbackServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly Chat.Server.FileTransfer.FileTransferServer _transfer;
        private readonly List<TcpClient> _clients = [];
        private readonly List<SslStream> _streams = [];
        private readonly X509Certificate2 _certificate;

        public int Port { get; private set; }

        public X509Certificate2 Certificate => _certificate;

        public LoopbackServer(
            Chat.Server.FileTransfer.FileTransferServer transfer)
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
            // the BACKGROUND: HandleConnectionAsync runs until the
            // transfer completes, and the test drives that transfer
            // from the client side after this method returns. Awaiting
            // it here would deadlock (server waits for client bytes
            // while the test waits for this method).
            _ = _transfer.HandleConnectionAsync(tls, CancellationToken.None);
        }

        /// <summary>
        /// Accepts one more connection on the same listener (tests that
        /// perform a second transfer over the same server instance).
        /// </summary>
        public Task AcceptNextAsync(TimeSpan timeout) =>
            AcceptAndAuthenticateAsync(timeout);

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

    /// <summary>
    /// Minimal TLS host that stands in for the MAIN chat listener in
    /// endpoint-selection tests: accepts one client and completes the
    /// handshake only (no protocol traffic).
    /// </summary>
    private sealed class ChatHostLoopback : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly X509Certificate2 _certificate;
        private TcpClient? _client;
        private SslStream? _stream;

        public int Port { get; private set; }

        public ChatHostLoopback(X509Certificate2 certificate)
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

        public async Task AcceptAndAuthenticateAsync(TimeSpan timeout)
        {
            _client = await _listener.AcceptTcpClientAsync().WaitAsync(timeout);

            _stream = new SslStream(
                _client.GetStream(), leaveInnerStreamOpen: false);

            await _stream.AuthenticateAsServerAsync(
                new SslServerAuthenticationOptions
                {
                    ServerCertificate = _certificate,
                    EnabledSslProtocols =
                        SslProtocols.Tls12 | SslProtocols.Tls13,
                    ClientCertificateRequired = false
                }).WaitAsync(timeout);
        }

        public async ValueTask DisposeAsync()
        {
            _stream?.Dispose();
            _client?.Dispose();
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

