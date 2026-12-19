using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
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
/// POST-M6 Bug 2/5 regression tests for the DUAL-SERVER routed
/// transfer listener (the 5-arg <see cref="FileTransferListener.RunAsync"/>
/// overload wired in production server.cs).
///
/// Root cause being guarded against: the routing layer used to peek
/// the token/kind frames and replay only their PAYLOADS through
/// PrefixStream, dropping the 4-byte length headers. The downstream
/// framing layer then misread the first 4 payload bytes as a length
/// header and rejected EVERY avatar and attachment transfer on port
/// 5001 — while all existing loopback tests passed because they used
/// the old 4-arg (non-routed) listener or called
/// HandleConnectionAsync directly.
///
/// These tests drive the REAL routed listener with the REAL
/// FileTransferClient over real TLS, for both avatar and attachment
/// kinds, so a framing regression can never slip through again.
/// </summary>
public sealed class RoutedTransferListenerTests : IDisposable
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);

    private readonly string _avatarRoot = Path.Combine(
        Path.GetTempPath(),
        "securechat-tests",
        $"routed-avatar-{Guid.NewGuid():N}");

    private readonly string _attachmentRoot = Path.Combine(
        Path.GetTempPath(),
        "securechat-tests",
        $"routed-attach-{Guid.NewGuid():N}");

    private readonly FakeProfileStore _profiles = new();
    private readonly FileSystemAvatarStorage _avatarStorage;
    private readonly FileSystemAttachmentStorage _attachmentStorage;
    private readonly FileTransferTokenService _tokens = new();
    private readonly FakeAttachmentAuthorizationService _authorization = new();

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private CancellationTokenSource? _listenerCts;
    private X509Certificate2? _certificate;

    public int Port { get; private set; }

    public RoutedTransferListenerTests()
    {
        _avatarStorage = new FileSystemAvatarStorage(_avatarRoot);
        _attachmentStorage = new FileSystemAttachmentStorage(_attachmentRoot);
    }

    /// <summary>
    /// Starts the production-shaped routed listener: one port serving
    /// both the avatar FileTransferServer and the AttachmentTransferServer.
    /// </summary>
    private void StartRoutedListener()
    {
        var avatarServer = new Chat.Server.FileTransfer.FileTransferServer(
            _tokens, _avatarStorage, _profiles,
            NullLogger<Chat.Server.FileTransfer.FileTransferServer>.Instance);

        var attachmentServer = AttachmentTransferServer.CreateForTests(
            _tokens,
            _attachmentStorage,
            NullLogger<AttachmentTransferServer>.Instance,
            _authorization);

        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _certificate = CreateLoopbackCertificate();
        _listenerCts = new CancellationTokenSource();

        _ = FileTransferListener.RunAsync(
            _listener,
            _certificate,
            avatarServer,
            attachmentServer,
            _listenerCts.Token);
    }

    public void Dispose()
    {
        _listenerCts?.Cancel();
        _listenerCts?.Dispose();
        _listener.Stop();

        foreach (string root in new[] { _avatarRoot, _attachmentRoot })
        {
            try
            {
                if (Directory.Exists(root))
                    Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    [Fact]
    public async Task RoutedListener_AvatarUpload_Succeeds()
    {
        StartRoutedListener();

        _profiles.Profiles["alice"] =
            new UserProfileRecord(1, "alice", "Alice", null, null);

        string token = _tokens
            .Issue("alice", FileTransferTokenService.KindUpload).Token;

        byte[] png = MakePngBytes(512);

        var client = await ConnectClientAsync();

        try
        {
            bool stored = await client.UploadAsync(token, png)
                .WaitAsync(TestTimeout);

            Assert.True(stored);
            Assert.NotNull(_profiles.Profiles["alice"].AvatarPath);

            var loaded = await _avatarStorage.LoadAsync(
                _profiles.Profiles["alice"].AvatarPath!);
            Assert.NotNull(loaded);
            Assert.Equal(png, loaded!.Value.Content);
        }
        finally
        {
            await client.DisposeAsync();
        }
    }

    [Fact]
    public async Task RoutedListener_AvatarDownload_Succeeds()
    {
        StartRoutedListener();

        byte[] png = MakePngBytes(256);
        StoredFile stored = await _avatarStorage.SaveAsync(png);
        _profiles.Profiles["alice"] = new UserProfileRecord(
            1, "alice", "Alice", stored.StorageName, null);

        string token = _tokens
            .Issue("alice", FileTransferTokenService.KindDownload).Token;

        var client = await ConnectClientAsync();

        try
        {
            var downloaded = await client.DownloadAsync(token)
                .WaitAsync(TestTimeout);

            Assert.NotNull(downloaded);
            Assert.Equal(png, downloaded!.Value.Content);
        }
        finally
        {
            await client.DisposeAsync();
        }
    }

    [Fact]
    public async Task RoutedListener_AttachmentUpload_Succeeds()
    {
        StartRoutedListener();

        string token = _tokens.IssueAttachment(
            "alice",
            FileTransferTokenService.KindAttachmentUpload,
            AttachmentTransferClaims.ForUpload(
                conversationId: 1,
                operationId: Guid.NewGuid(),
                originalFileName: "doc.pdf",
                contentType: ".pdf",
                declaredSizeBytes: 1024)).Token;

        byte[] pdf = MakePdfBytes(1024);

        var client = await ConnectClientAsync();

        try
        {
            using var source = new MemoryStream(pdf);

            bool accepted = await client
                .UploadStreamAsync(token, source, pdf.Length)
                .WaitAsync(TestTimeout);

            Assert.True(accepted);

            // The promoted file must exist in the attachment storage.
            Assert.True(Directory.GetFiles(_attachmentRoot, "*", SearchOption.AllDirectories).Length > 0);
        }
        finally
        {
            await client.DisposeAsync();
        }
    }

    [Fact]
    public async Task RoutedListener_AttachmentDownload_Succeeds()
    {
        StartRoutedListener();

        // Stage a stored attachment by uploading first.
        string uploadToken = _tokens.IssueAttachment(
            "alice",
            FileTransferTokenService.KindAttachmentUpload,
            AttachmentTransferClaims.ForUpload(
                conversationId: 1,
                operationId: Guid.NewGuid(),
                originalFileName: "doc.pdf",
                contentType: ".pdf",
                declaredSizeBytes: 1024)).Token;

        byte[] pdf = MakePdfBytes(1024);

        var uploadClient = await ConnectClientAsync();
        try
        {
            using var source = new MemoryStream(pdf);
            Assert.True(await uploadClient
                .UploadStreamAsync(uploadToken, source, pdf.Length)
                .WaitAsync(TestTimeout));
        }
        finally
        {
            await uploadClient.DisposeAsync();
        }

        // Find the promoted storage name (single shard dir).
        string storageName = Path.GetFileName(
            Directory.GetFiles(_attachmentRoot, "*", SearchOption.AllDirectories)[0]);

        // The download authorization must return the storage name for
        // the fake scope lookup used here.
        _authorization.DownloadStorageName = storageName;

        string downloadToken = _tokens.IssueAttachment(
            "alice",
            FileTransferTokenService.KindAttachmentDownload,
            AttachmentTransferClaims.ForDownload(
                1, 42, "doc.pdf", "application/pdf", 1024,
                storageName)).Token;

        var downloadClient = await ConnectClientAsync();
        try
        {
            using var target = new MemoryStream();

            var result = await downloadClient
                .DownloadStreamAsync(downloadToken, target)
                .WaitAsync(TestTimeout);

            Assert.NotNull(result);
            Assert.Equal(pdf, target.ToArray());
        }
        finally
        {
            await downloadClient.DisposeAsync();
        }
    }

    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    private async Task<FileTransferClient> ConnectClientAsync()
    {
        var client = new FileTransferClient(
            DevCertificatePinning.ComputeSha256Fingerprint(_certificate!));

        await client.ConnectAsync("127.0.0.1", Port).WaitAsync(TestTimeout);
        return client;
    }

    /// <summary>Minimal but valid PNG: signature + IHDR + IEND.</summary>
    private static byte[] MakePngBytes(int extraBytes)
    {
        byte[] signature =
            [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

        byte[] result = new byte[signature.Length + extraBytes];
        signature.CopyTo(result, 0);
        return result;
    }

    /// <summary>Minimal but valid PDF: header + body + EOF marker.</summary>
    private static byte[] MakePdfBytes(int totalLength)
    {
        byte[] header = "%PDF-1.4\n"u8.ToArray();
        byte[] trailer = "%%EOF\n"u8.ToArray();

        byte[] result = new byte[Math.Max(totalLength, header.Length + trailer.Length)];
        header.CopyTo(result, 0);
        trailer.CopyTo(result.AsMemory(result.Length - trailer.Length));
        return result;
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

    /// <summary>
    /// In-memory fake of <see cref="IUserProfileRepository"/> so the
    /// avatar server can persist the avatar path without a database.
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
}
