using System.Text.Json;
using Chat.Protocol;
using Chat.Server;
using Chat.Server.Core.Auth;
using Chat.Server.Core.Friends;
using Chat.Server.Core.Profiles;
using Chat.Server.Handlers;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Chat.Server.Tests;

/// <summary>
/// M3-T3 handler unit tests for users.get_profile / users.update_profile.
/// Pure in-memory: no TCP, no TLS, no PostgreSQL. Uses
/// FakeMessageContext (records sent envelopes) and a fake
/// IUserProfileRepository.
/// </summary>
public class UserProfileHandlerTests : IDisposable
{
    private readonly ServiceProvider _provider;
    private readonly FakeUserProfileRepository _fakeProfiles;
    private readonly FakeProfileFriendRepository _fakeFriends = new();
    private readonly FakeProfileAccountRepository _fakeAccounts = new();

    public UserProfileHandlerTests()
    {
        _fakeProfiles = new FakeUserProfileRepository();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IUserProfileRepository>(_fakeProfiles);
        services.AddSingleton<IFriendRepository>(_fakeFriends);
        services.AddSingleton<IAccountRepository>(_fakeAccounts);
        services.AddSingleton<UserProfileMessageHandler>();

        _provider = services.BuildServiceProvider();
    }

    public void Dispose() => _provider.Dispose();

    private UserProfileMessageHandler Handler =>
        _provider.GetRequiredService<UserProfileMessageHandler>();

    private static ChatMessage CreateEnvelope(string type, object payload) =>
        new()
        {
            Version = ProtocolVersion.V1,
            Type = type,
            RequestId = "req-1",
            Payload = JsonSerializer.SerializeToElement(payload)
        };

    private static Contracts.UsersProfileResult? ReadResult(
        FakeMessageContext context)
    {
        ChatMessage? sent = context.SingleSent();

        if (sent is null || sent.Type != MessageTypes.UsersProfileResult)
            return null;

        return sent.GetPayload<Contracts.UsersProfileResult>();
    }

    // ------------------------------------------------------------------
    // Authentication
    // ------------------------------------------------------------------

    [Fact]
    public async Task Unauthenticated_GetProfile_IsRejected()
    {
        var context = new FakeMessageContext();

        await Handler.HandleAsync(
            context,
            CreateEnvelope(MessageTypes.UsersGetProfile, new { }));

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal("unauthorized", result.ErrorCode);
        Assert.Null(result.Username);
    }

    [Fact]
    public async Task Unauthenticated_UpdateProfile_IsRejected()
    {
        var context = new FakeMessageContext();

        await Handler.HandleAsync(
            context,
            CreateEnvelope(MessageTypes.UsersUpdateProfile,
                new { displayName = "New Name" }));

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal("unauthorized", result.ErrorCode);
    }

    // ------------------------------------------------------------------
    // View own profile
    // ------------------------------------------------------------------

    [Fact]
    public async Task GetOwnProfile_ReturnsProfile()
    {
        _fakeProfiles.Profiles["alice"] = new UserProfileRecord(
            1, "alice", "Alice A", null, null);

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await Handler.HandleAsync(
            context,
            CreateEnvelope(MessageTypes.UsersGetProfile, new { }));

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.Equal("alice", result.Username);
        Assert.Equal("Alice A", result.DisplayName);
    }

    // ------------------------------------------------------------------
    // View another user's public profile
    // ------------------------------------------------------------------

    [Fact]
    public async Task GetOtherUsersProfile_ReturnsProfile()
    {
        _fakeProfiles.Profiles["bob"] = new UserProfileRecord(
            2, "bob", "Bob B", null, null);
        // The visibility check resolves the caller's account id.
        _fakeAccounts.Accounts["alice"] = new AccountRecord(
            1, "alice", "ALICE", [], [], 600_000);

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await Handler.HandleAsync(
            context,
            CreateEnvelope(MessageTypes.UsersGetProfile,
                new { username = "bob" }));

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.Equal("bob", result.Username);
        Assert.Equal("Bob B", result.DisplayName);
    }

    [Fact]
    public async Task GetUnknownUsersProfile_ReturnsNotFound_WithoutLeakingExistence()
    {
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await Handler.HandleAsync(
            context,
            CreateEnvelope(MessageTypes.UsersGetProfile,
                new { username = "ghost" }));

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal("not_found", result.ErrorCode);
    }

    // ------------------------------------------------------------------
    // Update display name
    // ------------------------------------------------------------------

    [Fact]
    public async Task UpdateDisplayName_Succeeds_ForOwnProfile()
    {
        _fakeProfiles.Profiles["alice"] = new UserProfileRecord(
            1, "alice", "Alice A", null, null);

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await Handler.HandleAsync(
            context,
            CreateEnvelope(MessageTypes.UsersUpdateProfile,
                new { displayName = "  Alice Prime  " }));

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.Equal("updated", result.ErrorCode);
        Assert.Equal("Alice Prime", result.DisplayName);
        Assert.Equal("Alice Prime", _fakeProfiles.Profiles["alice"].DisplayName);
    }

    [Fact]
    public async Task UpdateDisplayName_TrimsWhitespace()
    {
        _fakeProfiles.Profiles["alice"] = new UserProfileRecord(
            1, "alice", "Alice A", null, null);

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await Handler.HandleAsync(
            context,
            CreateEnvelope(MessageTypes.UsersUpdateProfile,
                new { displayName = "   Padded Name   " }));

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.Equal("Padded Name", result.DisplayName);
    }

    // ------------------------------------------------------------------
    // Display name validation
    // ------------------------------------------------------------------

    [Fact]
    public async Task UpdateDisplayName_Empty_IsRejected()
    {
        _fakeProfiles.Profiles["alice"] = new UserProfileRecord(
            1, "alice", "Alice A", null, null);

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await Handler.HandleAsync(
            context,
            CreateEnvelope(MessageTypes.UsersUpdateProfile,
                new { displayName = "   " }));

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal("invalid_display_name", result.ErrorCode);
    }

    [Fact]
    public async Task UpdateDisplayName_TooLong_IsRejected()
    {
        _fakeProfiles.Profiles["alice"] = new UserProfileRecord(
            1, "alice", "Alice A", null, null);

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await Handler.HandleAsync(
            context,
            CreateEnvelope(MessageTypes.UsersUpdateProfile,
                new { displayName = new string('x', 101) }));

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal("invalid_display_name", result.ErrorCode);
    }

    [Fact]
    public async Task UpdateDisplayName_Exactly100Chars_IsAccepted()
    {
        _fakeProfiles.Profiles["alice"] = new UserProfileRecord(
            1, "alice", "Alice A", null, null);

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await Handler.HandleAsync(
            context,
            CreateEnvelope(MessageTypes.UsersUpdateProfile,
                new { displayName = new string('x', 100) }));

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.True(result!.Success);
    }

    [Fact]
    public async Task UpdateDisplayName_WithControlCharacters_IsRejected()
    {
        _fakeProfiles.Profiles["alice"] = new UserProfileRecord(
            1, "alice", "Alice A", null, null);

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await Handler.HandleAsync(
            context,
            CreateEnvelope(MessageTypes.UsersUpdateProfile,
                new { displayName = "bad\u0007name" }));

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal("invalid_display_name", result.ErrorCode);
    }

    [Fact]
    public async Task UpdateDisplayName_MissingPayload_IsRejected()
    {
        _fakeProfiles.Profiles["alice"] = new UserProfileRecord(
            1, "alice", "Alice A", null, null);

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await Handler.HandleAsync(
            context,
            CreateEnvelope(MessageTypes.UsersUpdateProfile, new { }));

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal("invalid_request", result.ErrorCode);
    }

    // ------------------------------------------------------------------
    // Authorization: username is immutable, cross-user edits impossible
    // ------------------------------------------------------------------

    [Fact]
    public async Task UpdateDisplayName_AlwaysTargetsCaller_OtherUserUnaffected()
    {
        // Even if the payload tries to reference another user, the
        // handler resolves the target from the authenticated identity.
        _fakeProfiles.Profiles["alice"] = new UserProfileRecord(
            1, "alice", "Alice A", null, null);
        _fakeProfiles.Profiles["bob"] = new UserProfileRecord(
            2, "bob", "Bob B", null, null);

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await Handler.HandleAsync(
            context,
            CreateEnvelope(MessageTypes.UsersUpdateProfile,
                new { username = "bob", displayName = "Hacked" }));

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.Equal("alice", result.Username);

        // Bob's profile is untouched; only Alice's changed.
        Assert.Equal("Bob B", _fakeProfiles.Profiles["bob"].DisplayName);
        Assert.Equal("Hacked", _fakeProfiles.Profiles["alice"].DisplayName);
    }

    [Fact]
    public async Task UpdateDisplayName_UsernameNeverChanges()
    {
        _fakeProfiles.Profiles["alice"] = new UserProfileRecord(
            1, "alice", "Alice A", null, null);

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await Handler.HandleAsync(
            context,
            CreateEnvelope(MessageTypes.UsersUpdateProfile,
                new { displayName = "New Name" }));

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.Equal("alice", result.Username);
    }

    [Fact]
    public async Task UpdateDisplayName_WithoutProfileRow_ReturnsNotFound()
    {
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("ghost");

        await Handler.HandleAsync(
            context,
            CreateEnvelope(MessageTypes.UsersUpdateProfile,
                new { displayName = "New Name" }));

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal("not_found", result.ErrorCode);
    }
}

/// <summary>
/// In-memory IUserProfileRepository fake keyed by username.
/// </summary>
internal sealed class FakeUserProfileRepository : IUserProfileRepository
{
    public Dictionary<string, UserProfileRecord> Profiles { get; } =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>M4-T2: server-side settings rows keyed by user id;
    /// users without an entry return null (column defaults apply).</summary>
    public Dictionary<long, UserSettingsRecord> Settings { get; } = new();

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

    /// <summary>M3-T4: in-memory avatar swap returning the previous id.</summary>
    public Task<(bool Success, string? PreviousStorageName)> UpdateAvatarPathAsync(
        long userId, string storageName,
        CancellationToken cancellationToken = default)
    {
        var match = Profiles.Values
            .FirstOrDefault(p => p.UserId == userId);

        if (match is null)
            return Task.FromResult((false, (string?)null));

        Profiles[match.Username] = match with { AvatarPath = storageName };
        return Task.FromResult((true, match.AvatarPath));
    }

    /// <summary>
    /// M4-T1: in-memory partial case-insensitive search over username
    /// and display name, excluding the requesting user, ordered by
    /// username (ordinal) and capped at maxResults.
    /// </summary>
    public Task<IReadOnlyList<UserProfileRecord>> SearchAsync(
        string query, string excludeNormalizedUsername, int maxResults,
        CancellationToken cancellationToken = default)
    {
        string normalizedQuery = query.Trim().ToUpperInvariant();
        string normalizedExcluded = excludeNormalizedUsername.Trim().ToUpperInvariant();

        List<UserProfileRecord> matches = Profiles.Values
            .Where(p =>
                !p.Username.ToUpperInvariant().Equals(normalizedExcluded) &&
                (p.Username.Contains(normalizedQuery, StringComparison.OrdinalIgnoreCase) ||
                 p.DisplayName.Contains(normalizedQuery, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(p => p.Username, StringComparer.Ordinal)
            .Take(maxResults)
            .ToList();

        return Task.FromResult<IReadOnlyList<UserProfileRecord>>(matches);
    }

    /// <summary>M4-T2: in-memory settings read (defaults to EVERYONE).</summary>
    public Task<UserSettingsRecord?> GetSettingsAsync(
        long userId, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(Settings.TryGetValue(userId, out var s)
            ? s
            : null);
    }

    /// <summary>Biology task: in-memory full-row biology replace.</summary>
    public Task<bool> UpdateBiologyAsync(
        long userId,
        DateOnly? birthDate,
        string? gender,
        string? address,
        string? phoneNumber,
        bool shareBioWithFriends,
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
}

/// <summary>
/// Biology task: minimal IFriendRepository fake for the profile
/// handler's friends-only visibility check.
/// </summary>
internal sealed class FakeProfileFriendRepository : IFriendRepository
{
    /// <summary>Canonical (min, max) id pairs that are accepted friends.</summary>
    public HashSet<(long, long)> FriendPairs { get; } = new();

    public Task<bool> AreFriendsAsync(
        long userId1, long userId2,
        CancellationToken cancellationToken = default)
    {
        long id1 = Math.Min(userId1, userId2);
        long id2 = Math.Max(userId1, userId2);
        return Task.FromResult(FriendPairs.Contains((id1, id2)));
    }

    public Task<FriendRequestSendStatus> SendRequestAsync(
        long senderId, long receiverId,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<IReadOnlyList<FriendRequestSummary>> ListIncomingAsync(
        long receiverId, CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<FriendRequestSummary>>([]);

    public Task<IReadOnlyList<FriendRequestSummary>> ListOutgoingAsync(
        long senderId, CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<FriendRequestSummary>>([]);

    public Task<FriendRequestRespondStatus> AcceptRequestAsync(
        long requestId, long receiverId,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<FriendRequestRespondStatus> RejectRequestAsync(
        long requestId, long receiverId,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<IReadOnlyList<FriendSummary>> ListFriendsAsync(
        long userId, CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<FriendSummary>>([]);

    public Task<bool> RemoveFriendAsync(
        long userId, long friendId,
        CancellationToken cancellationToken = default)
        => Task.FromResult(false);

    public Task<BlockUserStatus> BlockUserAsync(
        long blockerId, long blockedId,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<UnblockUserStatus> UnblockUserAsync(
        long blockerId, long blockedId,
        CancellationToken cancellationToken = default)
        => Task.FromResult(UnblockUserStatus.NotFound);

    public Task<IReadOnlyList<BlockedUserSummary>> ListBlockedUsersAsync(
        long blockerId, CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<BlockedUserSummary>>([]);

    public Task<bool> IsBlockedAsync(
        long blockerId, long blockedId,
        CancellationToken cancellationToken = default)
        => Task.FromResult(false);
}

/// <summary>
/// Biology task: minimal IAccountRepository fake resolving the
/// caller's account id for the visibility check.
/// </summary>
internal sealed class FakeProfileAccountRepository : IAccountRepository
{
    public Dictionary<string, AccountRecord> Accounts { get; } =
        new(StringComparer.OrdinalIgnoreCase);

    public Task<bool> RegisterAsync(
        string username, string password, PasswordHasher hasher,
        CancellationToken cancellationToken = default)
    {
        Accounts[username] = new AccountRecord(
            Accounts.Count + 1, username,
            username.Trim().ToUpperInvariant(), [], [], 600_000);
        return Task.FromResult(true);
    }

    public Task<AccountRecord?> FindByUsernameAsync(
        string username, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(Accounts.TryGetValue(username, out var a)
            ? a
            : null);
    }
}
