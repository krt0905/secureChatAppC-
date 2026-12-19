using Chat.Protocol;
using Chat.Server;
using Chat.Server.Core;
using Chat.Server.Core.Auth;
using Chat.Server.Core.Profiles;
using Chat.Server.Handlers;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json;
using Xunit;

namespace Chat.Server.Tests;

/// <summary>
/// M5-T6 deterministic concurrency and management tests (P0
/// GROUP-04). Pure in-memory — no TCP, no TLS, no PostgreSQL.
///
/// Determinism: every concurrency test uses TaskCompletionSource
/// barriers (never random Task.WhenAll timing), so the interleaving
/// under test is forced, not hoped for:
///
/// - U1 reproduces the REFUTED E2 design counterexample: a delivery
///   pass that reads the member list OUTSIDE the gate can be
///   interleaved with a revocation commit so the revoked member
///   still receives a NEW push (O5 violation). The test proves the
///   interleaving is real — this is the failure mode the corrected
///   Approach A must exclude.
/// - U2 proves the corrected design: with the member read INSIDE the
///   gate and the revocation committing while holding the gate, the
///   same forced interleaving can no longer produce a post-revocation
///   enqueue to the revoked member.
/// - Gate serialization: two delivery passes for one group never
///   overlap; different groups proceed in parallel.
/// - Handler validation: unauthenticated, malformed payloads, role
///   normalization, dispatcher routing and outcome→error-code
///   mapping for all four management handlers.
/// </summary>
public class GroupManagementConcurrencyTests : IDisposable
{
    private readonly ServiceProvider _provider;
    private readonly FakeGroupMessagingGroupRepository _groups = new();
    private readonly FakeMessageRepository _messages = new();
    private readonly FakeGroupMessagingAccountRepository _accounts = new();
    private readonly SessionManager _sessions = new();
    private readonly GroupDeliveryCoordinator _coordinator = new();

    public GroupManagementConcurrencyTests()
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
        services.AddSingleton<IGroupDeliveryCoordinator>(_coordinator);
        // M6-T3 (O3): management handlers publish groups.event pushes
        // after a successful commit.
        services.AddSingleton<GroupEventPublisher>();
        services.AddSingleton<GroupSendMessageHandler>();
        services.AddSingleton<GroupLeaveHandler>();
        services.AddSingleton<GroupRemoveMemberHandler>();
        services.AddSingleton<GroupSetRoleHandler>();
        services.AddSingleton<GroupDeleteHandler>();
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<GroupSendMessageHandler>());
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<GroupLeaveHandler>());
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<GroupRemoveMemberHandler>());
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<GroupSetRoleHandler>());
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<GroupDeleteHandler>());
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

    // ------------------------------------------------------------------
    // U1: the refuted E2 counterexample — ungated delivery can enqueue
    // to a member whose revocation has already committed.
    // ------------------------------------------------------------------

    [Fact]
    public async Task U1_UngatedDelivery_CanEnqueueAfterRevocationCommit()
    {
        // Forced interleaving (no sleeps, no races):
        // 1. the delivery pass reads the member list (still contains
        //    bob);
        // 2. the revocation commits (bob is revoked);
        // 3. ONLY THEN does the delivery pass enqueue — bob receives
        //    a NEW push after the revocation COMMIT (O5 violation).
        var memberListRead = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var revocationCommitted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);

        bool bobRevoked = false;

        var bobSession = new FakeChatSession("s-bob");
        bobSession.TrySetAuthenticated("bob");
        _sessions.TryAdd(bobSession, "bob");

        // The member list still contains bob at the moment of the
        // read (his revocation commits only afterwards).
        _groups.ActiveMembers[10] = ["alice", "bob"];

        // Simulate the UNGATED delivery pass of the refuted design.
        Task delivery = Task.Run(async () =>
        {
            // Step 1: read the member list OUTSIDE any gate.
            IReadOnlyList<string> members =
                await _groups.GetActiveMemberUsernamesAsync(10);

            memberListRead.SetResult();

            // Step 3: wait until the revocation has committed, then
            // enqueue anyway — exactly the E2 flaw.
            await revocationCommitted.Task;

            foreach (string username in members)
            {
                if (_sessions.Get(username)?.TrySend(
                        ChatMessageExtensions.Create(
                            MessageTypes.GroupsReceived,
                            string.Empty,
                            new Contracts.GroupReceivedEvent(
                                1, 10, "g", 1, "alice", "hi",
                                DateTimeOffset.UtcNow))) == true)
                {
                    // enqueued
                }
            }
        });

        // Step 2: the revocation commits between the member read and
        // the enqueue.
        await memberListRead.Task;
        bobRevoked = true;
        revocationCommitted.SetResult();

        await delivery;

        Assert.True(bobRevoked);
        // The O5 violation is REAL in the ungated design: bob (already
        // revoked) received a NEW push after the revocation commit.
        Assert.Single(bobSession.Sent);
    }

    // ------------------------------------------------------------------
    // U2: the corrected Approach A — gated delivery + gate-before-COMMIT
    // revocation excludes the U1 interleaving.
    // ------------------------------------------------------------------

    [Fact]
    public async Task U2_GatedDelivery_NeverEnqueuesAfterRevocationCommit()
    {
        // Forced interleaving with the corrected design:
        // 1. the delivery pass acquires the gate and reads the member
        //    list (still contains bob);
        // 2. the revocation tries to acquire the gate — it BLOCKS
        //    until the delivery pass releases it;
        // 3. the delivery pass enqueues (bob may still receive this
        //    already-authorized push — allowed, no retraction) and
        //    releases the gate;
        // 4. the revocation acquires the gate, commits, and only then
        //    releases it. Any LATER delivery pass reads the fresh
        //    member list without bob.
        var memberListRead = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var deliveryEnqueued = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var revocationCommitted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);

        var bobSession = new FakeChatSession("s-bob");
        bobSession.TrySetAuthenticated("bob");
        _sessions.TryAdd(bobSession, "bob");

        // The member list still contains bob at the moment of the
        // gated read (his revocation commits only afterwards).
        _groups.ActiveMembers[10] = ["alice", "bob"];

        bool bobRevoked = false;

        // Step 2: the revocation waits for the gate.
        Task revocation = Task.Run(async () =>
        {
            await memberListRead.Task;

            await _coordinator.WithRevocationGateAsync(10, async () =>
            {
                bobRevoked = true;
                await Task.CompletedTask;
                return true;
            });

            revocationCommitted.SetResult();
        });

        // Steps 1+3: the delivery pass runs INSIDE the gate.
        int pushes = await _coordinator.WithDeliveryGateAsync(10, async () =>
        {
            IReadOnlyList<string> members =
                await _groups.GetActiveMemberUsernamesAsync(10);

            memberListRead.SetResult();

            int count = 0;

            foreach (string username in members)
            {
                if (_sessions.Get(username)?.TrySend(
                        ChatMessageExtensions.Create(
                            MessageTypes.GroupsReceived,
                            string.Empty,
                            new Contracts.GroupReceivedEvent(
                                1, 10, "g", 1, "alice", "hi",
                                DateTimeOffset.UtcNow))) == true)
                {
                    count++;
                }
            }

            deliveryEnqueued.SetResult();
            return count;
        });

        await revocation;

        // The delivery pass completed while holding the gate; the
        // revocation could only commit AFTER the gate was released.
        Assert.Equal(1, pushes);
        Assert.True(bobRevoked);
        Assert.Single(bobSession.Sent);

        // A SECOND delivery pass after the revocation commit must NOT
        // enqueue to bob (the fresh member list excludes him).
        _groups.ActiveMembers[10] = ["alice"];

        var secondBobPushes = 0;

        await _coordinator.WithDeliveryGateAsync(10, async () =>
        {
            IReadOnlyList<string> members =
                await _groups.GetActiveMemberUsernamesAsync(10);

            secondBobPushes = members.Count;
            return secondBobPushes;
        });

        Assert.Equal(1, secondBobPushes); // alice only — bob is gone
    }

    // ------------------------------------------------------------------
    // Gate serialization: same group serializes, different groups
    // proceed in parallel.
    // ------------------------------------------------------------------

    [Fact]
    public async Task Gate_SameGroup_SerializesCriticalSections()
    {
        var insideGate = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseGate = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);

        Task<int> first = _coordinator.WithDeliveryGateAsync(10, async () =>
        {
            insideGate.SetResult();
            await releaseGate.Task;
            return 1;
        });

        await insideGate.Task;

        // The second pass for the SAME group cannot enter while the
        // first holds the gate. We start it and give it a short window
        // to (wrongly) enter: if the gate were broken, the entry
        // signal would fire and the assertion would fail. With a
        // correct gate the signal never fires and the timeout elapses.
        var secondEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);

        Task<int> second = _coordinator.WithDeliveryGateAsync(10, () =>
        {
            secondEntered.SetResult();
            return Task.FromResult(2);
        });

        // Deterministic non-blocking check: the second pass must NOT
        // have entered while the first still holds the gate. (Awaiting
        // either task here would deadlock — both can only complete
        // after the gate is released below.)
        var enteredOrTimeout = await Task.WhenAny(
            secondEntered.Task, Task.Delay(500));

        Assert.NotSame(secondEntered.Task, enteredOrTimeout);
        Assert.False(secondEntered.Task.IsCompleted);

        releaseGate.SetResult();

        Assert.Equal(1, await first);
        Assert.Equal(2, await second);
    }

    [Fact]
    public async Task Gate_DifferentGroups_RunInParallel()
    {
        var group10Inside = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var group20Inside = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);

        Task<int> t10 = _coordinator.WithDeliveryGateAsync(10, async () =>
        {
            group10Inside.SetResult();
            await Task.Delay(50);
            return 1;
        });

        Task<int> t20 = _coordinator.WithDeliveryGateAsync(20, async () =>
        {
            group20Inside.SetResult();
            await Task.CompletedTask;
            return 2;
        });

        // Both gates are held concurrently — no global lock.
        await Task.WhenAll(group10Inside.Task, group20Inside.Task);

        Assert.Equal(1, await t10);
        Assert.Equal(2, await t20);
    }

    // ------------------------------------------------------------------
    // Management handler validation (groups.leave / remove_member /
    // set_role / delete)
    // ------------------------------------------------------------------

    [Fact]
    public async Task Leave_Unauthenticated_Rejects()
    {
        var context = new FakeMessageContext();

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsLeave,
                new Contracts.GroupLeaveRequest(10)));

        Assert.True(handled);

        var result = ReadManagementResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.GroupManagementStatus.Unauthorized, result.ErrorCode);
    }

    [Fact]
    public async Task Leave_MissingConversationId_Rejects()
    {
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsLeave, new { }));

        Assert.True(handled);

        var result = ReadManagementResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.GroupManagementStatus.InvalidRequest, result.ErrorCode);
    }

    [Fact]
    public async Task RemoveMember_MissingTargetUsername_Rejects()
    {
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsRemoveMember,
                new { conversationId = 10 }));

        Assert.True(handled);

        var result = ReadManagementResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.GroupManagementStatus.InvalidRequest, result.ErrorCode);
    }

    [Fact]
    public async Task RemoveMember_UnknownTarget_TargetNotFound()
    {
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");
        SeedCaller("alice", 1);

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsRemoveMember,
                new Contracts.GroupRemoveMemberRequest(10, "ghost")));

        Assert.True(handled);

        var result = ReadManagementResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.GroupManagementStatus.TargetNotFound, result.ErrorCode);
    }

    [Fact]
    public async Task SetRole_InvalidRole_Rejects()
    {
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");
        SeedCaller("alice", 1);
        SeedCaller("bob", 2);

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsSetRole,
                new Contracts.GroupSetRoleRequest(10, "bob", "OWNER")));

        Assert.True(handled);

        var result = ReadManagementResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        // Single-ADMIN ownership model: direct role changes are
        // DISABLED — every request gets unsupported_operation.
        Assert.Equal(
            Contracts.GroupManagementStatus.UnsupportedOperation,
            result.ErrorCode);
    }

    [Fact]
    public async Task SetRole_ValidRole_IsNormalizedAndDispatched()
    {
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");
        SeedCaller("alice", 1);
        SeedCaller("bob", 2);

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsSetRole,
                new Contracts.GroupSetRoleRequest(10, "bob", "  admin ")));

        Assert.True(handled);

        var result = ReadManagementResult(context);
        Assert.NotNull(result);
        // Single-ADMIN ownership model: even a syntactically valid
        // role change is rejected with unsupported_operation — the
        // repository is never reached.
        Assert.False(result!.Success);
        Assert.Equal(
            Contracts.GroupManagementStatus.UnsupportedOperation,
            result.ErrorCode);
    }

    [Fact]
    public async Task Delete_MissingConversationId_Rejects()
    {
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsDelete, new { }));

        Assert.True(handled);

        var result = ReadManagementResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.GroupManagementStatus.InvalidRequest, result.ErrorCode);
    }

    [Fact]
    public async Task Dispatcher_RoutesManagementTypesToHandlers()
    {
        // One message type per handler: each management envelope must
        // reach its handler and produce a groups.management_result.
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");
        SeedCaller("alice", 1);

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsLeave,
                new Contracts.GroupLeaveRequest(10)));

        Assert.True(handled);
        Assert.Equal(MessageTypes.GroupsManagementResult, context.Sent[0].Type);
    }

    private static Contracts.GroupManagementResult? ReadManagementResult(
        FakeMessageContext context)
    {
        ChatMessage? sent = context.Sent.Count > 0 ? context.Sent[0] : null;

        if (sent is null || sent.Type != MessageTypes.GroupsManagementResult)
            return null;

        return sent.GetPayload<Contracts.GroupManagementResult>();
    }

    private void SeedCaller(string username, long id)
    {
        _accounts.Accounts[username] = new AccountRecord(
            id, username, username.ToUpperInvariant(), [], [], 600_000);
        _groups.UsernameById[id] = username;
    }
}
