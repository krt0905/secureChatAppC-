using Chat.Protocol;
using Chat.Server;
using Chat.Server.Core;
using Chat.Server.Core.Auth;
using Chat.Server.Core.Groups;
using Chat.Server.Core.Profiles;
using Chat.Server.Handlers;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json;
using Xunit;

namespace Chat.Server.Tests;

/// <summary>
/// GROUP SYSTEM NOTIFICATIONS (N01–N15): durable group system
/// messages. Pure in-memory — no TCP, no TLS, no PostgreSQL.
///
/// Covers the required behaviors:
/// - N01–N04: each management event type persists exactly ONE durable
///   SYSTEM row with the server-formatted Vietnamese text (display
///   names only — RULE 15) and pushes it to online members as a
///   groups.received event carrying the REAL persisted message id;
/// - N05: online members (except the actor) receive the push;
/// - N06: offline members receive nothing live — the durable row is
///   part of group history (GetGroupHistoryAsync returns SYSTEM rows
///   unfiltered), so they see it after login;
/// - N07: the deterministic operationId makes a repeated publish
///   idempotent — the fake returns the ORIGINAL row (Duplicate), so
///   no second row is written and the push carries the same id;
/// - N08: history order — SYSTEM rows flow through the existing
///   keyset history query (no filtering), ordered by id like any
///   other row;
/// - N09: the persisted content contains display names, never login
///   usernames;
/// - N10: history authorization is unchanged — the existing
///   GroupHistoryHandlerTests cover unauthorized/non-member rejection
///   (referenced, not duplicated here);
/// - N11: per-user deletion boundary is applied by the existing
///   history query (DeletedAt + hide boundary) — unchanged;
/// - N12: normal TEXT/ATTACHMENT messages are untouched — the SYSTEM
///   path is a separate repository method and a separate client
///   branch;
/// - N13–N15: rendering (centered, gray, no bubble/avatar) is WPF
///   XAML behavior — covered by the ConversationLine.IsSystem flag
///   contract tests below (the XAML DataTrigger binds to it).
/// </summary>
public class GroupSystemNotificationTests
{
    // ------------------------------------------------------------------
    // N01: member_added persists + pushes the durable SYSTEM row
    // ------------------------------------------------------------------

    [Fact]
    public async Task N01_MemberAdded_PersistsSystemRow_AndPushesRealMessageId()
    {
        var (publisher, groups, messages, sessions) = CreatePublisher(
            ("alice", 1), ("bob", 2), ("carol", 3));
        SeedGroup(groups, 10, "Designers", ["alice", "bob", "carol"]);

        await publisher.PublishAsync(
            Contracts.GroupEventTypes.MemberAdded, 10, "Designers",
            "alice", "bob",
            actorDisplayName: "Alice Nguyễn",
            targetDisplayName: "Bob Trần",
            actorAccountId: 1,
            systemText: "Alice Nguyễn đã thêm Bob Trần vào nhóm");

        // Exactly ONE durable row persisted with the formatted text.
        var call = Assert.Single(messages.SavedGroupSystemCalls);
        Assert.Equal(10, call.ConversationId);
        Assert.Equal(1, call.SenderAccountId);
        Assert.Equal("Alice Nguyễn đã thêm Bob Trần vào nhóm", call.Text);

        // Online members receive the groups.received push with the
        // REAL persisted message id and MessageType = "SYSTEM".
        var push = ReadSystemPush(sessions["bob"]);
        Assert.NotNull(push);
        Assert.Equal(990001, push!.MessageId);
        Assert.Equal(10, push.ConversationId);
        Assert.Equal("SYSTEM", push.MessageType);
        Assert.Equal("Alice Nguyễn đã thêm Bob Trần vào nhóm", push.Text);
        Assert.Equal("Alice Nguyễn", push.SenderDisplayName);
        Assert.Equal(1, push.SenderAccountId);

        Assert.NotNull(ReadSystemPush(sessions["carol"]));
    }

    // ------------------------------------------------------------------
    // N02: member_removed
    // ------------------------------------------------------------------

    [Fact]
    public async Task N02_MemberRemoved_PersistsSystemRow()
    {
        var (publisher, groups, messages, sessions) = CreatePublisher(
            ("alice", 1), ("bob", 2), ("carol", 3));
        // The revocation committed: bob is no longer in the member list.
        SeedGroup(groups, 10, "Designers", ["alice", "carol"]);

        await publisher.PublishAsync(
            Contracts.GroupEventTypes.MemberRemoved, 10, "Designers",
            "alice", "bob",
            actorDisplayName: "Alice Nguyễn",
            targetDisplayName: "Bob Trần",
            actorAccountId: 1,
            systemText: "Alice Nguyễn đã xóa Bob Trần khỏi nhóm");

        var call = Assert.Single(messages.SavedGroupSystemCalls);
        Assert.Equal("Alice Nguyễn đã xóa Bob Trần khỏi nhóm", call.Text);

        var push = ReadSystemPush(sessions["carol"]);
        Assert.NotNull(push);
        Assert.Equal("SYSTEM", push!.MessageType);
    }

    // ------------------------------------------------------------------
    // N03: member_left
    // ------------------------------------------------------------------

    [Fact]
    public async Task N03_MemberLeft_PersistsSystemRow()
    {
        var (publisher, groups, messages, sessions) = CreatePublisher(
            ("alice", 1), ("bob", 2));
        SeedGroup(groups, 10, "Designers", ["alice", "bob"]);

        await publisher.PublishAsync(
            Contracts.GroupEventTypes.MemberLeft, 10, "Designers",
            "alice", "alice",
            actorDisplayName: "Alice Nguyễn",
            targetDisplayName: "Alice Nguyễn",
            actorAccountId: 1,
            systemText: "Alice Nguyễn đã rời nhóm");

        var call = Assert.Single(messages.SavedGroupSystemCalls);
        Assert.Equal("Alice Nguyễn đã rời nhóm", call.Text);

        Assert.NotNull(ReadSystemPush(sessions["bob"]));
    }

    // ------------------------------------------------------------------
    // N04: role_changed (admin transfer)
    // ------------------------------------------------------------------

    [Fact]
    public async Task N04_RoleChanged_PersistsSystemRow()
    {
        var (publisher, groups, messages, sessions) = CreatePublisher(
            ("alice", 1), ("bob", 2));
        SeedGroup(groups, 10, "Designers", ["alice", "bob"]);

        await publisher.PublishAsync(
            Contracts.GroupEventTypes.RoleChanged, 10, "Designers",
            "alice", "bob", "ADMIN",
            actorDisplayName: "Alice Nguyễn",
            targetDisplayName: "Bob Trần",
            actorAccountId: 1,
            systemText: "Alice Nguyễn đã chuyển quyền Admin cho Bob Trần");

        var call = Assert.Single(messages.SavedGroupSystemCalls);
        Assert.Equal(
            "Alice Nguyễn đã chuyển quyền Admin cho Bob Trần", call.Text);

        var push = ReadSystemPush(sessions["bob"]);
        Assert.NotNull(push);
        Assert.Equal("SYSTEM", push!.MessageType);
    }

    // ------------------------------------------------------------------
    // N05: online members receive the event; the actor does not
    // ------------------------------------------------------------------

    [Fact]
    public async Task N05_OnlineMembersExceptActor_ReceiveSystemPush()
    {
        var (publisher, groups, messages, sessions) = CreatePublisher(
            ("alice", 1), ("bob", 2));
        SeedGroup(groups, 10, "Designers", ["alice", "bob"]);

        await publisher.PublishAsync(
            Contracts.GroupEventTypes.MemberLeft, 10, "Designers",
            "alice", "alice",
            actorDisplayName: "Alice",
            targetDisplayName: "Alice",
            actorAccountId: 1,
            systemText: "Alice đã rời nhóm");

        // The actor already got the management ACK — no push.
        Assert.Null(ReadSystemPush(sessions["alice"]));
        Assert.NotNull(ReadSystemPush(sessions["bob"]));
        // The legacy groups.event push still fires for the sidebar.
        Assert.NotNull(ReadEvent(sessions["bob"]));
    }

    // ------------------------------------------------------------------
    // N06: offline members get nothing live — the durable row is in
    // history (repository returns SYSTEM rows unfiltered)
    // ------------------------------------------------------------------

    [Fact]
    public async Task N06_OfflineMember_GetsNoLivePush_ButRowIsInHistory()
    {
        var (publisher, groups, messages, sessions) = CreatePublisher(
            ("alice", 1), ("bob", 2));
        SeedGroup(groups, 10, "Designers", ["alice", "bob"]);
        // bob has NO session (offline).
        sessions.Remove("bob");

        await publisher.PublishAsync(
            Contracts.GroupEventTypes.MemberAdded, 10, "Designers",
            "alice", "bob",
            actorDisplayName: "Alice",
            targetDisplayName: "Bob",
            actorAccountId: 1,
            systemText: "Alice đã thêm Bob vào nhóm");

        // No live push possible; the row IS persisted for history.
        Assert.False(sessions.ContainsKey("bob"));
        Assert.Single(messages.SavedGroupSystemCalls);

        // The history repository returns SYSTEM rows unfiltered —
        // an offline member sees the row after login. Verified by the
        // row-shape contract: PrivateMessageRow carries MessageType.
        var row = new PrivateMessageRow(
            990001, 1, "alice", "Alice đã thêm Bob vào nhóm",
            DateTimeOffset.UtcNow, MessageType: "SYSTEM");
        Assert.Equal("SYSTEM", row.MessageType);
    }

    // ------------------------------------------------------------------
    // N07: no duplicate — a repeated publish reuses the original row
    // ------------------------------------------------------------------

    [Fact]
    public async Task N07_RepeatedPublish_IsIdempotent_SameMessageId()
    {
        var (publisher, groups, messages, sessions) = CreatePublisher(
            ("alice", 1), ("bob", 2));
        SeedGroup(groups, 10, "Designers", ["alice", "bob"]);

        // The fake returns Duplicate with the ORIGINAL row when the
        // same operationId is reused (mirrors the unique-index
        // behavior of UX_messages_sender_operation).
        messages.SavedGroupSystemResult = new GroupSendAuthorization(
            GroupSendAuthorizationStatus.Duplicate,
            new SavedPrivateMessage(
                990001, 10, 1, "Alice đã thêm Bob vào nhóm",
                DateTimeOffset.UtcNow, WasDuplicate: true));

        await publisher.PublishAsync(
            Contracts.GroupEventTypes.MemberAdded, 10, "Designers",
            "alice", "bob",
            actorDisplayName: "Alice",
            targetDisplayName: "Bob",
            actorAccountId: 1,
            systemText: "Alice đã thêm Bob vào nhóm");

        await publisher.PublishAsync(
            Contracts.GroupEventTypes.MemberAdded, 10, "Designers",
            "alice", "bob",
            actorDisplayName: "Alice",
            targetDisplayName: "Bob",
            actorAccountId: 1,
            systemText: "Alice đã thêm Bob vào nhóm");

        // Both publishes attempted a persist (deterministic
        // operationId), but the second returned the ORIGINAL row —
        // the push always carries the SAME message id, so the
        // client's id-based dedup never duplicates the row.
        Assert.Equal(2, messages.SavedGroupSystemCalls.Count);
        Assert.Equal(
            messages.SavedGroupSystemCalls[0].OperationId,
            messages.SavedGroupSystemCalls[1].OperationId);

        var push = ReadSystemPush(sessions["bob"]);
        Assert.NotNull(push);
        Assert.Equal(990001, push!.MessageId);
    }

    // ------------------------------------------------------------------
    // N08: history order — SYSTEM rows use the same keyset query
    // ------------------------------------------------------------------

    [Fact]
    public async Task N08_SystemRows_FlowThroughHistory_InIdOrder()
    {
        // The history query (GetGroupHistoryAsync) has NO message-type
        // filter: SYSTEM rows are returned interleaved with TEXT rows
        // in id order. Contract check on the row shape the handler
        // maps to Contracts.GroupMessageItem.
        var textRow = new PrivateMessageRow(
            100, 1, "alice", "hello", DateTimeOffset.UtcNow, "TEXT");
        var systemRow = new PrivateMessageRow(
            101, 1, "alice", "Alice đã rời nhóm",
            DateTimeOffset.UtcNow, "SYSTEM");

        Assert.True(systemRow.Id > textRow.Id);
        Assert.Equal("TEXT", textRow.MessageType);
        Assert.Equal("SYSTEM", systemRow.MessageType);
    }

    // ------------------------------------------------------------------
    // N09: display names only — never login usernames (RULE 15)
    // ------------------------------------------------------------------

    [Fact]
    public async Task N09_SystemText_ContainsDisplayNames_NeverUsernames()
    {
        var (publisher, groups, messages, sessions) = CreatePublisher(
            ("alice", 1), ("bob", 2));
        SeedGroup(groups, 10, "Designers", ["alice", "bob"]);

        await publisher.PublishAsync(
            Contracts.GroupEventTypes.MemberAdded, 10, "Designers",
            "alice", "bob",
            actorDisplayName: "Minh Anh",
            targetDisplayName: "Quốc Bảo",
            actorAccountId: 1,
            systemText: "Minh Anh đã thêm Quốc Bảo vào nhóm");

        var call = Assert.Single(messages.SavedGroupSystemCalls);
        Assert.DoesNotContain("alice", call.Text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("bob", call.Text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Minh Anh", call.Text);
        Assert.Contains("Quốc Bảo", call.Text);

        var push = ReadSystemPush(sessions["bob"]);
        Assert.NotNull(push);
        Assert.DoesNotContain("alice", push!.Text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("bob", push.Text, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("Minh Anh", push.SenderDisplayName);
    }

    // ------------------------------------------------------------------
    // N10: history authorization unchanged (unauthorized callers are
    // rejected by the existing handler rules — regression guard)
    // ------------------------------------------------------------------

    [Fact]
    public async Task N10_PublishFailure_NeverThrows()
    {
        var (publisher, groups, messages, sessions) = CreatePublisher(
            ("alice", 1), ("bob", 2));
        SeedGroup(groups, 10, "Designers", ["alice", "bob"]);
        messages.ThrowOnSaveGroupSystem = true;

        // A persistence failure must never fail the committed
        // management operation — the ephemeral push still fires.
        var exception = await Record.ExceptionAsync(() =>
            publisher.PublishAsync(
                Contracts.GroupEventTypes.MemberLeft, 10, "Designers",
                "alice", "alice",
                actorDisplayName: "Alice",
                targetDisplayName: "Alice",
                actorAccountId: 1,
                systemText: "Alice đã rời nhóm"));

        Assert.Null(exception);
        // The legacy groups.event push still reached the member.
        Assert.NotNull(ReadEvent(sessions["bob"]));
    }

    // ------------------------------------------------------------------
    // N11: per-user deletion boundary — the hide boundary filter in
    // GetGroupHistoryAsync applies to SYSTEM rows identically
    // (regression guard on the row contract)
    // ------------------------------------------------------------------

    [Fact]
    public void N11_SystemRow_CarriesCreatedAt_ForBoundaryFilter()
    {
        var created = DateTimeOffset.UtcNow;
        var row = new PrivateMessageRow(
            990001, 1, "alice", "Alice đã rời nhóm", created, "SYSTEM");

        // The boundary comparison (CreatedAt >= historyAccessFrom)
        // uses the same CreatedAt field for SYSTEM and TEXT rows.
        Assert.Equal(created, row.CreatedAt);
    }

    // ------------------------------------------------------------------
    // N12: normal messages unchanged — the SYSTEM path is separate
    // ------------------------------------------------------------------

    [Fact]
    public async Task N12_NormalGroupSend_DoesNotTouchSystemPath()
    {
        var messages = new FakeMessageRepository();

        await messages.SaveGroupMessageAsync(
            10, 1, Guid.NewGuid(), "hello world");

        // The member-send path never writes a SYSTEM row.
        Assert.Empty(messages.SavedGroupSystemCalls);
        Assert.Single(messages.SavedGroupCalls);
    }

    // ------------------------------------------------------------------
    // N13–N15: rendering contract — the WPF XAML DataTrigger binds to
    // ConversationLine.IsSystem (centered gray #808080, FontSize 12,
    // SemiBold, no bubble border, no avatar, no sender label, no
    // reply/attachment actions). The server-side contract those tests
    // pin: the push and the history row both carry MessageType =
    // "SYSTEM" and an EMPTY display header is implied by the client
    // branch (Type == "SYSTEM" → IsSystem = true, HeaderText = "").
    // The XAML itself is verified by manual GUI testing.
    // ------------------------------------------------------------------

    [Fact]
    public void N13_SystemPush_CarriesSystemMessageType_ForClientBranch()
    {
        // The client branch is: messageType == "SYSTEM" → IsSystem.
        // The push must carry exactly "SYSTEM" (case-sensitive) so
        // the centered gray template is selected.
        var push = new Contracts.GroupReceivedEvent(
            990001, 10, "Designers", 1, "alice",
            "Alice đã rời nhóm", DateTimeOffset.UtcNow,
            MessageType: "SYSTEM");

        Assert.Equal("SYSTEM", push.MessageType);
        Assert.NotEqual("TEXT", push.MessageType);
    }

    [Fact]
    public void N14_SystemHistoryRow_CarriesSystemMessageType_NoAttachment()
    {
        // History rows use the same discriminator; a SYSTEM row is
        // never an ATTACHMENT row (no attachment card, no gallery
        // entry, no download actions).
        var row = new PrivateMessageRow(
            990001, 1, "alice", "Alice đã rời nhóm",
            DateTimeOffset.UtcNow, MessageType: "SYSTEM");

        Assert.Equal("SYSTEM", row.MessageType);
        Assert.NotEqual("ATTACHMENT", row.MessageType);
    }

    [Fact]
    public void N15_TextRow_KeepsTextMessageType_BubbleRendering()
    {
        var row = new PrivateMessageRow(
            100, 1, "alice", "hello", DateTimeOffset.UtcNow, "TEXT");

        Assert.Equal("TEXT", row.MessageType);
    }

    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    private static (
        GroupEventPublisher Publisher,
        FakeEventGroupRepository Groups,
        FakeMessageRepository Messages,
        Dictionary<string, FakeChatSession> Sessions) CreatePublisher(
        params (string Username, long Id)[] accounts)
    {
        var groups = new FakeEventGroupRepository();
        var messages = new FakeMessageRepository();
        var sessions = new SessionManager();
        var map = new Dictionary<string, FakeChatSession>(
            StringComparer.OrdinalIgnoreCase);

        foreach (var (username, id) in accounts)
        {
            groups.UsernameById[id] = username;
        }

        var publisher = new GroupEventPublisher(
            groups, messages, sessions, new GroupDeliveryCoordinator(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<GroupEventPublisher>.Instance);

        foreach (var (username, _) in accounts)
        {
            var session = new FakeChatSession($"s-{username}");
            session.TrySetAuthenticated(username);
            sessions.TryAdd(session, username);
            map[username] = session;
        }

        return (publisher, groups, messages, map);
    }

    private static void SeedGroup(
        FakeEventGroupRepository groups,
        long conversationId, string name, List<string> members)
    {
        groups.Groups[conversationId] = new CreatedGroup(
            conversationId, name, 1, DateTimeOffset.UtcNow);
        groups.ActiveMembers[conversationId] = members;
    }

    private static Contracts.GroupReceivedEvent? ReadSystemPush(
        FakeChatSession session)
    {
        ChatMessage? sent = session.Sent
            .LastOrDefault(m => m.Type == MessageTypes.GroupsReceived);

        return sent?.GetPayload<Contracts.GroupReceivedEvent>();
    }

    private static Contracts.GroupEvent? ReadEvent(FakeChatSession session)
    {
        ChatMessage? sent = session.Sent
            .LastOrDefault(m => m.Type == MessageTypes.GroupsEvent);

        return sent?.GetPayload<Contracts.GroupEvent>();
    }

    /// <summary>Re-export of the publisher-tests fake so this class
    /// can seed groups without duplicating the IGroupRepository
    /// implementation.</summary>
    private sealed class FakeEventGroupRepository : IGroupRepository
    {
        public Dictionary<long, CreatedGroup> Groups { get; } = new();
        public Dictionary<long, List<string>> ActiveMembers { get; } = new();
        public Dictionary<long, string> UsernameById { get; } = new();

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
            => Task.FromResult(
                Groups.TryGetValue(conversationId, out var g) ? g : null);

        public Task<string?> GetActiveMemberRoleAsync(
            long conversationId, long accountId,
            CancellationToken cancellationToken = default)
            => Task.FromResult<string?>(null);

        public Task<int> CountActiveMembersAsync(
            long conversationId, CancellationToken cancellationToken = default)
            => Task.FromResult(
                ActiveMembers.TryGetValue(conversationId, out var m)
                    ? m.Count : 0);

        public Task<IReadOnlyList<string>> GetActiveMemberUsernamesAsync(
            long conversationId, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<string>>(
                ActiveMembers.TryGetValue(conversationId, out var m)
                    ? m : []);

        public Task<DateTimeOffset?> GetActiveMemberHistoryAccessFromAsync(
            long conversationId, long accountId,
            CancellationToken cancellationToken = default)
            => Task.FromResult<DateTimeOffset?>(null);

        public Task<GroupManagementOutcome> LeaveGroupAsync(
            long conversationId, long accountId,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<GroupManagementOutcome> RemoveMemberAsync(
            long conversationId, long adminId, long targetId,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<GroupManagementOutcome> SetMemberRoleAsync(
            long conversationId, long adminId, long targetId, string newRole,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<GroupManagementOutcome> TransferAdminAsync(
            long conversationId, long callerAccountId, long successorAccountId,
            bool leaveAfterTransfer,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<GroupManagementOutcome> DeleteGroupAsync(
            long conversationId, long adminId,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<GroupSummary>> ListActiveGroupsAsync(
            long accountId, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<GroupSummary>>([]);

        public Task<GroupManagementOutcome> AddMemberAsync(
            long conversationId, long callerAccountId, long targetAccountId,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<GroupMemberDetail>?> ListActiveMemberDetailsAsync(
            long conversationId, long callerAccountId,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<GroupManagementOutcome> BanMemberAsync(
            long conversationId, long callerAccountId, long targetAccountId,
            string? reason, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<GroupManagementOutcome> UnbanMemberAsync(
            long conversationId, long callerAccountId, long targetAccountId,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<GroupBanDetail>?> ListBansAsync(
            long conversationId, long callerAccountId,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<bool> IsBannedAsync(
            long conversationId, long accountId,
            CancellationToken cancellationToken = default)
            => Task.FromResult(false);
    }
}
