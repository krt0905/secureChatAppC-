using Chat.Protocol;
using Chat.Server;
using Chat.Server.Core.Files;
using Chat.Server.Core.Profiles;
using Chat.Server.FileTransfer;
using Chat.Server.Handlers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Chat.Server.Tests;

/// <summary>
/// M3-T4 unit tests for the file-transfer token service. Pure
/// in-memory: no sockets, no TLS, no database, no file system.
/// </summary>
public class FileTransferTokenServiceTests
{
    private static FileTransferTokenService CreateService(
        TimeSpan? lifetime = null,
        Func<DateTimeOffset>? utcNow = null) =>
        new(lifetime, utcNow);

    [Fact]
    public void Issue_ReturnsToken_WithUsernameAndKind()
    {
        var service = CreateService();

        var ticket = service.Issue("alice", FileTransferTokenService.KindUpload);

        Assert.False(string.IsNullOrWhiteSpace(ticket.Token));
        Assert.Equal(64, ticket.Token.Length); // 256-bit hex
        Assert.Equal("alice", ticket.Username);
        Assert.Equal(FileTransferTokenService.KindUpload, ticket.Kind);
        Assert.True(ticket.ExpiresAtUtc > DateTimeOffset.UtcNow);
    }

    [Fact]
    public void Issue_TokensAreUnique()
    {
        var service = CreateService();

        string a = service.Issue("alice", FileTransferTokenService.KindUpload).Token;
        string b = service.Issue("alice", FileTransferTokenService.KindUpload).Token;

        Assert.NotEqual(a, b);
    }

    [Fact]
    public void Redeem_ValidToken_ReturnsTicket_AndConsumesIt()
    {
        var service = CreateService();
        var ticket = service.Issue("alice", FileTransferTokenService.KindUpload);

        var redeemed = service.Redeem(ticket.Token, FileTransferTokenService.KindUpload);

        Assert.NotNull(redeemed);
        Assert.Equal("alice", redeemed!.Username);

        // Single use: second redemption fails.
        Assert.Null(service.Redeem(ticket.Token, FileTransferTokenService.KindUpload));
    }

    [Fact]
    public void Redeem_UnknownToken_ReturnsNull()
    {
        var service = CreateService();

        Assert.Null(service.Redeem("nonexistent", FileTransferTokenService.KindUpload));
    }

    [Fact]
    public void Redeem_ExpiredToken_ReturnsNull()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var service = CreateService(
            lifetime: TimeSpan.FromSeconds(60),
            utcNow: () => now);

        var ticket = service.Issue("alice", FileTransferTokenService.KindUpload);

        // Advance the clock past the TTL.
        now = now.AddSeconds(61);

        Assert.Null(service.Redeem(ticket.Token, FileTransferTokenService.KindUpload));
    }

    [Fact]
    public void Redeem_WrongKind_ReturnsNull()
    {
        var service = CreateService();
        var upload = service.Issue("alice", FileTransferTokenService.KindUpload);

        // An upload token must not authorize a download.
        Assert.Null(service.Redeem(upload.Token, FileTransferTokenService.KindDownload));
    }

    [Fact]
    public void Issue_InvalidKind_Throws()
    {
        var service = CreateService();

        Assert.Throws<ArgumentException>(
            () => service.Issue("alice", "delete_everything"));
    }

    [Fact]
    public void Issue_EmptyUsername_Throws()
    {
        var service = CreateService();

        Assert.Throws<ArgumentException>(
            () => service.Issue("", FileTransferTokenService.KindUpload));
    }
}

/// <summary>
/// M3-T4 unit tests for <see cref="ImageFormatValidator"/> (magic-byte
/// content sniffing) and the avatar size cap.
/// </summary>
public class ImageFormatValidatorTests
{
    private const long MaxBytes = FileTransferLimits.MaxAvatarBytes;

    public static IEnumerable<object[]> ValidSamples()
    {
        yield return new object[]
        {
            AvatarContentTypes.Jpeg,
            new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10 }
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

    [Theory]
    [MemberData(nameof(ValidSamples))]
    public void Validate_AcceptsAllowedFormats(string expectedType, byte[] content)
    {
        var (result, contentType) = ImageFormatValidator.Validate(content, MaxBytes);

        Assert.Equal(ImageFormatCheckResult.Ok, result);
        Assert.Equal(expectedType, contentType);
    }

    [Fact]
    public void Validate_RejectsTextFile()
    {
        byte[] content = "definitely not an image"u8.ToArray();

        var (result, contentType) = ImageFormatValidator.Validate(content, MaxBytes);

        Assert.Equal(ImageFormatCheckResult.Unsupported, result);
        Assert.Null(contentType);
    }

    [Fact]
    public void Validate_RejectsGif()
    {
        byte[] content = [0x47, 0x49, 0x46, 0x38, 0x39, 0x61]; // GIF89a

        var (result, _) = ImageFormatValidator.Validate(content, MaxBytes);

        Assert.Equal(ImageFormatCheckResult.Unsupported, result);
    }

    [Fact]
    public void Validate_RejectsEmptyContent()
    {
        var (result, _) = ImageFormatValidator.Validate([], MaxBytes);

        Assert.Equal(ImageFormatCheckResult.Empty, result);
    }

    [Fact]
    public void Validate_RejectsOversizedContent_BeforeFormatCheck()
    {
        // Even valid JPEG magic is rejected when the size cap is hit.
        byte[] content = [0xFF, 0xD8, 0xFF, 0xE0];
        byte[] oversized = new byte[MaxBytes + 1];
        Array.Copy(content, oversized, content.Length);

        var (result, _) = ImageFormatValidator.Validate(oversized, MaxBytes);

        Assert.Equal(ImageFormatCheckResult.TooLarge, result);
    }

    [Fact]
    public void Validate_AcceptsContentAtExactlyMaxSize()
    {
        byte[] content = new byte[MaxBytes];
        content[0] = 0xFF;
        content[1] = 0xD8;
        content[2] = 0xFF;

        var (result, _) = ImageFormatValidator.Validate(content, MaxBytes);

        Assert.Equal(ImageFormatCheckResult.Ok, result);
    }

    [Theory]
    [InlineData(AvatarContentTypes.Jpeg, ".jpg")]
    [InlineData(AvatarContentTypes.Png, ".png")]
    [InlineData(AvatarContentTypes.Webp, ".webp")]
    public void ExtensionFor_MapsContentTypes(string contentType, string expected)
    {
        Assert.Equal(expected, ImageFormatValidator.ExtensionFor(contentType));
    }
}

/// <summary>
/// M3-T4 handler tests for users.avatar_upload_token /
/// users.avatar_download_token on the main connection. Pure
/// in-memory: FakeMessageContext + FakeUserProfileRepository.
/// </summary>
public class AvatarTokenHandlerTests : IDisposable
{
    private readonly ServiceProvider _provider;
    private readonly FakeUserProfileRepository _fakeProfiles;
    private readonly FileTransferTokenService _tokens;

    /// <summary>Endpoint options handed to the handlers (mutable per test).</summary>
    private FileTransferEndpointOptions _endpointOptions =
        new() { AdvertisedHost = null, Port = 5001 };

    public AvatarTokenHandlerTests()
    {
        _fakeProfiles = new FakeUserProfileRepository();
        _tokens = new FileTransferTokenService();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IFileTransferTokenService>(_tokens);
        services.AddSingleton<IUserProfileRepository>(_fakeProfiles);
        services.AddSingleton(_ => _endpointOptions);
        services.AddSingleton<AvatarUploadTokenMessageHandler>();
        services.AddSingleton<AvatarDownloadTokenMessageHandler>();

        _provider = services.BuildServiceProvider();
    }

    public void Dispose() => _provider.Dispose();

    private AvatarUploadTokenMessageHandler UploadHandler =>
        _provider.GetRequiredService<AvatarUploadTokenMessageHandler>();

    private AvatarDownloadTokenMessageHandler DownloadHandler =>
        _provider.GetRequiredService<AvatarDownloadTokenMessageHandler>();

    private static ChatMessage CreateEnvelope(string type, object payload) =>
        new()
        {
            Version = ProtocolVersion.V1,
            Type = type,
            RequestId = "req-1",
            Payload = System.Text.Json.JsonSerializer.SerializeToElement(payload)
        };

    private static Contracts.UsersAvatarTokenResult? ReadResult(
        FakeMessageContext context)
    {
        ChatMessage? sent = context.SingleSent();

        if (sent is null || sent.Type != MessageTypes.UsersAvatarTokenResult)
            return null;

        return sent.GetPayload<Contracts.UsersAvatarTokenResult>();
    }

    // ------------------------------------------------------------------
    // Authorization
    // ------------------------------------------------------------------

    [Fact]
    public async Task UploadToken_Unauthenticated_IsRejected()
    {
        var context = new FakeMessageContext();

        await UploadHandler.HandleAsync(
            context, CreateEnvelope(MessageTypes.UsersAvatarUploadToken, new { }));

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal("unauthorized", result.ErrorCode);
        Assert.Null(result.TransferToken);
    }

    [Fact]
    public async Task DownloadToken_Unauthenticated_IsRejected()
    {
        var context = new FakeMessageContext();

        await DownloadHandler.HandleAsync(
            context, CreateEnvelope(MessageTypes.UsersAvatarDownloadToken, new { }));

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal("unauthorized", result.ErrorCode);
    }

    [Fact]
    public async Task UploadToken_UnknownUser_IsRejected()
    {
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("ghost");

        await UploadHandler.HandleAsync(
            context, CreateEnvelope(MessageTypes.UsersAvatarUploadToken, new { }));

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal("not_found", result.ErrorCode);
    }

    // ------------------------------------------------------------------
    // Token issuance
    // ------------------------------------------------------------------

    [Fact]
    public async Task UploadToken_AuthenticatedUser_IssuesSingleUseToken()
    {
        _fakeProfiles.Profiles["alice"] = new UserProfileRecord(
            1, "alice", "Alice A", null, null);

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await UploadHandler.HandleAsync(
            context, CreateEnvelope(MessageTypes.UsersAvatarUploadToken, new { }));

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.False(string.IsNullOrWhiteSpace(result.TransferToken));
        Assert.Equal(5001, result.Port);

        // The token redeems exactly once as an upload ticket.
        var ticket = _tokens.Redeem(
            result.TransferToken!, FileTransferTokenService.KindUpload);
        Assert.NotNull(ticket);
        Assert.Equal("alice", ticket!.Username);
        Assert.Null(_tokens.Redeem(
            result.TransferToken!, FileTransferTokenService.KindUpload));
    }

    // ------------------------------------------------------------------
    // M3-T4.1: transfer endpoint selection
    // ------------------------------------------------------------------

    [Fact]
    public async Task UploadToken_NoAdvertisedHost_HostIsNull()
    {
        _fakeProfiles.Profiles["alice"] = new UserProfileRecord(
            1, "alice", "Alice A", null, null);

        _endpointOptions = new FileTransferEndpointOptions
        {
            AdvertisedHost = null,
            Port = 6001
        };

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await UploadHandler.HandleAsync(
            context, CreateEnvelope(MessageTypes.UsersAvatarUploadToken, new { }));

        var result = ReadResult(context);

        Assert.NotNull(result);
        Assert.True(result!.Success);

        // No hardcoded 127.0.0.1 advertisement: the client reuses its
        // chat-connection host when the advertised host is absent.
        Assert.Null(result.Host);
        Assert.Equal(6001, result.Port);
    }

    [Fact]
    public async Task UploadToken_ConfiguredHost_IsAdvertised()
    {
        _fakeProfiles.Profiles["alice"] = new UserProfileRecord(
            1, "alice", "Alice A", null, null);

        _endpointOptions = new FileTransferEndpointOptions
        {
            AdvertisedHost = "chat.example.com",
            Port = 7002
        };

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await UploadHandler.HandleAsync(
            context, CreateEnvelope(MessageTypes.UsersAvatarUploadToken, new { }));

        var result = ReadResult(context);

        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.Equal("chat.example.com", result.Host);
        Assert.Equal(7002, result.Port);
    }

    [Fact]
    public async Task DownloadToken_NoAdvertisedHost_HostIsNull()
    {
        _fakeProfiles.Profiles["alice"] = new UserProfileRecord(
            1, "alice", "Alice A", "stored-avatar.png", null);

        _endpointOptions = new FileTransferEndpointOptions
        {
            AdvertisedHost = null,
            Port = 6001
        };

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await DownloadHandler.HandleAsync(
            context,
            CreateEnvelope(MessageTypes.UsersAvatarDownloadToken, new { }));

        var result = ReadResult(context);

        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.Null(result.Host);
        Assert.Equal(6001, result.Port);
    }

    [Theory]
    [InlineData(null, null, null, 5001)]      // nothing configured → default port, no host
    [InlineData("", "", null, 5001)]         // empty values behave like absent
    [InlineData("chat.example.com", "8100", "chat.example.com", 8100)]
    [InlineData("  chat.example.com  ", "8100", "chat.example.com", 8100)] // trimmed
    [InlineData("chat.example.com", "not-a-port", "chat.example.com", 5001)] // bad port → default
    [InlineData("chat.example.com", "0", "chat.example.com", 5001)]          // out of range → default
    [InlineData("chat.example.com", "70000", "chat.example.com", 5001)]      // out of range → default
    public void FromEnvironment_ParsesHostAndPort(
        string? hostEnv,
        string? portEnv,
        string? expectedHost,
        int expectedPort)
    {
        var options = FileTransferEndpointOptions.FromEnvironment(name =>
            name == FileTransferEndpointOptions.TransferHostVariable
                ? hostEnv
                : name == FileTransferEndpointOptions.TransferPortVariable
                    ? portEnv
                    : null);

        Assert.Equal(expectedHost, options.AdvertisedHost);
        Assert.Equal(expectedPort, options.Port);
    }

    [Fact]
    public async Task DownloadToken_OwnAvatar_IssuesToken()
    {
        _fakeProfiles.Profiles["alice"] = new UserProfileRecord(
            1, "alice", "Alice A", "stored-avatar.png", null);

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await DownloadHandler.HandleAsync(
            context,
            CreateEnvelope(MessageTypes.UsersAvatarDownloadToken, new { }));

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.Equal("stored-avatar.png", result.AvatarPath);
        Assert.NotNull(result.TransferToken);
    }

    [Fact]
    public async Task DownloadToken_NoAvatar_ReturnsNotFound()
    {
        _fakeProfiles.Profiles["alice"] = new UserProfileRecord(
            1, "alice", "Alice A", null, null);

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await DownloadHandler.HandleAsync(
            context,
            CreateEnvelope(MessageTypes.UsersAvatarDownloadToken, new { }));

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal("not_found", result.ErrorCode);
    }

    [Fact]
    public async Task DownloadToken_UnknownUser_ReturnsNotFound_NoEnumeration()
    {
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await DownloadHandler.HandleAsync(
            context,
            CreateEnvelope(MessageTypes.UsersAvatarDownloadToken,
                new { username = "no_such_user" }));

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal("not_found", result.ErrorCode);
    }

    [Fact]
    public async Task DownloadToken_OtherUsersAvatar_IssuesTokenForThatUser()
    {
        // Public profile data: any authenticated user may view/download.
        _fakeProfiles.Profiles["bob"] = new UserProfileRecord(
            2, "bob", "Bob B", "bob-avatar.jpg", null);

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await DownloadHandler.HandleAsync(
            context,
            CreateEnvelope(MessageTypes.UsersAvatarDownloadToken,
                new { username = "bob" }));

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.True(result!.Success);

        var ticket = _tokens.Redeem(
            result.TransferToken!, FileTransferTokenService.KindDownload);
        Assert.NotNull(ticket);
        Assert.Equal("bob", ticket!.Username);
    }
}

/// <summary>
/// M3-T4 dispatcher-level regression: the avatar token envelopes must
/// be routed by the real MessageDispatcher (same failure mode as the
/// M3-T3 users.update_profile silent drop).
/// </summary>
public class AvatarDispatcherRoutingTests : IDisposable
{
    private readonly ServiceProvider _provider;
    private readonly FakeUserProfileRepository _fakeProfiles;
    private readonly FileTransferTokenService _tokens;

    public AvatarDispatcherRoutingTests()
    {
        _fakeProfiles = new FakeUserProfileRepository();
        _tokens = new FileTransferTokenService();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IFileTransferTokenService>(_tokens);
        services.AddSingleton<IUserProfileRepository>(_fakeProfiles);
        services.AddSingleton(new FileTransferEndpointOptions
        {
            AdvertisedHost = null,
            Port = 5001
        });
        services.AddSingleton<AvatarUploadTokenMessageHandler>();
        services.AddSingleton<AvatarDownloadTokenMessageHandler>();
        services.AddSingleton<IMessageHandler>(sp =>
            sp.GetRequiredService<AvatarUploadTokenMessageHandler>());
        services.AddSingleton<IMessageHandler>(sp =>
            sp.GetRequiredService<AvatarDownloadTokenMessageHandler>());
        services.AddSingleton<MessageDispatcher>();

        _provider = services.BuildServiceProvider();
    }

    public void Dispose() => _provider.Dispose();

    private MessageDispatcher Dispatcher =>
        _provider.GetRequiredService<MessageDispatcher>();

    private static ChatMessage CreateEnvelope(string type, object payload) =>
        new()
        {
            Version = ProtocolVersion.V1,
            Type = type,
            RequestId = "req-1",
            Payload = System.Text.Json.JsonSerializer.SerializeToElement(payload)
        };

    [Fact]
    public async Task AvatarUploadToken_RoutesThroughDispatcher()
    {
        _fakeProfiles.Profiles["alice"] = new UserProfileRecord(
            1, "alice", "Alice A", null, null);

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.UsersAvatarUploadToken, new { }));

        Assert.True(handled);

        ChatMessage? sent = context.SingleSent();
        Assert.NotNull(sent);
        Assert.Equal(MessageTypes.UsersAvatarTokenResult, sent!.Type);
        Assert.Equal("req-1", sent.RequestId);
    }

    [Fact]
    public async Task AvatarDownloadToken_RoutesThroughDispatcher()
    {
        _fakeProfiles.Profiles["alice"] = new UserProfileRecord(
            1, "alice", "Alice A", "a.png", null);

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.UsersAvatarDownloadToken, new { }));

        Assert.True(handled);

        ChatMessage? sent = context.SingleSent();
        Assert.NotNull(sent);
        Assert.Equal(MessageTypes.UsersAvatarTokenResult, sent!.Type);
    }

    [Fact]
    public async Task AvatarUploadToken_Unauthenticated_DispatcherRejects()
    {
        var context = new FakeMessageContext();

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.UsersAvatarUploadToken, new { }));

        Assert.True(handled);

        var result = context.SingleSent()!
            .GetPayload<Contracts.UsersAvatarTokenResult>();
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal("unauthorized", result.ErrorCode);
    }
}
