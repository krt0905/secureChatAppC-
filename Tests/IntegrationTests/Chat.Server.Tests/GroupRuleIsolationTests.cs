using System.Text.Json;
using Chat.Protocol;
using Chat.Server;
using Chat.Server.Core;
using Chat.Server.Core.Auth;
using Chat.Server.Core.Friends;
using Chat.Server.Core.Profiles;
using Chat.Server.Handlers;
using Chat.Server.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Chat.Server.Tests;

// ---------------------------------------------------------------------------
// Round 3 — GROUP rule correction: targeted tests G01–G14.
//
// Two layers:
// 1. GroupRuleHandlerTests — pure in-memory handler tests (no TCP, no DB)
//    proving that GROUP usability NEVER depends on member count (G01–G04)
//    and that live pushes route by message type + conversation id (G08–G10,
//    G13).
// 2. GroupRuleIsolationIntegrationTests — real PostgreSQL tests proving
//    PRIVATE/GROUP message isolation (G06/G07 + cross-type send rejection),
//    history preservation after removal (G05), attachment scope (G11),
//    per-conversation unread counts (G12) and the rejoin history boundary
//    (G14). Skipped when CHATAPP_TEST_DB is not set.
//
// NO minimum-member constraint is asserted anywhere: a group with one,
// two or three ACTIVE members is equally usable, and reducing membership
// never disables the group.
// ---------------------------------------------------------------------------

public class GroupRuleHandlerTests : IDisposable
{
    private readonly ServiceProvider _provider;
    private readonly FakeGroupMessagingGroupRepository _groups = new();
    private readonly FakeMessageRepository _messages = new();
    private readonly FakeGroupMessagingAccountRepository _accounts = new();
    private readonly GroupRuleConversationFake _conversations = new();
    private readonly GroupRuleFriendFake _friends = new();
    private readonly SessionManager _sessions = new();

    public GroupRuleHandlerTests()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IGroupRepository>(_groups);
        services.AddSingleton<IConversationRepository>(_conversations);
        services.AddSingleton<IMessageRepository>(_messages);
        services.AddSingleton<IAccountRepository>(_accounts);
        services.AddSingleton<IFriendRepository>(_friends);
        // Username privacy (P0): the send handlers resolve the
        // sender's display name for push events.
        services.AddSingleton<IUserProfileRepository>(
            new FakeUserProfileRepository());
        services.AddSingleton(_sessions);
        services.AddSingleton<IGroupDeliveryCoordinator, GroupDeliveryCoordinator>();
        services.AddSingleton<GroupSendMessageHandler>();
        services.AddSingleton<PrivateMessageHandler>();
        // Mirror ServerServiceConfig: the dispatcher resolves
        // IEnumerable<IMessageHandler>, so each handler must also be
        // registered under the interface.
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<GroupSendMessageHandler>());
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<PrivateMessageHandler>());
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

    private static Contracts.GroupSendResult? ReadGroupSendResult(
        FakeMessageContext context)
    {
        ChatMessage? sent = context.Sent.Count > 0 ? context.Sent[0] : null;

        if (sent is null || sent.Type != MessageTypes.GroupsSendResult)
            return null;

        return sent.GetPayload<Contracts.GroupSendResult>();
    }

    private static Contracts.PrivateSendResult? ReadPrivateSendResult(
        FakeMessageContext context)
    {
        ChatMessage? sent = context.Sent.Count > 0 ? context.Sent[0] : null;

        if (sent is null || sent.Type != MessageTypes.PrivateResult)
            return null;

        return sent.GetPayload<Contracts.PrivateSendResult>();
    }

    private void SeedSender(string username = "alice", long id = 1)
    {
        _accounts.Accounts[username] = new AccountRecord(
            id, username, username.ToUpperInvariant(), [], [], 600_000);
        _groups.UsernameById[id] = username;
    }

    private static void SeedGroup(
        FakeGroupMessagingGroupRepository groups,
        long conversationId,
        string name,
        params string[] memberUsernames)
    {
        groups.Groups[conversationId] =
            new CreatedGroup(conversationId, name, 1, DateTimeOffset.UtcNow);
        groups.ActiveMembers[conversationId] = memberUsernames.ToList();
    }

    private static FakeChatSession AddSession(
        SessionManager sessions, string username)
    {
        var session = new FakeChatSession($"s-{username}");
        session.TrySetAuthenticated(username);
        sessions.TryAdd(session, username);
        return session;
    }

    // ------------------------------------------------------------------
    // G01–G04: GROUP usability never depends on member count
    // ------------------------------------------------------------------

    [Fact]
    public async Task G01_CreatorOnlyGroup_RemainsUsable()
    {
        // A group with exactly ONE active member (the creator) is a
        // valid, usable GROUP — no minimum-member constraint exists.
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");
        SeedSender();
        SeedGroup(_groups, 300, "Nhóm một người", "alice");

        _messages.SavedGroupResult = new GroupSendAuthorization(
            GroupSendAuthorizationStatus.Saved,
            new SavedPrivateMessage(
                900, 300, 1, "solo", DateTimeOffset.UtcNow, WasDuplicate: false));

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsSend,
                new Contracts.GroupSendRequest(300, Guid.NewGuid(), "solo")));

        Assert.True(handled);

        var ack = ReadGroupSendResult(context);
        Assert.NotNull(ack);
        Assert.True(ack!.Success);
        Assert.Equal(Contracts.GroupMessageStatus.Ok, ack.ErrorCode);
        Assert.Equal(300, ack.ConversationId);
        Assert.Equal(900, ack.MessageId);

        // The send reached the authorized S4 persist path for the
        // creator-only group.
        var (convId, senderId, _, text) = Assert.Single(_messages.SavedGroupCalls);
        Assert.Equal(300, convId);
        Assert.Equal(1, senderId);
        Assert.Equal("solo", text);
    }

    [Fact]
    public async Task G02_TwoMemberGroup_CanSend()
    {
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");
        SeedSender();
        SeedGroup(_groups, 301, "Nhóm hai người", "alice", "bob");

        var bobSession = AddSession(_sessions, "bob");

        _messages.SavedGroupResult = new GroupSendAuthorization(
            GroupSendAuthorizationStatus.Saved,
            new SavedPrivateMessage(
                901, 301, 1, "pair", DateTimeOffset.UtcNow, WasDuplicate: false));

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsSend,
                new Contracts.GroupSendRequest(301, Guid.NewGuid(), "pair")));

        Assert.True(handled);

        var ack = ReadGroupSendResult(context);
        Assert.NotNull(ack);
        Assert.True(ack!.Success);

        // The other active member received the push.
        ChatMessage push = Assert.Single(bobSession.Sent);
        Assert.Equal(MessageTypes.GroupsReceived, push.Type);
        var evt = push.GetPayload<Contracts.GroupReceivedEvent>();
        Assert.NotNull(evt);
        Assert.Equal(301, evt!.ConversationId);
    }

    [Fact]
    public async Task G03_ThreeMemberGroup_CanSend()
    {
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");
        SeedSender();
        SeedGroup(_groups, 302, "Nhóm ba người", "alice", "bob", "carol");

        var bobSession = AddSession(_sessions, "bob");
        var carolSession = AddSession(_sessions, "carol");

        _messages.SavedGroupResult = new GroupSendAuthorization(
            GroupSendAuthorizationStatus.Saved,
            new SavedPrivateMessage(
                902, 302, 1, "trio", DateTimeOffset.UtcNow, WasDuplicate: false));

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsSend,
                new Contracts.GroupSendRequest(302, Guid.NewGuid(), "trio")));

        Assert.True(handled);

        var ack = ReadGroupSendResult(context);
        Assert.NotNull(ack);
        Assert.True(ack!.Success);

        // Both other active members received exactly one push each.
        Assert.Single(bobSession.Sent);
        Assert.Single(carolSession.Sent);
    }

    [Fact]
    public async Task G04_GroupReducedFromThreeToTwo_RemainsUsable()
    {
        // Membership drops from 3 to 2 — the group is NOT disabled,
        // NOT converted, and messaging keeps working for the remaining
        // ACTIVE members.
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");
        SeedSender();
        SeedGroup(_groups, 303, "Nhóm giảm", "alice", "bob", "carol");

        // carol leaves / is removed: no longer an ACTIVE member.
        _groups.ActiveMembers[303].Remove("carol");
        var carolSession = AddSession(_sessions, "carol");

        var bobSession = AddSession(_sessions, "bob");

        _messages.SavedGroupResult = new GroupSendAuthorization(
            GroupSendAuthorizationStatus.Saved,
            new SavedPrivateMessage(
                903, 303, 1, "still works", DateTimeOffset.UtcNow, WasDuplicate: false));

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsSend,
                new Contracts.GroupSendRequest(303, Guid.NewGuid(), "still works")));

        Assert.True(handled);

        // The two-member group still accepts messages.
        var ack = ReadGroupSendResult(context);
        Assert.NotNull(ack);
        Assert.True(ack!.Success);
        Assert.Equal(Contracts.GroupMessageStatus.Ok, ack.ErrorCode);
        Assert.Equal(303, ack.ConversationId);

        // The remaining member got the push; the former member did not.
        Assert.Single(bobSession.Sent);
        Assert.Empty(carolSession.Sent);
    }

    // ------------------------------------------------------------------
    // G08/G09: live push routing
    // ------------------------------------------------------------------

    [Fact]
    public async Task G08_LivePrivatePush_RoutesToRecipientOnly()
    {
        SeedSender();
        _accounts.Accounts["bob"] = new AccountRecord(
            2, "bob", "BOB", [], [], 600_000);
        _accounts.Accounts["carol"] = new AccountRecord(
            3, "carol", "CAROL", [], [], 600_000);

        // PRIVATE conversation P=200 between alice(1) and bob(2).
        _conversations.FindOrCreateResult = (
            PrivateConversationStatus.Found, new PrivateConversation(200, 1, 2));
        _messages.SavedPrivateTextResult = new PrivateSendAuthorization(
            PrivateSendAuthorizationStatus.Saved,
            new SavedPrivateMessage(
                500, 200, 1, "hello private", DateTimeOffset.UtcNow,
                WasDuplicate: false));

        var bobSession = AddSession(_sessions, "bob");
        var carolSession = AddSession(_sessions, "carol");

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.PrivateSend,
                new Contracts.PrivateSendRequest(null, "bob", Guid.NewGuid(), "hello private")));

        Assert.True(handled);

        // ACK to the sender...
        var ack = ReadPrivateSendResult(context);
        Assert.NotNull(ack);
        Assert.True(ack!.Success);
        Assert.Equal(200, ack.ConversationId);

        // ...and exactly ONE private.received push to the recipient's
        // session carrying the PRIVATE conversation id.
        ChatMessage push = Assert.Single(bobSession.Sent);
        Assert.Equal(MessageTypes.PrivateReceived, push.Type);

        var evt = push.GetPayload<Contracts.PrivateReceivedEvent>();
        Assert.NotNull(evt);
        Assert.Equal(500, evt!.MessageId);
        Assert.Equal(200, evt.ConversationId);
        Assert.Equal("hello private", evt.Text);

        // Unrelated online users receive nothing.
        Assert.Empty(carolSession.Sent);
    }

    [Fact]
    public async Task G09_LiveGroupPush_RoutesToActiveMembersOnly()
    {
        SeedSender();
        _accounts.Accounts["bob"] = new AccountRecord(
            2, "bob", "BOB", [], [], 600_000);
        _accounts.Accounts["eve"] = new AccountRecord(
            4, "eve", "EVE", [], [], 600_000);

        // GROUP conversation G=300 with alice + bob ACTIVE.
        SeedGroup(_groups, 300, "Nhóm định tuyến", "alice", "bob");

        var bobSession = AddSession(_sessions, "bob");
        var eveSession = AddSession(_sessions, "eve");

        _messages.SavedGroupResult = new GroupSendAuthorization(
            GroupSendAuthorizationStatus.Saved,
            new SavedPrivateMessage(
                600, 300, 1, "hello group", DateTimeOffset.UtcNow,
                WasDuplicate: false));

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsSend,
                new Contracts.GroupSendRequest(300, Guid.NewGuid(), "hello group")));

        Assert.True(handled);

        ChatMessage push = Assert.Single(bobSession.Sent);
        Assert.Equal(MessageTypes.GroupsReceived, push.Type);

        var evt = push.GetPayload<Contracts.GroupReceivedEvent>();
        Assert.NotNull(evt);
        Assert.Equal(600, evt!.MessageId);
        Assert.Equal(300, evt.ConversationId);
        Assert.Equal("Nhóm định tuyến", evt.GroupName);
        Assert.Equal("hello group", evt.Text);

        // A non-member online user never receives the group push.
        Assert.Empty(eveSession.Sent);
    }

    // ------------------------------------------------------------------
    // G10: PRIVATE and GROUP pushes never mix
    // ------------------------------------------------------------------

    [Fact]
    public async Task G10_PrivateAndGroupPushes_StaySeparatedByTypeAndConversationId()
    {
        // The same pair (alice, bob) shares a PRIVATE conversation
        // P=200 AND a GROUP conversation G=300. Both pushes reach
        // bob, but each carries its own message type and its own
        // conversation id — a view that filters by (type,
        // conversationId) can never mix them.
        SeedSender();
        _accounts.Accounts["bob"] = new AccountRecord(
            2, "bob", "BOB", [], [], 600_000);

        _conversations.FindOrCreateResult = (
            PrivateConversationStatus.Found, new PrivateConversation(200, 1, 2));
        _messages.SavedPrivateTextResult = new PrivateSendAuthorization(
            PrivateSendAuthorizationStatus.Saved,
            new SavedPrivateMessage(
                500, 200, 1, "private line", DateTimeOffset.UtcNow,
                WasDuplicate: false));

        SeedGroup(_groups, 300, "Nhóm chung", "alice", "bob");
        _messages.SavedGroupResult = new GroupSendAuthorization(
            GroupSendAuthorizationStatus.Saved,
            new SavedPrivateMessage(
                600, 300, 1, "group line", DateTimeOffset.UtcNow,
                WasDuplicate: false));

        var bobSession = AddSession(_sessions, "bob");

        var privateContext = new FakeMessageContext();
        privateContext.TrySetAuthenticated("alice");

        await Dispatcher.DispatchAsync(
            privateContext,
            CreateEnvelope(MessageTypes.PrivateSend,
                new Contracts.PrivateSendRequest(null, "bob", Guid.NewGuid(), "private line")));

        var groupContext = new FakeMessageContext();
        groupContext.TrySetAuthenticated("alice");

        await Dispatcher.DispatchAsync(
            groupContext,
            CreateEnvelope(MessageTypes.GroupsSend,
                new Contracts.GroupSendRequest(300, Guid.NewGuid(), "group line")));

        // Exactly two pushes reached bob: one per conversation, each
        // with its own type and conversation id.
        Assert.Equal(2, bobSession.Sent.Count);

        var privatePush = bobSession.Sent[0];
        var groupPush = bobSession.Sent[1];

        Assert.Equal(MessageTypes.PrivateReceived, privatePush.Type);
        Assert.Equal(MessageTypes.GroupsReceived, groupPush.Type);

        var privateEvt = privatePush.GetPayload<Contracts.PrivateReceivedEvent>();
        var groupEvt = groupPush.GetPayload<Contracts.GroupReceivedEvent>();

        Assert.NotNull(privateEvt);
        Assert.NotNull(groupEvt);

        // The PRIVATE push carries ONLY the PRIVATE conversation id...
        Assert.Equal(200, privateEvt!.ConversationId);
        // ...and the GROUP push carries ONLY the GROUP conversation id.
        Assert.Equal(300, groupEvt!.ConversationId);

        // Neither push can be mistaken for the other conversation.
        Assert.NotEqual(privateEvt.ConversationId, groupEvt.ConversationId);
        Assert.NotEqual(privatePush.Type, groupPush.Type);
    }

    // ------------------------------------------------------------------
    // G13: former members never receive GROUP pushes
    // ------------------------------------------------------------------

    [Fact]
    public async Task G13_FormerMember_DoesNotReceiveGroupPush()
    {
        SeedSender();
        _accounts.Accounts["bob"] = new AccountRecord(
            2, "bob", "BOB", [], [], 600_000);

        // "former" was removed: NOT in the ACTIVE member list, but
        // still online with a live session.
        SeedGroup(_groups, 304, "Nhóm loại bỏ", "alice", "bob");

        var formerSession = AddSession(_sessions, "former");
        var bobSession = AddSession(_sessions, "bob");

        _messages.SavedGroupResult = new GroupSendAuthorization(
            GroupSendAuthorizationStatus.Saved,
            new SavedPrivateMessage(
                700, 304, 1, "after removal", DateTimeOffset.UtcNow,
                WasDuplicate: false));

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsSend,
                new Contracts.GroupSendRequest(304, Guid.NewGuid(), "after removal")));

        Assert.True(handled);

        // Active member got the push; the former member got nothing.
        Assert.Single(bobSession.Sent);
        Assert.Empty(formerSession.Sent);
    }
}

/// <summary>IConversationRepository fake for the Round 3 handler
/// tests (private-send path only).</summary>
internal sealed class GroupRuleConversationFake : IConversationRepository
{
    public (PrivateConversationStatus, PrivateConversation?)? FindOrCreateResult { get; set; }

    public bool ParticipantResult { get; set; }

    public string? OtherMemberUsername { get; set; }

    public Task<(PrivateConversationStatus, PrivateConversation?)> FindOrCreatePrivateAsync(
        long userA, long userB, CancellationToken cancellationToken = default)
        => Task.FromResult(
            FindOrCreateResult ??
            (PrivateConversationStatus.Created,
                new PrivateConversation(1, Math.Min(userA, userB), Math.Max(userA, userB))));

    public Task<PrivateConversation?> FindPrivateAsync(
        long userA, long userB, CancellationToken cancellationToken = default)
        => Task.FromResult<PrivateConversation?>(null);

    public Task<PrivateConversation?> FindPrivateByIdAsync(
        long conversationId, CancellationToken cancellationToken = default)
        => Task.FromResult<PrivateConversation?>(null);

    public Task<bool> IsParticipantAsync(
        long conversationId, long accountId, CancellationToken cancellationToken = default)
        => Task.FromResult(ParticipantResult);

    public Task<string?> GetOtherMemberUsernameAsync(
        long conversationId, long accountId, CancellationToken cancellationToken = default)
        => Task.FromResult(OtherMemberUsername);

    public Task<IReadOnlyList<ConversationSummary>> ListPrivateConversationsAsync(
        long accountId, CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<ConversationSummary>>([]);

    public Task<AttachmentMessageScope?> FindAttachmentMessageScopeAsync(
        long messageId, CancellationToken cancellationToken = default)
        => Task.FromResult<AttachmentMessageScope?>(null);

    public Task<bool> HideConversationAsync(
        long conversationId, long accountId, CancellationToken cancellationToken = default)
        => Task.FromResult(true);

    public Task<long?> GetHideBoundaryAsync(
        long conversationId, long accountId, CancellationToken cancellationToken = default)
        => Task.FromResult<long?>(null);

    public Task<bool> IsMessageHiddenForUserAsync(
        long messageId, long accountId, CancellationToken cancellationToken = default)
        => Task.FromResult(false);
}

/// <summary>IFriendRepository fake with no blocks — the private-send
/// path's bidirectional block check always passes.</summary>
internal sealed class GroupRuleFriendFake : IFriendRepository
{
    public Task<bool> IsBlockedAsync(
        long blockerId, long blockedId, CancellationToken cancellationToken = default)
        => Task.FromResult(false);

    public Task<FriendRequestSendStatus> SendRequestAsync(
        long senderId, long receiverId, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<IReadOnlyList<FriendRequestSummary>> ListIncomingAsync(
        long receiverId, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<IReadOnlyList<FriendRequestSummary>> ListOutgoingAsync(
        long senderId, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<FriendRequestRespondStatus> AcceptRequestAsync(
        long requestId, long receiverId,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<FriendRequestRespondStatus> RejectRequestAsync(
        long requestId, long receiverId, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<bool> AreFriendsAsync(
        long userId1, long userId2, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<IReadOnlyList<FriendSummary>> ListFriendsAsync(
        long userId, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<bool> RemoveFriendAsync(
        long userId, long friendId, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<BlockUserStatus> BlockUserAsync(
        long blockerId, long blockedId, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<UnblockUserStatus> UnblockUserAsync(
        long blockerId, long blockedId, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<IReadOnlyList<BlockedUserSummary>> ListBlockedUsersAsync(
        long blockerId, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();
}

// ---------------------------------------------------------------------------
// Integration layer (real PostgreSQL, skipped without CHATAPP_TEST_DB)
// ---------------------------------------------------------------------------

/// <summary>
/// Round 3 integration tests: PRIVATE/GROUP message isolation against
/// a real PostgreSQL database (securechat_test). Synthetic data only;
/// cleans up its own rows (FK-safe order).
/// </summary>
public sealed class GroupRuleIsolationIntegrationTests : IAsyncLifetime
{
    private const string EnvVar = "CHATAPP_TEST_DB";

    private readonly string? _connectionString =
        Environment.GetEnvironmentVariable(EnvVar);

    private GroupRuleDbContextFactoryStub? _factory;
    private EfGroupRepository? _groups;
    private EfMessageRepository? _messages;
    private EfConversationRepository? _conversations;

    // Unique prefix per test-class instance so concurrent xUnit
    // classes sharing the database never collide.
    private readonly string _tag = $"r3g{Guid.NewGuid():N}"[..8];
    private readonly List<long> _accountIds = [];
    private readonly List<long> _conversationIds = [];

    public Task InitializeAsync()
    {
        if (_connectionString is not null)
        {
            _factory = new GroupRuleDbContextFactoryStub(_connectionString);
            _groups = new EfGroupRepository(_factory, new GroupDeliveryCoordinator());
            _messages = new EfMessageRepository(_factory);
            _conversations = new EfConversationRepository(_factory);
        }
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        if (_factory is null) return;

        // FK-safe cleanup: join requests first, then messages,
        // then memberships, then conversations, then accounts.
        await using var context = await _factory.CreateDbContextAsync();
        var accountIds = _accountIds.ToList();
        var conversationIds = _conversationIds.ToList();

        await context.GroupJoinRequests
            .Where(g => conversationIds.Contains(g.ConversationId) ||
                        accountIds.Contains(g.TargetUserId))
            .ExecuteDeleteAsync();
        await context.Messages
            .Where(m => accountIds.Contains(m.SenderAccountId) ||
                        (m.ConversationId != null &&
                         conversationIds.Contains(m.ConversationId.Value)))
            .ExecuteDeleteAsync();
        await context.ConversationMembers
            .Where(cm => accountIds.Contains(cm.AccountId) ||
                         conversationIds.Contains(cm.ConversationId))
            .ExecuteDeleteAsync();
        await context.Conversations
            .Where(c => conversationIds.Contains(c.Id))
            .ExecuteDeleteAsync();
        await context.UserProfiles
            .Where(p => accountIds.Contains(p.UserId))
            .ExecuteDeleteAsync();
        await context.Accounts
            .Where(a => accountIds.Contains(a.Id))
            .ExecuteDeleteAsync();
    }

    private void SkipIfNoDatabase()
    {
        if (_connectionString is null)
            throw new GroupRuleSkipException(
                $"{EnvVar} not set; PostgreSQL integration tests skipped.");
    }

    private async Task<long> CreateAccountAsync(string suffix)
    {
        await using var context = await _factory!.CreateDbContextAsync();
        var account = new AccountEntity
        {
            Username = $"{_tag}_{suffix}",
            NormalizedUsername = $"{_tag}_{suffix}".ToUpperInvariant(),
            PasswordHash = [1, 2, 3],
            PasswordSalt = [4, 5, 6],
            PasswordIterations = 600_000,
            CreatedAt = DateTimeOffset.UtcNow
        };
        context.Accounts.Add(account);
        await context.SaveChangesAsync();
        _accountIds.Add(account.Id);
        return account.Id;
    }

    private async Task<long> CreateGroupAsync(long creatorId, string name)
    {
        var (status, group) = await _groups!.CreateGroupAsync(creatorId, name);
        Assert.Equal(GroupCreationStatus.Created, status);
        _conversationIds.Add(group!.ConversationId);
        return group.ConversationId;
    }

    private async Task AddMemberAsync(
        long conversationId,
        long accountId,
        string role,
        DateTimeOffset? joinedAt = null,
        DateTimeOffset? historyAccessFrom = null)
    {
        await using var context = await _factory!.CreateDbContextAsync();
        context.ConversationMembers.Add(new ConversationMemberEntity
        {
            ConversationId = conversationId,
            AccountId = accountId,
            Role = role,
            JoinedAt = joinedAt ?? DateTimeOffset.UtcNow,
            HistoryAccessFrom = historyAccessFrom
        });
        await context.SaveChangesAsync();
    }

    private async Task EndMembershipAsync(long conversationId, long accountId)
    {
        await using var context = await _factory!.CreateDbContextAsync();
        await context.ConversationMembers
            .Where(cm => cm.ConversationId == conversationId &&
                         cm.AccountId == accountId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(cm => cm.LeftAt, DateTimeOffset.UtcNow));
    }

    /// <summary>Authorized GROUP send (S4 path). Returns the saved
    /// message id.</summary>
    private async Task<long> SendGroupMessageAsync(
        long conversationId, long senderId, string text)
    {
        var authorization = await _messages!.SaveGroupMessageAsync(
            conversationId, senderId, Guid.NewGuid(), text);

        Assert.Equal(GroupSendAuthorizationStatus.Saved, authorization.Status);
        Assert.NotNull(authorization.Message);
        return authorization.Message!.Id;
    }

    /// <summary>Authorized PRIVATE send (S4 path). Returns the saved
    /// message id.</summary>
    private async Task<long> SendPrivateMessageAsync(
        long conversationId, long senderId, string text)
    {
        var authorization = await _messages!.SavePrivateTextAsync(
            conversationId, senderId, Guid.NewGuid(), text);

        Assert.Equal(PrivateSendAuthorizationStatus.Saved, authorization.Status);
        Assert.NotNull(authorization.Message);
        return authorization.Message!.Id;
    }

    /// <summary>Creates the canonical PRIVATE conversation for the
    /// pair and registers it for cleanup.</summary>
    private async Task<long> CreatePrivateConversationAsync(long userA, long userB)
    {
        var (status, conversation) = await _conversations!.FindOrCreatePrivateAsync(
            userA, userB);
        Assert.True(status is PrivateConversationStatus.Created
            or PrivateConversationStatus.Found);
        _conversationIds.Add(conversation!.ConversationId);
        return conversation.ConversationId;
    }

    // ------------------------------------------------------------------
    // G01–G04: GROUP usability at 1, 2, 3 members — and after a drop
    // ------------------------------------------------------------------

    [Fact]
    public async Task G01_CreatorOnlyGroup_RemainsValidAndUsable()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("admin");
        long groupId = await CreateGroupAsync(admin, $"{_tag} solo");

        // The group exists as a live GROUP conversation with exactly
        // one ACTIVE member: the creator, in the ADMIN role.
        var group = await _groups!.FindGroupByIdAsync(groupId);
        Assert.NotNull(group);

        Assert.Equal(1, await _groups.CountActiveMembersAsync(groupId));
        Assert.Equal("ADMIN", await _groups.GetActiveMemberRoleAsync(groupId, admin));

        // Messaging works with a single ACTIVE member.
        long messageId = await SendGroupMessageAsync(groupId, admin, "creator only");

        Assert.True(messageId > 0);
    }

    [Fact]
    public async Task G02_TwoMemberGroup_CanSend()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("admin");
        long member = await CreateAccountAsync("member");
        long groupId = await CreateGroupAsync(admin, $"{_tag} pair");
        await AddMemberAsync(groupId, member, "MEMBER");

        Assert.Equal(2, await _groups!.CountActiveMembersAsync(groupId));

        // Both the ADMIN and the MEMBER can send.
        await SendGroupMessageAsync(groupId, admin, "from admin");
        await SendGroupMessageAsync(groupId, member, "from member");
    }

    [Fact]
    public async Task G03_ThreeMemberGroup_CanSend()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("admin");
        long member1 = await CreateAccountAsync("member1");
        long member2 = await CreateAccountAsync("member2");
        long groupId = await CreateGroupAsync(admin, $"{_tag} trio");
        await AddMemberAsync(groupId, member1, "MEMBER");
        await AddMemberAsync(groupId, member2, "MEMBER");

        Assert.Equal(3, await _groups!.CountActiveMembersAsync(groupId));

        await SendGroupMessageAsync(groupId, admin, "from admin");
        await SendGroupMessageAsync(groupId, member1, "from m1");
        await SendGroupMessageAsync(groupId, member2, "from m2");
    }

    [Fact]
    public async Task G04_GroupReducedFromThreeToTwo_RemainsUsable()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("admin");
        long member1 = await CreateAccountAsync("member1");
        long member2 = await CreateAccountAsync("member2");
        long groupId = await CreateGroupAsync(admin, $"{_tag} shrink");
        await AddMemberAsync(groupId, member1, "MEMBER");
        await AddMemberAsync(groupId, member2, "MEMBER");

        // Membership drops from 3 to 2.
        await EndMembershipAsync(groupId, member2);

        Assert.Equal(2, await _groups!.CountActiveMembersAsync(groupId));

        // The group is still a live GROUP and still usable — no
        // conversion, no disabling, no PENDING state.
        Assert.NotNull(await _groups.FindGroupByIdAsync(groupId));
        await SendGroupMessageAsync(groupId, admin, "still usable");
        await SendGroupMessageAsync(groupId, member1, "member too");
    }

    // ------------------------------------------------------------------
    // G05: history preserved after removal
    // ------------------------------------------------------------------

    [Fact]
    public async Task G05_GroupHistoryPreserved_AfterMemberRemoval()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("admin");
        long member1 = await CreateAccountAsync("member1");
        long member2 = await CreateAccountAsync("member2");
        long groupId = await CreateGroupAsync(admin, $"{_tag} history");
        await AddMemberAsync(groupId, member1, "MEMBER");
        await AddMemberAsync(groupId, member2, "MEMBER");

        long msgAdmin = await SendGroupMessageAsync(groupId, admin, "from admin");
        long msgM1 = await SendGroupMessageAsync(groupId, member1, "from m1");
        long msgM2 = await SendGroupMessageAsync(groupId, member2, "from m2");

        // member2 is removed.
        await EndMembershipAsync(groupId, member2);

        // The group and ALL of its history remain — including the
        // removed member's messages.
        var page = await _messages!.GetGroupHistoryAsync(groupId, null, 50, null);

        Assert.Equal(3, page.Page.Count);
        Assert.Contains(page.Page, m => m.Id == msgAdmin);
        Assert.Contains(page.Page, m => m.Id == msgM1);
        Assert.Contains(page.Page, m => m.Id == msgM2);

        // Message IDs and ordering are preserved (oldest → newest).
        Assert.True(page.Page[0].Id < page.Page[1].Id);
        Assert.True(page.Page[1].Id < page.Page[2].Id);

        // The former member has no ACTIVE membership anymore.
        Assert.Null(await _groups!.GetActiveMemberRoleAsync(groupId, member2));
    }

    // ------------------------------------------------------------------
    // G06/G07: PRIVATE/GROUP isolation for the SAME user pair
    // ------------------------------------------------------------------

    [Fact]
    public async Task G06_PrivateMessages_NeverAppearInGroupHistory()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("alice");
        long bob = await CreateAccountAsync("bob");

        // PRIVATE A<->B (P) and GROUP A,B (G) exist side by side.
        long privateId = await CreatePrivateConversationAsync(alice, bob);
        long groupId = await CreateGroupAsync(alice, $"{_tag} group");
        await AddMemberAsync(groupId, bob, "MEMBER");

        long privateMsg = await SendPrivateMessageAsync(
            privateId, alice, "private only");
        long groupMsg = await SendGroupMessageAsync(groupId, alice, "group only");

        // The GROUP history contains ONLY the group message.
        var groupPage = await _messages!.GetGroupHistoryAsync(
            groupId, null, 50, null);

        Assert.Single(groupPage.Page);
        Assert.Equal(groupMsg, groupPage.Page[0].Id);
        Assert.Equal("group only", groupPage.Page[0].Text);
        Assert.DoesNotContain(groupPage.Page, m => m.Id == privateMsg);

        // The PRIVATE history contains ONLY the private message.
        var privatePage = await _messages.GetPrivateHistoryAsync(
            privateId, null, 50);

        Assert.Single(privatePage.Page);
        Assert.Equal(privateMsg, privatePage.Page[0].Id);
        Assert.Equal("private only", privatePage.Page[0].Text);
        Assert.DoesNotContain(privatePage.Page, m => m.Id == groupMsg);
    }

    [Fact]
    public async Task G07_GroupMessages_NeverAppearInPrivateHistory()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("alice");
        long bob = await CreateAccountAsync("bob");

        long privateId = await CreatePrivateConversationAsync(alice, bob);
        long groupId = await CreateGroupAsync(alice, $"{_tag} group2");
        await AddMemberAsync(groupId, bob, "MEMBER");

        // Several group messages, then a private message.
        await SendGroupMessageAsync(groupId, alice, "g1");
        await SendGroupMessageAsync(groupId, bob, "g2");
        long privateMsg = await SendPrivateMessageAsync(
            privateId, bob, "p1");

        var privatePage = await _messages!.GetPrivateHistoryAsync(
            privateId, null, 50);

        // Exactly one row — the private one. No group leakage.
        Assert.Single(privatePage.Page);
        Assert.Equal(privateMsg, privatePage.Page[0].Id);
        Assert.Equal("p1", privatePage.Page[0].Text);

        var groupPage = await _messages.GetGroupHistoryAsync(
            groupId, null, 50, null);

        Assert.Equal(2, groupPage.Page.Count);
        Assert.DoesNotContain(groupPage.Page, m => m.Id == privateMsg);
    }

    [Fact]
    public async Task G06b_GroupSend_ToPrivateConversationId_Rejected()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("alice");
        long bob = await CreateAccountAsync("bob");

        long privateId = await CreatePrivateConversationAsync(alice, bob);

        // The GROUP send path type-checks the conversation row: a
        // PRIVATE id is GroupNotFound — histories can never be
        // written across types.
        var authorization = await _messages!.SaveGroupMessageAsync(
            privateId, alice, Guid.NewGuid(), "wrong type");

        Assert.Equal(GroupSendAuthorizationStatus.GroupNotFound, authorization.Status);
        Assert.Null(authorization.Message);
    }

    [Fact]
    public async Task G07b_PrivateSend_ToGroupConversationId_Rejected()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("alice");
        long groupId = await CreateGroupAsync(alice, $"{_tag} group3");

        // The PRIVATE send path type-checks the conversation row: a
        // GROUP id is ConversationNotFound.
        var authorization = await _messages!.SavePrivateTextAsync(
            groupId, alice, Guid.NewGuid(), "wrong type");

        Assert.Equal(
            PrivateSendAuthorizationStatus.ConversationNotFound,
            authorization.Status);
        Assert.Null(authorization.Message);
    }

    // ------------------------------------------------------------------
    // G11: attachment messages stay scoped to their conversation
    // ------------------------------------------------------------------

    [Fact]
    public async Task G11_AttachmentMessages_RemainScopedToTheirConversation()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("alice");
        long bob = await CreateAccountAsync("bob");

        long privateId = await CreatePrivateConversationAsync(alice, bob);
        long groupId = await CreateGroupAsync(alice, $"{_tag} attach");
        await AddMemberAsync(groupId, bob, "MEMBER");

        // One attachment message per conversation type.
        var privateAttachment = await _messages!.SaveAttachmentMessageAsync(
            privateId, alice, Guid.NewGuid(), isGroupConversation: false,
            "private.txt", $"stor-{_tag}-p", "text/plain", 10, null);
        var groupAttachment = await _messages.SaveAttachmentMessageAsync(
            groupId, alice, Guid.NewGuid(), isGroupConversation: true,
            "group.txt", $"stor-{_tag}-g", "text/plain", 20, null);

        Assert.Equal(AttachmentSendAuthorizationStatus.Saved, privateAttachment.Status);
        Assert.Equal(AttachmentSendAuthorizationStatus.Saved, groupAttachment.Status);

        // The server-resolved scope of each attachment points at its
        // OWN conversation with the correct ConversationType.
        var privateScope = await _conversations!.FindAttachmentMessageScopeAsync(
            privateAttachment.Message!.Id);
        var groupScope = await _conversations.FindAttachmentMessageScopeAsync(
            groupAttachment.Message!.Id);

        Assert.NotNull(privateScope);
        Assert.NotNull(groupScope);

        Assert.Equal(privateId, privateScope!.ConversationId);
        Assert.Equal(ConversationTypes.Private, privateScope.ConversationType);

        Assert.Equal(groupId, groupScope!.ConversationId);
        Assert.Equal(ConversationTypes.Group, groupScope.ConversationType);

        // And neither conversation's history contains the other's
        // attachment message.
        var privatePage = await _messages.GetPrivateHistoryAsync(privateId, null, 50);
        var groupPage = await _messages.GetGroupHistoryAsync(groupId, null, 50, null);

        Assert.Single(privatePage.Page);
        Assert.Equal(privateAttachment.Message.Id, privatePage.Page[0].Id);
        Assert.Equal("ATTACHMENT", privatePage.Page[0].MessageType);

        Assert.Single(groupPage.Page);
        Assert.Equal(groupAttachment.Message.Id, groupPage.Page[0].Id);
        Assert.Equal("ATTACHMENT", groupPage.Page[0].MessageType);
    }

    // ------------------------------------------------------------------
    // G12: unread counts are per conversation
    // ------------------------------------------------------------------

    [Fact]
    public async Task G12_UnreadCounts_RemainConversationSpecific()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("alice");
        long bob = await CreateAccountAsync("bob");

        long privateId = await CreatePrivateConversationAsync(alice, bob);
        long groupId = await CreateGroupAsync(alice, $"{_tag} unread");
        await AddMemberAsync(groupId, bob, "MEMBER");

        long privateMsg = await SendPrivateMessageAsync(privateId, alice, "p");
        long groupMsg = await SendGroupMessageAsync(groupId, alice, "g");

        // bob has exactly one unread message in EACH conversation —
        // never a merged count.
        Assert.Equal(1, await _messages!.GetUnreadCountAsync(privateId, bob));
        Assert.Equal(1, await _messages.GetUnreadCountAsync(groupId, bob));

        // Marking the PRIVATE conversation read does not touch the
        // GROUP conversation's unread state.
        Assert.Equal(
            MarkReadStatus.Success,
            await _messages.MarkConversationReadAsync(privateId, bob, privateMsg));

        Assert.Equal(0, await _messages.GetUnreadCountAsync(privateId, bob));
        Assert.Equal(1, await _messages.GetUnreadCountAsync(groupId, bob));

        // Marking the GROUP conversation read clears only the group.
        Assert.Equal(
            MarkReadStatus.Success,
            await _messages.MarkConversationReadAsync(groupId, bob, groupMsg));

        Assert.Equal(0, await _messages.GetUnreadCountAsync(groupId, bob));
    }

    // ------------------------------------------------------------------
    // G14: rejoining members follow the history boundary
    // ------------------------------------------------------------------

    [Fact]
    public async Task G14_RejoiningMember_FollowsHistoryBoundary()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("admin");
        long member = await CreateAccountAsync("member");
        long groupId = await CreateGroupAsync(admin, $"{_tag} rejoin");

        // Interval 1: member joins with a join-time boundary.
        DateTimeOffset firstJoin = DateTimeOffset.UtcNow.AddMinutes(-10);
        await AddMemberAsync(groupId, member, "MEMBER", firstJoin, firstJoin);

        long msgInInterval1 = await SendGroupMessageAsync(
            groupId, admin, "interval 1 message");

        // Member leaves — no ACTIVE membership, no history access.
        await EndMembershipAsync(groupId, member);
        Assert.Null(await _groups!.GetActiveMemberRoleAsync(groupId, member));
        Assert.Null(await _groups.GetActiveMemberHistoryAccessFromAsync(groupId, member));

        // Interval 2: rejoin — the boundary is the LATEST joined_at;
        // previous intervals never combine.
        DateTimeOffset rejoinAt = DateTimeOffset.UtcNow;
        await AddMemberAsync(groupId, member, "MEMBER", rejoinAt, rejoinAt);

        long msgInInterval2 = await SendGroupMessageAsync(
            groupId, admin, "interval 2 message");

        var boundary = await _groups.GetActiveMemberHistoryAccessFromAsync(
            groupId, member);
        Assert.NotNull(boundary);

        var page = await _messages!.GetGroupHistoryAsync(
            groupId, null, 50, boundary);

        // The rejoining member sees only messages from the CURRENT
        // interval — the pre-rejoin message stays hidden.
        Assert.Contains(page.Page, m => m.Id == msgInInterval2);
        Assert.DoesNotContain(page.Page, m => m.Id == msgInInterval1);

        // The group's full history is intact for full-boundary
        // members (the creator): nothing was deleted by the
        // leave/rejoin cycle.
        var fullPage = await _messages.GetGroupHistoryAsync(groupId, null, 50, null);
        Assert.Contains(fullPage.Page, m => m.Id == msgInInterval1);
        Assert.Contains(fullPage.Page, m => m.Id == msgInInterval2);
    }

    private sealed class GroupRuleSkipException : Exception
    {
        public GroupRuleSkipException(string reason) : base(reason) { }
    }

    private sealed class GroupRuleDbContextFactoryStub
        : IDbContextFactory<ChatDbContext>
    {
        private readonly string _cs;
        public GroupRuleDbContextFactoryStub(string cs) => _cs = cs;

        public ChatDbContext CreateDbContext()
        {
            var options = new DbContextOptionsBuilder<ChatDbContext>()
                .UseNpgsql(_cs)
                .Options;
            return new ChatDbContext(options);
        }

        public Task<ChatDbContext> CreateDbContextAsync(
            CancellationToken cancellationToken = default)
            => Task.FromResult(CreateDbContext());
    }
}
