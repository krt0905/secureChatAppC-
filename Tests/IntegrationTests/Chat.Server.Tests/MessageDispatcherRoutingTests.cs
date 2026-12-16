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
/// M3-T3 final verification regression tests: these exercise
/// <see cref="MessageDispatcher"/> (the real routing path used by the
/// TCP server) rather than calling handlers directly.
///
/// They exist because UserProfileHandlerTests invoke
/// UserProfileMessageHandler.HandleAsync directly and therefore never
/// exercised the registry — which is how the missing
/// "users.update_profile" registration (silent drop, client timeout)
/// escaped detection.
/// </summary>
public class MessageDispatcherRoutingTests : IDisposable
{
    private readonly ServiceProvider _provider;
    private readonly FakeUserProfileRepository _fakeProfiles;
    private readonly FakeFriendRoutingRepository _fakeFriends = new();
    private readonly FakeRoutingAccountRepository _fakeAccounts = new();

    public MessageDispatcherRoutingTests()
    {
        _fakeProfiles = new FakeUserProfileRepository();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IUserProfileRepository>(_fakeProfiles);
        services.AddSingleton<UserProfileMessageHandler>();
        services.AddSingleton<UserProfileUpdateMessageHandler>();
        services.AddSingleton<UserSearchMessageHandler>();
        services.AddSingleton<IFriendRepository>(_fakeFriends);
        services.AddSingleton<IAccountRepository>(_fakeAccounts);
        services.AddSingleton<FriendRequestMessageHandler>();
        services.AddSingleton<FriendListIncomingMessageHandler>();
        services.AddSingleton<FriendRespondMessageHandler>();
        services.AddSingleton<FriendListMessageHandler>();
        services.AddSingleton<FriendRemoveMessageHandler>();
        services.AddSingleton<BlockUserMessageHandler>();
        services.AddSingleton<UnblockUserMessageHandler>();
        services.AddSingleton<BlockedListMessageHandler>();
        // Mirror ServerServiceConfig: the dispatcher resolves
        // IEnumerable<IMessageHandler>, so each handler must also be
        // registered under the interface.
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<UserProfileMessageHandler>());
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<UserProfileUpdateMessageHandler>());
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<UserSearchMessageHandler>());
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<FriendRequestMessageHandler>());
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<FriendListIncomingMessageHandler>());
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<FriendRespondMessageHandler>());
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<FriendListMessageHandler>());
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<FriendRemoveMessageHandler>());
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<BlockUserMessageHandler>());
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<UnblockUserMessageHandler>());
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<BlockedListMessageHandler>());
        services.AddSingleton<MessageDispatcher>();

        _provider = services.BuildServiceProvider();
    }

    public void Dispose() => _provider.Dispose();

    private MessageDispatcher Dispatcher =>
        _provider.GetRequiredService<MessageDispatcher>();

    private static ChatMessage CreateEnvelope(
        string type, object payload, string requestId = "req-1") =>
        new()
        {
            Version = ProtocolVersion.V1,
            Type = type,
            RequestId = requestId,
            Payload = JsonSerializer.SerializeToElement(payload)
        };

    private static Contracts.UsersProfileResult? ReadProfileResult(
        FakeMessageContext context)
    {
        ChatMessage? sent = context.SingleSent();

        if (sent is null || sent.Type != MessageTypes.UsersProfileResult)
            return null;

        return sent.GetPayload<Contracts.UsersProfileResult>();
    }

    [Fact]
    public async Task UsersGetProfile_RoutesToHandler_AndReplies()
    {
        _fakeProfiles.Profiles["alice"] = new UserProfileRecord(
            1, "alice", "Alice A", null, null);

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.UsersGetProfile, new { }));

        Assert.True(handled);

        var result = ReadProfileResult(context);
        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.Equal("alice", result.Username);
        Assert.Equal("Alice A", result.DisplayName);
    }

    [Fact]
    public async Task UsersUpdateProfile_RoutesToHandler_AndReplies()
    {
        // Regression: before the fix no handler was registered for
        // users.update_profile, DispatchAsync returned false without
        // sending anything, and the client timed out.
        _fakeProfiles.Profiles["alice"] = new UserProfileRecord(
            1, "alice", "Alice A", null, null);

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(
                MessageTypes.UsersUpdateProfile,
                new { displayName = "Alice Updated" }));

        Assert.True(handled);

        var result = ReadProfileResult(context);
        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.Equal("updated", result.ErrorCode);
        Assert.Equal("Alice Updated", result.DisplayName);
        Assert.Equal("Alice Updated", _fakeProfiles.Profiles["alice"].DisplayName);
    }

    [Fact]
    public async Task UpdateProfile_Response_PreservesRequestId()
    {
        _fakeProfiles.Profiles["alice"] = new UserProfileRecord(
            1, "alice", "Alice A", null, null);

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(
                MessageTypes.UsersUpdateProfile,
                new { displayName = "Alice Updated" },
                requestId: "corr-42"));

        ChatMessage? sent = context.SingleSent();
        Assert.NotNull(sent);
        Assert.Equal(MessageTypes.UsersProfileResult, sent!.Type);
        Assert.Equal("corr-42", sent.RequestId);
    }

    [Fact]
    public async Task UnknownMessageType_SendsError_NotSilent()
    {
        // Regression: unknown types used to be dropped silently
        // (DispatchAsync returned false with no response), leaving
        // clients to time out.
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope("users.does_not_exist", new { }));

        Assert.False(handled);

        ChatMessage? sent = context.SingleSent();
        Assert.NotNull(sent);
        Assert.Equal(MessageTypes.Error, sent!.Type);
        Assert.Equal("req-1", sent.RequestId);
        Assert.Contains("users.does_not_exist", sent.Payload.ToString());
    }

    [Fact]
    public async Task Unauthenticated_UpdateProfile_IsRejected_ByDispatcher()
    {
        var context = new FakeMessageContext();

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(
                MessageTypes.UsersUpdateProfile,
                new { displayName = "Hacked Name" }));

        Assert.True(handled);

        var result = ReadProfileResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal("unauthorized", result.ErrorCode);
        Assert.Null(result.Username);
    }

    // ------------------------------------------------------------------
    // M4-T1: users.search routing
    // ------------------------------------------------------------------

    [Fact]
    public async Task UsersSearch_RoutesToHandler_AndReplies()
    {
        // Regression guard for the M3-T3 dispatcher lesson: users.search
        // must have its own registration so the envelope is routed and
        // answered instead of being silently dropped.
        _fakeProfiles.Profiles["alice"] = new UserProfileRecord(
            1, "alice", "Alice A", null, null);
        _fakeProfiles.Profiles["bob"] = new UserProfileRecord(
            2, "bob", "Bob B", null, null);

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.UsersSearch, new { query = "bob" }));

        Assert.True(handled);

        ChatMessage? sent = context.SingleSent();
        Assert.NotNull(sent);
        Assert.Equal(MessageTypes.UsersSearchResult, sent!.Type);

        var result = sent.GetPayload<Contracts.UsersSearchResult>();
        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.Contains(result.Users, u => u.Username == "bob");
        Assert.DoesNotContain(result.Users, u => u.Username == "alice");
    }

    [Fact]
    public async Task UsersSearch_Response_PreservesRequestId()
    {
        _fakeProfiles.Profiles["bob"] = new UserProfileRecord(
            2, "bob", "Bob B", null, null);

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(
                MessageTypes.UsersSearch,
                new { query = "bob" },
                requestId: "corr-search-9"));

        ChatMessage? sent = context.SingleSent();
        Assert.NotNull(sent);
        Assert.Equal(MessageTypes.UsersSearchResult, sent!.Type);
        Assert.Equal("corr-search-9", sent.RequestId);
    }

    [Fact]
    public async Task Unauthenticated_UsersSearch_IsRejected_ByDispatcher()
    {
        var context = new FakeMessageContext();

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.UsersSearch, new { query = "bob" }));

        Assert.True(handled);

        ChatMessage? sent = context.SingleSent();
        Assert.NotNull(sent);
        Assert.Equal(MessageTypes.UsersSearchResult, sent!.Type);

        var result = sent.GetPayload<Contracts.UsersSearchResult>();
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal("unauthorized", result.ErrorCode);
    }

    // ------------------------------------------------------------------
    // M4-T2: friends.* routing (same dispatcher lesson: every new
    // message type must be registered or the envelope is silently
    // dropped and the client times out).
    // ------------------------------------------------------------------

    [Fact]
    public async Task FriendsRequest_RoutesToHandler_AndReplies()
    {
        _fakeAccounts.Accounts["alice"] = new AccountRecord(
            1, "alice", "ALICE", [], [], 600_000);
        _fakeAccounts.Accounts["bob"] = new AccountRecord(
            2, "bob", "BOB", [], [], 600_000);

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.FriendsRequest,
                new { username = "bob" }));

        Assert.True(handled);

        ChatMessage? sent = context.SingleSent();
        Assert.NotNull(sent);
        Assert.Equal(MessageTypes.FriendsResult, sent!.Type);

        var result = sent.GetPayload<Contracts.FriendsResult>();
        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.Equal("ok", result.ErrorCode);
    }

    [Fact]
    public async Task FriendsListIncoming_RoutesToHandler_AndReplies()
    {
        _fakeAccounts.Accounts["alice"] = new AccountRecord(
            1, "alice", "ALICE", [], [], 600_000);
        _fakeFriends.Incoming[10] = new FriendRequestSummary(
            10, 2, "bob", "Bob B", DateTimeOffset.UtcNow);

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.FriendsListIncoming,
                new { }));

        Assert.True(handled);

        ChatMessage? sent = context.SingleSent();
        Assert.NotNull(sent);
        Assert.Equal(MessageTypes.FriendsResult, sent!.Type);

        var result = sent.GetPayload<Contracts.FriendsResult>();
        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.Single(result.Items);
        Assert.Equal("bob", result.Items[0].SenderUsername);
    }

    [Fact]
    public async Task FriendsRespond_RoutesToHandler_AndReplies()
    {
        _fakeAccounts.Accounts["alice"] = new AccountRecord(
            1, "alice", "ALICE", [], [], 600_000);

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.FriendsRespond,
                new { requestId = 10, action = "accept" }));

        Assert.True(handled);

        ChatMessage? sent = context.SingleSent();
        Assert.NotNull(sent);
        Assert.Equal(MessageTypes.FriendsResult, sent!.Type);

        var result = sent.GetPayload<Contracts.FriendsResult>();
        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.Equal("accepted", result.ErrorCode);
    }

    [Fact]
    public async Task Friends_Response_PreservesRequestId()
    {
        _fakeAccounts.Accounts["alice"] = new AccountRecord(
            1, "alice", "ALICE", [], [], 600_000);
        _fakeAccounts.Accounts["bob"] = new AccountRecord(
            2, "bob", "BOB", [], [], 600_000);

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(
                MessageTypes.FriendsRequest,
                new { username = "bob" },
                requestId: "corr-friend-7"));

        ChatMessage? sent = context.SingleSent();
        Assert.NotNull(sent);
        Assert.Equal(MessageTypes.FriendsResult, sent!.Type);
        Assert.Equal("corr-friend-7", sent.RequestId);
    }

    [Fact]
    public async Task Unauthenticated_FriendsRequest_IsRejected_ByDispatcher()
    {
        var context = new FakeMessageContext();

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.FriendsRequest,
                new { username = "bob" }));

        Assert.True(handled);

        ChatMessage? sent = context.SingleSent();
        Assert.NotNull(sent);
        Assert.Equal(MessageTypes.FriendsResult, sent!.Type);

        var result = sent.GetPayload<Contracts.FriendsResult>();
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal("unauthorized", result.ErrorCode);
    }

    // ------------------------------------------------------------------
    // M4-T3: friends.list / friends.remove routing (every new message
    // type must be registered or the envelope is silently dropped and
    // the client times out).
    // ------------------------------------------------------------------

    [Fact]
    public async Task FriendsList_RoutesToHandler_AndReplies()
    {
        _fakeAccounts.Accounts["alice"] = new AccountRecord(
            1, "alice", "ALICE", [], [], 600_000);
        _fakeFriends.Friends[2] = new FriendSummary(
            2, "bob", "Bob B", null);

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.FriendsList,
                new { }));

        Assert.True(handled);

        ChatMessage? sent = context.SingleSent();
        Assert.NotNull(sent);
        Assert.Equal(MessageTypes.FriendsListResult, sent!.Type);

        var result = sent.GetPayload<Contracts.FriendsListResult>();
        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.Single(result.Friends);
        Assert.Equal("bob", result.Friends[0].Username);
    }

    [Fact]
    public async Task FriendsRemove_RoutesToHandler_AndReplies()
    {
        _fakeAccounts.Accounts["alice"] = new AccountRecord(
            1, "alice", "ALICE", [], [], 600_000);
        _fakeAccounts.Accounts["bob"] = new AccountRecord(
            2, "bob", "BOB", [], [], 600_000);

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.FriendsRemove,
                new { username = "bob" }));

        Assert.True(handled);

        ChatMessage? sent = context.SingleSent();
        Assert.NotNull(sent);
        Assert.Equal(MessageTypes.FriendsResult, sent!.Type);

        var result = sent.GetPayload<Contracts.FriendsResult>();
        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.Equal("ok", result.ErrorCode);
    }

    [Fact]
    public async Task Unauthenticated_FriendsList_IsRejected_ByDispatcher()
    {
        var context = new FakeMessageContext();

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.FriendsList, new { }));

        Assert.True(handled);

        ChatMessage? sent = context.SingleSent();
        Assert.NotNull(sent);
        Assert.Equal(MessageTypes.FriendsListResult, sent!.Type);

        var result = sent.GetPayload<Contracts.FriendsListResult>();
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal("unauthorized", result.ErrorCode);
    }

    [Fact]
    public async Task Unauthenticated_FriendsRemove_IsRejected_ByDispatcher()
    {
        var context = new FakeMessageContext();

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.FriendsRemove,
                new { username = "bob" }));

        Assert.True(handled);

        ChatMessage? sent = context.SingleSent();
        Assert.NotNull(sent);
        Assert.Equal(MessageTypes.FriendsResult, sent!.Type);

        var result = sent.GetPayload<Contracts.FriendsResult>();
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal("unauthorized", result.ErrorCode);
    }

    // ------------------------------------------------------------------
    // M4-T4: blocks.* routing
    // ------------------------------------------------------------------

    [Fact]
    public async Task BlocksAdd_RoutesToHandler_AndReplies()
    {
        _fakeAccounts.Accounts["alice"] = new AccountRecord(
            1, "alice", "ALICE", [], [], 600_000);
        _fakeAccounts.Accounts["bob"] = new AccountRecord(
            2, "bob", "BOB", [], [], 600_000);

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.BlocksAdd,
                new { username = "bob" }));

        Assert.True(handled);

        ChatMessage? sent = context.SingleSent();
        Assert.NotNull(sent);
        Assert.Equal(MessageTypes.BlocksResult, sent!.Type);

        var result = sent.GetPayload<Contracts.BlocksResult>();
        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.Equal("ok", result.ErrorCode);
    }

    [Fact]
    public async Task BlocksRemove_RoutesToHandler_AndReplies()
    {
        _fakeAccounts.Accounts["alice"] = new AccountRecord(
            1, "alice", "ALICE", [], [], 600_000);
        _fakeAccounts.Accounts["bob"] = new AccountRecord(
            2, "bob", "BOB", [], [], 600_000);

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.BlocksRemove,
                new { username = "bob" }));

        Assert.True(handled);

        ChatMessage? sent = context.SingleSent();
        Assert.NotNull(sent);
        Assert.Equal(MessageTypes.BlocksResult, sent!.Type);

        var result = sent.GetPayload<Contracts.BlocksResult>();
        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.Equal("ok", result.ErrorCode);
    }

    [Fact]
    public async Task BlocksList_RoutesToHandler_AndReplies()
    {
        _fakeAccounts.Accounts["alice"] = new AccountRecord(
            1, "alice", "ALICE", [], [], 600_000);

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.BlocksList, new { }));

        Assert.True(handled);

        ChatMessage? sent = context.SingleSent();
        Assert.NotNull(sent);
        Assert.Equal(MessageTypes.BlocksResult, sent!.Type);

        var result = sent.GetPayload<Contracts.BlocksResult>();
        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.Empty(result!.Blocked);
    }

    [Fact]
    public async Task Unauthenticated_BlocksAdd_IsRejected_ByDispatcher()
    {
        var context = new FakeMessageContext();

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.BlocksAdd,
                new { username = "bob" }));

        Assert.True(handled);

        ChatMessage? sent = context.SingleSent();
        Assert.NotNull(sent);
        Assert.Equal(MessageTypes.BlocksResult, sent!.Type);

        var result = sent.GetPayload<Contracts.BlocksResult>();
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal("unauthorized", result.ErrorCode);
    }

    [Fact]
    public async Task Unauthenticated_BlocksRemove_IsRejected_ByDispatcher()
    {
        var context = new FakeMessageContext();

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.BlocksRemove,
                new { username = "bob" }));

        Assert.True(handled);

        ChatMessage? sent = context.SingleSent();
        Assert.NotNull(sent);
        Assert.Equal(MessageTypes.BlocksResult, sent!.Type);

        var result = sent.GetPayload<Contracts.BlocksResult>();
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal("unauthorized", result.ErrorCode);
    }

    [Fact]
    public async Task Unauthenticated_BlocksList_IsRejected_ByDispatcher()
    {
        var context = new FakeMessageContext();

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.BlocksList, new { }));

        Assert.True(handled);

        ChatMessage? sent = context.SingleSent();
        Assert.NotNull(sent);
        Assert.Equal(MessageTypes.BlocksResult, sent!.Type);

        var result = sent.GetPayload<Contracts.BlocksResult>();
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal("unauthorized", result.ErrorCode);
    }

    /// <summary>In-memory IFriendRepository for routing tests.</summary>
    private sealed class FakeFriendRoutingRepository : IFriendRepository
    {
        public Dictionary<long, FriendRequestSummary> Incoming { get; } = new();

        public Dictionary<long, FriendSummary> Friends { get; } = new();

        public Task<FriendRequestSendStatus> SendRequestAsync(
            long senderId, long receiverId,
            CancellationToken cancellationToken = default)
            => Task.FromResult(FriendRequestSendStatus.Created);

        public Task<IReadOnlyList<FriendRequestSummary>> ListIncomingAsync(
            long receiverId, CancellationToken cancellationToken = default)
        {
            IReadOnlyList<FriendRequestSummary> rows = Incoming.Values.ToList();
            return Task.FromResult(rows);
        }

        public Task<IReadOnlyList<FriendRequestSummary>> ListOutgoingAsync(
            long senderId, CancellationToken cancellationToken = default)
        {
            IReadOnlyList<FriendRequestSummary> rows = Array.Empty<FriendRequestSummary>();
            return Task.FromResult(rows);
        }

        public Task<FriendRequestRespondStatus> AcceptRequestAsync(
            long requestId, long receiverId,
            CancellationToken cancellationToken = default)
            => Task.FromResult(FriendRequestRespondStatus.Success);

        public Task<FriendRequestRespondStatus> RejectRequestAsync(
            long requestId, long receiverId,
            CancellationToken cancellationToken = default)
            => Task.FromResult(FriendRequestRespondStatus.Success);

        public Task<bool> AreFriendsAsync(
            long userId1, long userId2,
            CancellationToken cancellationToken = default)
            => Task.FromResult(false);

        public Task<IReadOnlyList<FriendSummary>> ListFriendsAsync(
            long userId,
            CancellationToken cancellationToken = default)
        {
            IReadOnlyList<FriendSummary> rows = Friends.Values.ToList();
            return Task.FromResult(rows);
        }

        public Task<bool> RemoveFriendAsync(
            long userId, long friendId,
            CancellationToken cancellationToken = default)
            => Task.FromResult(true);

        public Task<BlockUserStatus> BlockUserAsync(
            long blockerId, long blockedId,
            CancellationToken cancellationToken = default)
            => Task.FromResult(BlockUserStatus.Created);

        public Task<UnblockUserStatus> UnblockUserAsync(
            long blockerId, long blockedId,
            CancellationToken cancellationToken = default)
            => Task.FromResult(UnblockUserStatus.Success);

        public Task<IReadOnlyList<BlockedUserSummary>> ListBlockedUsersAsync(
            long blockerId,
            CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<BlockedUserSummary>>([]);

        public Task<bool> IsBlockedAsync(
            long blockerId, long blockedId,
            CancellationToken cancellationToken = default)
            => Task.FromResult(false);
    }

    /// <summary>In-memory IAccountRepository for routing tests.</summary>
    private sealed class FakeRoutingAccountRepository : IAccountRepository
    {
        public Dictionary<string, AccountRecord> Accounts { get; } =
            new(StringComparer.OrdinalIgnoreCase);

        public Task<bool> RegisterAsync(
            string username, string password, PasswordHasher hasher,
            CancellationToken cancellationToken = default)
            => Task.FromResult(true);

        public Task<AccountRecord?> FindByUsernameAsync(
            string username, CancellationToken cancellationToken = default)
            => Task.FromResult(Accounts.TryGetValue(username, out var a) ? a : null);
    }
}
