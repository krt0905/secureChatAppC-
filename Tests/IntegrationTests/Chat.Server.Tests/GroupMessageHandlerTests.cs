using System.Text.Json;
using Chat.Protocol;
using Chat.Server;
using Chat.Server.Core;
using Chat.Server.Core.Auth;
using Chat.Server.Core.Profiles;
using Chat.Server.Handlers;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Chat.Server.Tests;

/// <summary>
/// M5-T4 handler tests for group messaging (P0 GROUP-02). Pure
/// in-memory — no TCP, no TLS, no PostgreSQL. Covers the P0 business
/// rules: unauthorized, invalid payload/operationId/text, 4000-char
/// boundary, group not found (PRIVATE/soft-deleted/nonexistent share
/// one generic code), not member / former member, save-before-ACK
/// ordering, idempotent retry (no re-forward), operation_conflict,
/// online delivery to each active member except the sender, offline
/// member no push, no global broadcast, RequestId correlation,
/// dispatcher routing and repository failure → unavailable.
/// </summary>
public class GroupMessageHandlerTests : IDisposable
{
    private readonly ServiceProvider _provider;
    private readonly FakeGroupMessagingGroupRepository _groups = new();
    private readonly FakeMessageRepository _messages = new();
    private readonly FakeGroupMessagingAccountRepository _accounts = new();
    private readonly SessionManager _sessions = new();

    public GroupMessageHandlerTests()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IGroupRepository>(_groups);
        services.AddSingleton<IMessageRepository>(_messages);
        services.AddSingleton<IAccountRepository>(_accounts);
        // Username privacy (P0): the send handler resolves the
        // sender's display name for push events.
        services.AddSingleton<IUserProfileRepository>(
            new FakeUserProfileRepository());
        services.AddSingleton(_sessions);
        // M5-T6: the send handler depends on the per-group delivery
        // gate (corrected Approach A); tests use the production
        // coordinator — it is pure in-memory (semaphores only).
        services.AddSingleton<IGroupDeliveryCoordinator, GroupDeliveryCoordinator>();
        services.AddSingleton<GroupSendMessageHandler>();
        // Mirror ServerServiceConfig: the dispatcher resolves
        // IEnumerable<IMessageHandler>, so the handler must also be
        // registered under the interface.
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<GroupSendMessageHandler>());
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

    private static Contracts.GroupSendResult? ReadSendResult(
        FakeMessageContext context)
    {
        ChatMessage? sent = context.Sent.Count > 0 ? context.Sent[0] : null;

        if (sent is null || sent.Type != MessageTypes.GroupsSendResult)
            return null;

        return sent.GetPayload<Contracts.GroupSendResult>();
    }

    private void SeedSender(string username = "alice", long id = 1)
    {
        _accounts.Accounts[username] = new AccountRecord(
            id, username, username.ToUpperInvariant(), [], [], 600_000);
        _groups.UsernameById[id] = username;
    }

    private static void SeedGroup(
        FakeGroupMessagingGroupRepository groups,
        params string[] memberUsernames)
    {
        const long conversationId = 10;
        const string name = "Nhóm test";

        groups.Groups[conversationId] =
            new CreatedGroup(conversationId, name, 1, DateTimeOffset.UtcNow);
        groups.ActiveMembers[conversationId] = memberUsernames.ToList();
    }

    // ------------------------------------------------------------------
    // groups.send — authorization & validation
    // ------------------------------------------------------------------

    [Fact]
    public async Task Send_Unauthenticated_Rejects()
    {
        var context = new FakeMessageContext();

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsSend,
                new Contracts.GroupSendRequest(10, Guid.NewGuid(), "hi")));

        Assert.True(handled);

        var result = ReadSendResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.GroupMessageStatus.Unauthorized, result.ErrorCode);
        Assert.Empty(_messages.SavedPrivateCalls);
    }

    [Fact]
    public async Task Send_MissingPayloadFields_Rejects()
    {
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");
        SeedSender();

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsSend, new { }));

        Assert.True(handled);

        var result = ReadSendResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.GroupMessageStatus.InvalidRequest, result.ErrorCode);
    }

    [Fact]
    public async Task Send_EmptyOperationId_Rejects()
    {
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");
        SeedSender();

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsSend,
                new Contracts.GroupSendRequest(10, Guid.Empty, "hi")));

        Assert.True(handled);

        var result = ReadSendResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.GroupMessageStatus.InvalidRequest, result.ErrorCode);
    }

    [Fact]
    public async Task Send_EmptyText_Rejects()
    {
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");
        SeedSender();

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsSend,
                new Contracts.GroupSendRequest(10, Guid.NewGuid(), "   ")));

        Assert.True(handled);

        var result = ReadSendResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.GroupMessageStatus.InvalidText, result.ErrorCode);
    }

    [Fact]
    public async Task Send_TextOver4000_Rejects()
    {
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");
        SeedSender();

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsSend,
                new Contracts.GroupSendRequest(10, Guid.NewGuid(), new string('a', 4001))));

        Assert.True(handled);

        var result = ReadSendResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.GroupMessageStatus.InvalidText, result.ErrorCode);
    }

    [Fact]
    public async Task Send_TextExactly4000_PassesValidation()
    {
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");
        SeedSender();
        SeedGroup(_groups, "alice", "bob");

        _messages.SavedPrivateResult = new SavedPrivateMessage(
            100, 10, 1, new string('a', 4000), DateTimeOffset.UtcNow,
            WasDuplicate: false);

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsSend,
                new Contracts.GroupSendRequest(10, Guid.NewGuid(), new string('a', 4000))));

        Assert.True(handled);

        var result = ReadSendResult(context);
        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.Equal(Contracts.GroupMessageStatus.Ok, result.ErrorCode);
    }

    // ------------------------------------------------------------------
    // groups.send — group & membership authorization
    // ------------------------------------------------------------------

    [Fact]
    public async Task Send_UnknownConversation_GroupNotFound()
    {
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");
        SeedSender();

        // M5-T6: S4 authorization lives in the repository — the fake
        // returns GroupNotFound for the unknown conversation.
        _messages.SavedGroupResult = new GroupSendAuthorization(
            GroupSendAuthorizationStatus.GroupNotFound, null);

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsSend,
                new Contracts.GroupSendRequest(999, Guid.NewGuid(), "hi")));

        Assert.True(handled);

        var result = ReadSendResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.GroupMessageStatus.GroupNotFound, result.ErrorCode);
    }

    [Fact]
    public async Task Send_NonMember_Rejected()
    {
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("mallory");
        SeedSender("mallory", 3);
        // Group exists but mallory is not in the active member list.
        SeedGroup(_groups, "alice", "bob");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsSend,
                new Contracts.GroupSendRequest(10, Guid.NewGuid(), "hi")));

        Assert.True(handled);

        var result = ReadSendResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.GroupMessageStatus.NotMember, result.ErrorCode);
        Assert.Empty(_messages.SavedPrivateCalls);
    }

    // ------------------------------------------------------------------
    // groups.send — save → ACK → forward ordering
    // ------------------------------------------------------------------

    [Fact]
    public async Task Send_Success_SavesBeforeAck_WithAuthenticatedSender()
    {
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");
        SeedSender();
        SeedGroup(_groups, "alice", "bob");

        Guid operationId = Guid.NewGuid();
        DateTimeOffset createdAt = DateTimeOffset.UtcNow;

        var bobSession = new FakeChatSession("s-bob");
        bobSession.TrySetAuthenticated("bob");
        _sessions.TryAdd(bobSession, "bob");

        _messages.SavedPrivateResult = new SavedPrivateMessage(
            100, 10, 1, "hello group", createdAt, WasDuplicate: false);

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsSend,
                new Contracts.GroupSendRequest(10, operationId, "hello group")));

        Assert.True(handled);

        // The sender id ALWAYS resolves from the authenticated
        // identity, never from a client-supplied field.
        var (convId, senderId, opId, text) = Assert.Single(_messages.SavedGroupCalls);
        Assert.Equal(10, convId);
        Assert.Equal(1, senderId);
        Assert.Equal(operationId, opId);
        Assert.Equal("hello group", text);

        // ACK to the sender first, then the push to the member
        // session — persistence happened before both.
        Assert.Equal(1, context.Sent.Count);
        Assert.Equal(MessageTypes.GroupsSendResult, context.Sent[0].Type);
        ChatMessage push = Assert.Single(bobSession.Sent);
        Assert.Equal(MessageTypes.GroupsReceived, push.Type);

        var ack = ReadSendResult(context);
        Assert.NotNull(ack);
        Assert.True(ack!.Success);
        Assert.Equal(Contracts.GroupMessageStatus.Ok, ack.ErrorCode);
        Assert.Equal(100, ack.MessageId);
        Assert.Equal(10, ack.ConversationId);
        Assert.Equal(operationId, ack.OperationId);
        Assert.Equal(createdAt, ack.CreatedAtUtc);

        // RequestId correlation: the ACK echoes the request id; the
        // push envelope carries an empty RequestId.
        Assert.Equal("req-1", context.Sent[0].RequestId);
        Assert.Equal(string.Empty, push.RequestId);
    }

    [Fact]
    public async Task Send_Success_DeliversToOnlineActiveMembersExceptSender()
    {
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");
        SeedSender();
        SeedGroup(_groups, "alice", "bob", "carol");

        var bobSession = new FakeChatSession("s-bob");
        bobSession.TrySetAuthenticated("bob");
        _sessions.TryAdd(bobSession, "bob");

        var carolSession = new FakeChatSession("s-carol");
        carolSession.TrySetAuthenticated("carol");
        _sessions.TryAdd(carolSession, "carol");

        _messages.SavedPrivateResult = new SavedPrivateMessage(
            100, 10, 1, "hello", DateTimeOffset.UtcNow, WasDuplicate: false);

        await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsSend,
                new Contracts.GroupSendRequest(10, Guid.NewGuid(), "hello")));

        // Each online active member except the sender got exactly one
        // groups.received push with the persisted data.
        foreach (var session in new[] { bobSession, carolSession })
        {
            ChatMessage push = Assert.Single(session.Sent);
            Assert.Equal(MessageTypes.GroupsReceived, push.Type);
            Assert.Equal(string.Empty, push.RequestId);

            var evt = push.GetPayload<Contracts.GroupReceivedEvent>();
            Assert.NotNull(evt);
            Assert.Equal(100, evt!.MessageId);
            Assert.Equal(10, evt.ConversationId);
            Assert.Equal("Nhóm test", evt.GroupName);
            Assert.Equal(1, evt.SenderAccountId);
            Assert.Equal("alice", evt.SenderUsername);
            Assert.Equal("hello", evt.Text);
        }

        // The sender's own session is not pushed a duplicate.
        Assert.Equal(1, context.Sent.Count);
    }

    [Fact]
    public async Task Send_OfflineMember_NoPush()
    {
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");
        SeedSender();
        // dave is an active member but has NO session (offline).
        SeedGroup(_groups, "alice", "dave");

        _messages.SavedPrivateResult = new SavedPrivateMessage(
            100, 10, 1, "hello", DateTimeOffset.UtcNow, WasDuplicate: false);

        await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsSend,
                new Contracts.GroupSendRequest(10, Guid.NewGuid(), "hello")));

        // Only the ACK was sent; no push for the offline member.
        Assert.Equal(1, context.Sent.Count);
        Assert.Equal(MessageTypes.GroupsSendResult, context.Sent[0].Type);
    }

    [Fact]
    public async Task Send_FormerMemberNotInActiveList_NeverReceives()
    {
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");
        SeedSender();
        // "former" left the group — NOT in the active member list, but
        // still has an online session. The push must never reach them.
        SeedGroup(_groups, "alice");

        var formerSession = new FakeChatSession("s-former");
        formerSession.TrySetAuthenticated("former");
        _sessions.TryAdd(formerSession, "former");

        _messages.SavedPrivateResult = new SavedPrivateMessage(
            100, 10, 1, "hello", DateTimeOffset.UtcNow, WasDuplicate: false);

        await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsSend,
                new Contracts.GroupSendRequest(10, Guid.NewGuid(), "hello")));

        Assert.Empty(formerSession.Sent);
    }

    [Fact]
    public async Task Send_NoGlobalBroadcast_UnrelatedUserNeverReceives()
    {
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");
        SeedSender();
        SeedGroup(_groups, "alice", "bob");

        var bobSession = new FakeChatSession("s-bob");
        bobSession.TrySetAuthenticated("bob");
        _sessions.TryAdd(bobSession, "bob");

        // eve is online but NOT a member of this group.
        var eveSession = new FakeChatSession("s-eve");
        eveSession.TrySetAuthenticated("eve");
        _sessions.TryAdd(eveSession, "eve");

        _messages.SavedPrivateResult = new SavedPrivateMessage(
            100, 10, 1, "hello", DateTimeOffset.UtcNow, WasDuplicate: false);

        await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsSend,
                new Contracts.GroupSendRequest(10, Guid.NewGuid(), "hello")));

        Assert.Single(bobSession.Sent);
        Assert.Empty(eveSession.Sent);
    }

    // ------------------------------------------------------------------
    // groups.send — idempotency
    // ------------------------------------------------------------------

    [Fact]
    public async Task Send_DuplicateOperationId_AcksOriginal_NeverReForwards()
    {
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");
        SeedSender();
        SeedGroup(_groups, "alice", "bob");

        var bobSession = new FakeChatSession("s-bob");
        bobSession.TrySetAuthenticated("bob");
        _sessions.TryAdd(bobSession, "bob");

        Guid operationId = Guid.NewGuid();

        _messages.SavedPrivateResult = new SavedPrivateMessage(
            100, 10, 1, "hello", DateTimeOffset.UtcNow, WasDuplicate: true);

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsSend,
                new Contracts.GroupSendRequest(10, operationId, "hello")));

        Assert.True(handled);

        // The retry is ACKed with the ORIGINAL message id...
        var ack = ReadSendResult(context);
        Assert.NotNull(ack);
        Assert.True(ack!.Success);
        Assert.Equal(Contracts.GroupMessageStatus.Ok, ack.ErrorCode);
        Assert.Equal(100, ack.MessageId);
        Assert.Equal(operationId, ack.OperationId);

        // ...but NO second groups.received push is emitted.
        Assert.Empty(bobSession.Sent);
        Assert.Equal(1, context.Sent.Count);
    }

    [Fact]
    public async Task Send_OperationIdReusedForDifferentMessage_OperationConflict()
    {
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");
        SeedSender();
        SeedGroup(_groups, "alice", "bob");

        _messages.SavedPrivateResult = new SavedPrivateMessage(
            100, 10, 1, "original", DateTimeOffset.UtcNow,
            WasDuplicate: false, IsConflict: true);

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsSend,
                new Contracts.GroupSendRequest(10, Guid.NewGuid(), "different text")));

        Assert.True(handled);

        var ack = ReadSendResult(context);
        Assert.NotNull(ack);
        Assert.False(ack!.Success);
        Assert.Equal(Contracts.GroupMessageStatus.OperationConflict, ack.ErrorCode);
        Assert.Equal(0, ack.MessageId);

        // A conflict is never forwarded.
        Assert.Equal(1, context.Sent.Count);
    }

    // ------------------------------------------------------------------
    // groups.send — storage failures
    // ------------------------------------------------------------------

    [Fact]
    public async Task Send_RepositoryThrows_Unavailable_NoAckSuccess()
    {
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");
        SeedSender();
        SeedGroup(_groups, "alice", "bob");

        // M5-T6: the S4 save path is SaveGroupMessageAsync.
        _messages.ThrowOnSaveGroup = true;

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsSend,
                new Contracts.GroupSendRequest(10, Guid.NewGuid(), "hello")));

        Assert.True(handled);

        var ack = ReadSendResult(context);
        Assert.NotNull(ack);
        Assert.False(ack!.Success);
        Assert.Equal(Contracts.GroupMessageStatus.Unavailable, ack.ErrorCode);
        Assert.Equal(0, ack.MessageId);
    }

    [Fact]
    public async Task Send_SaveReturnsNull_Unauthorized()
    {
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");
        SeedSender();
        SeedGroup(_groups, "alice", "bob");

        // M5-T6: with S4 the repository never returns null — an
        // unknown sender maps to SenderNotFound, which the handler
        // reports as unavailable (the authenticated identity was
        // already resolved before the save).
        _messages.SavedGroupResult = new GroupSendAuthorization(
            GroupSendAuthorizationStatus.SenderNotFound, null);

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsSend,
                new Contracts.GroupSendRequest(10, Guid.NewGuid(), "hello")));

        Assert.True(handled);

        var ack = ReadSendResult(context);
        Assert.NotNull(ack);
        Assert.False(ack!.Success);
        Assert.Equal(Contracts.GroupMessageStatus.Unavailable, ack.ErrorCode);
    }

    [Fact]
    public async Task Send_MemberResolutionFailsAfterSave_AckStillSuccess()
    {
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");
        SeedSender();
        SeedGroup(_groups, "alice", "bob");

        _messages.SavedPrivateResult = new SavedPrivateMessage(
            100, 10, 1, "hello", DateTimeOffset.UtcNow, WasDuplicate: false);

        // The message IS persisted and the sender ACKed; a
        // delivery-list failure must not fail the operation.
        _groups.ThrowOnGetActiveMembers = true;

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsSend,
                new Contracts.GroupSendRequest(10, Guid.NewGuid(), "hello")));

        Assert.True(handled);

        var ack = ReadSendResult(context);
        Assert.NotNull(ack);
        Assert.True(ack!.Success);
        Assert.Equal(100, ack.MessageId);
        Assert.Equal(1, context.Sent.Count);
    }

    // ------------------------------------------------------------------
    // Dispatcher routing
    // ------------------------------------------------------------------

    [Fact]
    public async Task Dispatcher_RoutesGroupsSendToHandler()
    {
        // A groups.send envelope must reach GroupSendMessageHandler
        // (one message type per handler, M3-T3 lesson).
        var context = new FakeMessageContext();

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsSend,
                new Contracts.GroupSendRequest(10, Guid.NewGuid(), "hi")));

        Assert.True(handled);
        Assert.Equal(MessageTypes.GroupsSendResult, context.Sent[0].Type);
    }
}

/// <summary>IGroupRepository fake for the M5-T4 handler tests:
/// dictionary-backed groups and active-member lists.</summary>
internal sealed class FakeGroupMessagingGroupRepository : IGroupRepository
{
    public Dictionary<long, CreatedGroup> Groups { get; } = new();

    public Dictionary<long, List<string>> ActiveMembers { get; } = new();

    /// <summary>Account id → username map so the role check can
    /// resolve which account the handler asked about.</summary>
    public Dictionary<long, string> UsernameById { get; } = new();

    public bool ThrowOnGetActiveMembers { get; set; }

    public Task<(GroupCreationStatus, CreatedGroup?)> CreateGroupAsync(
        long creatorAccountId, string name,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<(GroupCreationStatus, CreatedGroup?)> CreateGroupWithMembersAsync(
        long creatorAccountId, string name,
        IReadOnlyList<long> memberAccountIds,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<CreatedGroup?> FindGroupByIdAsync(
        long conversationId, CancellationToken cancellationToken = default)
        => Task.FromResult(Groups.TryGetValue(conversationId, out var g) ? g : null);

    public Task<string?> GetActiveMemberRoleAsync(
        long conversationId, long accountId,
        CancellationToken cancellationToken = default)
    {
        if (!UsernameById.TryGetValue(accountId, out string? username))
            return Task.FromResult<string?>(null);

        bool isActive = ActiveMembers.TryGetValue(conversationId, out var m) &&
            m.Contains(username, StringComparer.OrdinalIgnoreCase);

        return Task.FromResult<string?>(isActive ? "MEMBER" : null);
    }

    public Task<int> CountActiveMembersAsync(
        long conversationId, CancellationToken cancellationToken = default)
        => Task.FromResult(
            ActiveMembers.TryGetValue(conversationId, out var m) ? m.Count : 0);

    public Task<IReadOnlyList<string>> GetActiveMemberUsernamesAsync(
        long conversationId, CancellationToken cancellationToken = default)
    {
        if (ThrowOnGetActiveMembers)
            throw new InvalidOperationException("boom");

        return Task.FromResult<IReadOnlyList<string>>(
            ActiveMembers.TryGetValue(conversationId, out var m)
                ? m
                : []);
    }

    /// <summary>Active membership history boundary per (conversation,
    /// username) — null means NO active membership (rejected).</summary>
    public Dictionary<long, Dictionary<string, DateTimeOffset?>> HistoryAccess { get; } = new();

    public Task<DateTimeOffset?> GetActiveMemberHistoryAccessFromAsync(
        long conversationId, long accountId,
        CancellationToken cancellationToken = default)
    {
        if (!UsernameById.TryGetValue(accountId, out string? username))
            return Task.FromResult<DateTimeOffset?>(null);

        bool isActive = ActiveMembers.TryGetValue(conversationId, out var m) &&
            m.Contains(username, StringComparer.OrdinalIgnoreCase);

        if (!isActive)
            return Task.FromResult<DateTimeOffset?>(null);

        return Task.FromResult(
            HistoryAccess.TryGetValue(conversationId, out var byUser) &&
            byUser.TryGetValue(username, out var boundary)
                ? boundary
                : (DateTimeOffset?)DateTimeOffset.MinValue);
    }

    // M5-T6: management operations are not exercised by the M5-T4
    // group-messaging handler tests. They throw InvalidOperationException
    // (the storage-failure convention handlers catch and map to
    // "unavailable"), NOT NotSupportedException, which would escape
    // the handlers' catch filter.
    public Task<GroupManagementOutcome> LeaveGroupAsync(
        long conversationId, long accountId,
        CancellationToken cancellationToken = default)
        => throw new InvalidOperationException("management not supported by fake");

    public Task<GroupManagementOutcome> RemoveMemberAsync(
        long conversationId, long adminId, long targetId,
        CancellationToken cancellationToken = default)
        => throw new InvalidOperationException("management not supported by fake");

    public Task<GroupManagementOutcome> SetMemberRoleAsync(
        long conversationId, long adminId, long targetId, string newRole,
        CancellationToken cancellationToken = default)
        => throw new InvalidOperationException("management not supported by fake");

    public Task<GroupManagementOutcome> TransferAdminAsync(
        long conversationId, long callerAccountId, long successorAccountId,
        bool leaveAfterTransfer,
        CancellationToken cancellationToken = default)
    {
        LastTransferCall = (
            conversationId, callerAccountId, successorAccountId,
            leaveAfterTransfer);
        return Task.FromResult(TransferOutcome);
    }

    /// <summary>Single-ADMIN ownership tests: the outcome the fake
    /// returns for TransferAdminAsync and the last recorded call
    /// (conversationId, callerId, successorId, leaveAfterTransfer).</summary>
    public GroupManagementOutcome TransferOutcome { get; set; }
        = GroupManagementOutcome.Failed;

    public (long ConversationId, long CallerId, long SuccessorId,
        bool LeaveAfterTransfer)? LastTransferCall { get; private set; }

    public Task<GroupManagementOutcome> DeleteGroupAsync(
        long conversationId, long adminId,
        CancellationToken cancellationToken = default)
        => throw new InvalidOperationException("management not supported by fake");

    public Task<IReadOnlyList<GroupSummary>> ListActiveGroupsAsync(
        long accountId, CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<GroupSummary>>([]);

    public Task<GroupManagementOutcome> AddMemberAsync(
        long conversationId, long callerAccountId, long targetAccountId,
        CancellationToken cancellationToken = default)
        => throw new InvalidOperationException("management not supported by fake");

    public Task<IReadOnlyList<GroupMemberDetail>?> ListActiveMemberDetailsAsync(
        long conversationId, long callerAccountId,
        CancellationToken cancellationToken = default)
        => throw new InvalidOperationException("management not supported by fake");

    public Task<GroupManagementOutcome> BanMemberAsync(
        long conversationId, long callerAccountId, long targetAccountId,
        string? reason, CancellationToken cancellationToken = default)
        => throw new InvalidOperationException("management not supported by fake");

    public Task<GroupManagementOutcome> UnbanMemberAsync(
        long conversationId, long callerAccountId, long targetAccountId,
        CancellationToken cancellationToken = default)
        => throw new InvalidOperationException("management not supported by fake");

    public Task<IReadOnlyList<GroupBanDetail>?> ListBansAsync(
        long conversationId, long callerAccountId,
        CancellationToken cancellationToken = default)
        => throw new InvalidOperationException("management not supported by fake");

    public Task<bool> IsBannedAsync(
        long conversationId, long accountId,
        CancellationToken cancellationToken = default)
        => Task.FromResult(false);
}

/// <summary>Dictionary-backed IAccountRepository fake for the M5-T4
/// handler tests.</summary>
internal sealed class FakeGroupMessagingAccountRepository : IAccountRepository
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
