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
/// M6-T3 (O3) tests for the post-commit group-management push events
/// (groups.event). Pure in-memory — no TCP, no TLS, no PostgreSQL.
///
/// Covers the delivery guarantees required by the task:
/// - POST-COMMIT ONLY: events are emitted only after the management
///   operation returned Success; a failed outcome never notifies;
/// - AUTHORIZED RECIPIENTS ONLY: the removed member is never a
///   recipient of the member_removed event (the member list is read
///   after the revocation commit — O5);
/// - NO DUPLICATE PUSH: the actor is always excluded (they already
///   received the management_result ACK);
/// - OFFLINE members are silently skipped (TrySend on no session);
/// - group_deleted reaches the (now former) online members even
///   though the group row is already soft-deleted.
/// </summary>
public class GroupEventPublisherTests
{
    private readonly FakeEventGroupRepository _groups = new();
    private readonly SessionManager _sessions = new();
    private readonly GroupDeliveryCoordinator _coordinator = new();
    private readonly GroupEventPublisher _publisher;

    public GroupEventPublisherTests()
    {
        _publisher = new GroupEventPublisher(
            _groups, new FakeMessageRepository(), _sessions, _coordinator,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<GroupEventPublisher>.Instance);
    }

    // ------------------------------------------------------------------
    // member_left
    // ------------------------------------------------------------------

    [Fact]
    public async Task MemberLeft_OnlineMembersExceptActor_AreNotified()
    {
        SeedGroup(10, "Designers", ["alice", "bob", "carol"]);
        var bob = SeedSession("bob");
        var carol = SeedSession("carol");

        await _publisher.PublishAsync(
            Contracts.GroupEventTypes.MemberLeft, 10, "Designers",
            "alice", "alice");

        var push = ReadEvent(bob);
        Assert.NotNull(push);
        Assert.Equal(Contracts.GroupEventTypes.MemberLeft, push!.EventType);
        Assert.Equal(10, push.ConversationId);
        Assert.Equal("Designers", push.GroupName);
        Assert.Equal("alice", push.ActorUsername);
        Assert.Equal("alice", push.TargetUsername);
        Assert.Null(push.NewRole);

        Assert.NotNull(ReadEvent(carol));
    }

    [Fact]
    public async Task MemberLeft_OfflineMembers_AreSkipped()
    {
        SeedGroup(10, "Designers", ["alice", "bob"]);
        // bob has NO session — must be silently skipped, no throw.

        await _publisher.PublishAsync(
            Contracts.GroupEventTypes.MemberLeft, 10, "Designers",
            "alice", "alice");

        // No assertion beyond "did not throw"; the actor exclusion
        // test below proves the push path itself works.
    }

    // ------------------------------------------------------------------
    // member_removed — the removed member is NEVER notified (O5)
    // ------------------------------------------------------------------

    [Fact]
    public async Task MemberRemoved_RemovedMember_IsNeverNotified()
    {
        // The revocation has already committed: the member list read
        // inside the gate no longer contains bob.
        SeedGroup(10, "Designers", ["alice", "carol"]);
        var bob = SeedSession("bob");
        var carol = SeedSession("carol");

        await _publisher.PublishAsync(
            Contracts.GroupEventTypes.MemberRemoved, 10, "Designers",
            "alice", "bob");

        // bob still has a live session but is no longer a member —
        // he must NOT receive the event.
        Assert.Null(ReadEvent(bob));

        var push = ReadEvent(carol);
        Assert.NotNull(push);
        Assert.Equal(Contracts.GroupEventTypes.MemberRemoved, push!.EventType);
        Assert.Equal("bob", push.TargetUsername);
    }

    // ------------------------------------------------------------------
    // role_changed
    // ------------------------------------------------------------------

    [Fact]
    public async Task RoleChanged_CarriesNewRole_AndNotifiesTarget()
    {
        SeedGroup(10, "Designers", ["alice", "bob"]);
        var bob = SeedSession("bob");

        await _publisher.PublishAsync(
            Contracts.GroupEventTypes.RoleChanged, 10, "Designers",
            "alice", "bob", "ADMIN");

        var push = ReadEvent(bob);
        Assert.NotNull(push);
        Assert.Equal(Contracts.GroupEventTypes.RoleChanged, push!.EventType);
        Assert.Equal("bob", push.TargetUsername);
        Assert.Equal("ADMIN", push.NewRole);
    }

    // ------------------------------------------------------------------
    // group_deleted — delivered despite the soft-deleted group row
    // ------------------------------------------------------------------

    [Fact]
    public async Task GroupDeleted_FormerOnlineMembers_AreNotified()
    {
        // The group row is already soft-deleted: FindGroupByIdAsync
        // returns null, but the member list is still readable inside
        // the gate (the members were authorized until the commit).
        SeedGroup(10, "Designers", ["alice", "bob", "carol"]);
        _groups.GroupGone = true;
        var bob = SeedSession("bob");
        var carol = SeedSession("carol");

        await _publisher.PublishGroupDeletedAsync(10, "alice");

        var push = ReadEvent(bob);
        Assert.NotNull(push);
        Assert.Equal(Contracts.GroupEventTypes.GroupDeleted, push!.EventType);
        Assert.Equal(10, push.ConversationId);

        Assert.NotNull(ReadEvent(carol));
    }

    // ------------------------------------------------------------------
    // Actor exclusion (no duplicate push on the actor's own session)
    // ------------------------------------------------------------------

    [Fact]
    public async Task Actor_IsExcludedFromRecipients()
    {
        SeedGroup(10, "Designers", ["alice", "bob"]);
        var alice = SeedSession("alice");
        var bob = SeedSession("bob");

        await _publisher.PublishAsync(
            Contracts.GroupEventTypes.MemberLeft, 10, "Designers",
            "alice", "alice");

        Assert.Null(ReadEvent(alice));
        Assert.NotNull(ReadEvent(bob));
    }

    // ------------------------------------------------------------------
    // Deleted/missing group suppresses live events
    // ------------------------------------------------------------------

    [Fact]
    public async Task LiveEvent_MissingGroup_IsSuppressed()
    {
        SeedGroup(10, "Designers", ["alice", "bob"]);
        _groups.GroupGone = true;
        var bob = SeedSession("bob");

        await _publisher.PublishAsync(
            Contracts.GroupEventTypes.MemberLeft, 10, "Designers",
            "alice", "alice");

        // A soft-deleted group has no authorized recipients for a
        // live event — nothing is pushed.
        Assert.Null(ReadEvent(bob));
    }

    // ------------------------------------------------------------------
    // Repository failure never escapes (fire-safe delivery)
    // ------------------------------------------------------------------

    [Fact]
    public async Task RepositoryFailure_DoesNotThrow()
    {
        SeedGroup(10, "Designers", ["alice", "bob"]);
        _groups.ThrowOnMembers = true;

        await _publisher.PublishAsync(
            Contracts.GroupEventTypes.MemberLeft, 10, "Designers",
            "alice", "alice");
    }

    // ------------------------------------------------------------------
    // Handler wiring: leave success emits exactly one event push
    // ------------------------------------------------------------------

    [Fact]
    public async Task LeaveHandler_Success_EmitsSingleEventPush()
    {
        var services = new ServiceCollection();
        services.AddLogging();

        var groups = new FakeEventGroupRepository();
        groups.Groups[10] = new CreatedGroup(
            10, "Designers", 1, DateTimeOffset.UtcNow);
        groups.ActiveMembers[10] = ["alice", "bob"];
        groups.UsernameById[1] = "alice";
        groups.NextLeaveOutcome = GroupManagementOutcome.Success;

        var accounts = new FakeEventAccountRepository();
        accounts.Accounts["alice"] =
            new AccountRecord(1, "alice", "ALICE", [], [], 600_000);

        var sessions = new SessionManager();
        var coordinator = new GroupDeliveryCoordinator();

        var bob = new FakeChatSession("s-bob");
        bob.TrySetAuthenticated("bob");
        sessions.TryAdd(bob, "bob");

        services.AddSingleton<IGroupRepository>(groups);
        services.AddSingleton<IAccountRepository>(accounts);
        services.AddSingleton<IUserProfileRepository>(new FakeUserProfileRepository());
        // GROUP SYSTEM NOTIFICATIONS: the publisher persists the
        // durable SYSTEM row through IMessageRepository (fake).
        services.AddSingleton<IMessageRepository>(new FakeMessageRepository());
        services.AddSingleton(sessions);
        services.AddSingleton<IGroupDeliveryCoordinator>(coordinator);
        services.AddSingleton<GroupEventPublisher>();
        services.AddSingleton<GroupLeaveHandler>();
        services.AddSingleton<IMessageHandler>(sp =>
            sp.GetRequiredService<GroupLeaveHandler>());
        services.AddSingleton<MessageDispatcher>();

        using var provider = services.BuildServiceProvider();
        var dispatcher = provider.GetRequiredService<MessageDispatcher>();

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await dispatcher.DispatchAsync(
            context,
            new ChatMessage
            {
                Version = ProtocolVersion.V1,
                Type = MessageTypes.GroupsLeave,
                RequestId = "req-1",
                Payload = JsonSerializer.SerializeToElement(
                    new Contracts.GroupLeaveRequest(10))
            });

        Assert.True(handled);

        // The ACK goes to the caller's context; the push goes to the
        // remaining online member's session — exactly one event.
        var ack = context.Sent.Single();
        Assert.Equal(MessageTypes.GroupsManagementResult, ack.Type);

        var push = ReadEvent(bob);
        Assert.NotNull(push);
        Assert.Equal(Contracts.GroupEventTypes.MemberLeft, push!.EventType);
        Assert.Equal("alice", push.ActorUsername);
    }

    [Fact]
    public async Task LeaveHandler_Failure_EmitsNoEventPush()
    {
        var services = new ServiceCollection();
        services.AddLogging();

        var groups = new FakeEventGroupRepository();
        groups.Groups[10] = new CreatedGroup(
            10, "Designers", 1, DateTimeOffset.UtcNow);
        groups.ActiveMembers[10] = ["alice", "bob"];
        groups.UsernameById[1] = "alice";
        groups.NextLeaveOutcome = GroupManagementOutcome.NotMember;

        var accounts = new FakeEventAccountRepository();
        accounts.Accounts["alice"] =
            new AccountRecord(1, "alice", "ALICE", [], [], 600_000);

        var sessions = new SessionManager();
        var coordinator = new GroupDeliveryCoordinator();

        var bob = new FakeChatSession("s-bob");
        bob.TrySetAuthenticated("bob");
        sessions.TryAdd(bob, "bob");

        services.AddSingleton<IGroupRepository>(groups);
        services.AddSingleton<IAccountRepository>(accounts);
        services.AddSingleton<IUserProfileRepository>(new FakeUserProfileRepository());
        // GROUP SYSTEM NOTIFICATIONS: the publisher persists the
        // durable SYSTEM row through IMessageRepository (fake).
        services.AddSingleton<IMessageRepository>(new FakeMessageRepository());
        services.AddSingleton(sessions);
        services.AddSingleton<IGroupDeliveryCoordinator>(coordinator);
        services.AddSingleton<GroupEventPublisher>();
        services.AddSingleton<GroupLeaveHandler>();
        services.AddSingleton<IMessageHandler>(sp =>
            sp.GetRequiredService<GroupLeaveHandler>());
        services.AddSingleton<MessageDispatcher>();

        using var provider = services.BuildServiceProvider();
        var dispatcher = provider.GetRequiredService<MessageDispatcher>();

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await dispatcher.DispatchAsync(
            context,
            new ChatMessage
            {
                Version = ProtocolVersion.V1,
                Type = MessageTypes.GroupsLeave,
                RequestId = "req-1",
                Payload = JsonSerializer.SerializeToElement(
                    new Contracts.GroupLeaveRequest(10))
            });

        // A failed operation never notifies anyone.
        Assert.Null(ReadEvent(bob));
    }

    // ------------------------------------------------------------------
    // Helpers & fakes
    // ------------------------------------------------------------------

    private void SeedGroup(
        long conversationId, string name, List<string> members)
    {
        _groups.Groups[conversationId] = new CreatedGroup(
            conversationId, name, 1, DateTimeOffset.UtcNow);
        _groups.ActiveMembers[conversationId] = members;
    }

    private FakeChatSession SeedSession(string username)
    {
        var session = new FakeChatSession($"s-{username}");
        session.TrySetAuthenticated(username);
        _sessions.TryAdd(session, username);
        return session;
    }

    private static Contracts.GroupEvent? ReadEvent(FakeChatSession session)
    {
        // GROUP SYSTEM NOTIFICATIONS: a successful management event
        // now delivers TWO pushes — the legacy groups.event AND the
        // durable groups.received (MessageType = "SYSTEM"). Find the
        // groups.event among all sent messages.
        ChatMessage? sent = session.Sent
            .LastOrDefault(m => m.Type == MessageTypes.GroupsEvent);

        return sent?.GetPayload<Contracts.GroupEvent>();
    }

    /// <summary>IGroupRepository fake supporting the management
    /// operations with configurable outcomes (M6-T3 push-event
    /// tests only).</summary>
    private sealed class FakeEventGroupRepository : IGroupRepository
    {
        public Dictionary<long, CreatedGroup> Groups { get; } = new();

        public Dictionary<long, List<string>> ActiveMembers { get; } = new();

        public Dictionary<long, string> UsernameById { get; } = new();

        /// <summary>When true, FindGroupByIdAsync returns null
        /// (simulating a soft-deleted group row).</summary>
        public bool GroupGone { get; set; }

        public bool ThrowOnMembers { get; set; }

        public GroupManagementOutcome NextLeaveOutcome { get; set; } =
            GroupManagementOutcome.Success;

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
                GroupGone ? null
                    : Groups.TryGetValue(conversationId, out var g) ? g : null);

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
        {
            if (ThrowOnMembers)
                throw new InvalidOperationException("boom");

            return Task.FromResult<IReadOnlyList<string>>(
                ActiveMembers.TryGetValue(conversationId, out var m)
                    ? m : []);
        }

        public Task<DateTimeOffset?> GetActiveMemberHistoryAccessFromAsync(
            long conversationId, long accountId,
            CancellationToken cancellationToken = default)
            => Task.FromResult<DateTimeOffset?>(null);

        public Task<GroupManagementOutcome> LeaveGroupAsync(
            long conversationId, long accountId,
            CancellationToken cancellationToken = default)
            => Task.FromResult(NextLeaveOutcome);

        public Task<GroupManagementOutcome> RemoveMemberAsync(
            long conversationId, long adminId, long targetId,
            CancellationToken cancellationToken = default)
            => Task.FromResult(GroupManagementOutcome.Success);

        public Task<GroupManagementOutcome> SetMemberRoleAsync(
            long conversationId, long adminId, long targetId, string newRole,
            CancellationToken cancellationToken = default)
            => Task.FromResult(GroupManagementOutcome.Success);

        
        public Task<GroupManagementOutcome> TransferAdminAsync(
            long conversationId, long callerAccountId, long successorAccountId,
            bool leaveAfterTransfer,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();



        public Task<GroupManagementOutcome> DeleteGroupAsync(
            long conversationId, long adminId,
            CancellationToken cancellationToken = default)
            => Task.FromResult(GroupManagementOutcome.Success);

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

    /// <summary>Dictionary-backed IAccountRepository fake.</summary>
    private sealed class FakeEventAccountRepository : IAccountRepository
    {
        public Dictionary<string, AccountRecord> Accounts { get; } =
            new(StringComparer.OrdinalIgnoreCase);

        public Task<bool> RegisterAsync(
            string username, string password, PasswordHasher hasher,
            CancellationToken cancellationToken = default)
            => Task.FromResult(true);

        public Task<AccountRecord?> FindByUsernameAsync(
            string username, CancellationToken cancellationToken = default)
            => Task.FromResult(
                Accounts.TryGetValue(username, out var a) ? a : null);
    }
}
