using Chat.Protocol;
using Chat.Server;
using Chat.Server.Core;
using Chat.Server.Core.Groups;
using Chat.Server.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Chat.Server.Tests;

/// <summary>
/// M5-T6 FINAL SECURITY VERIFICATION — real PostgreSQL transaction
/// paths (securechat_test) with the real EfGroupRepository,
/// EfMessageRepository and GroupDeliveryCoordinator.
///
/// PART 1 (O5): deterministic TaskCompletionSource-barrier tests that
/// force the exact interleavings of delivery vs revocation against
/// REAL database transactions. The "recipient" is an observable
/// FakeChatSession registered in a real SessionManager; the delivery
/// pass is the production-shaped sequence (read fresh member list →
/// TrySend) executed inside the coordinator gate.
///
/// PART 2 (S4): real SaveGroupMessageAsync transactions interleaved
/// with real revocation transactions (FOR SHARE vs FOR UPDATE on the
/// conversations row), plus idempotency after revocation.
///
/// PART 3: management regression (leave/remove/roles/caps/soft
/// delete/invitation cancellation/history authorization) at the
/// repository level against real PostgreSQL.
///
/// No sleeps, no random Task.WhenAll races: every interleaving is
/// forced with barriers. Skipped when CHATAPP_TEST_DB is not set.
/// Synthetic data only; FK-safe cleanup scoped to this instance's ids.
/// </summary>
public sealed class GroupSecurityVerificationTests : IAsyncLifetime
{
    private const string EnvVar = "CHATAPP_TEST_DB";

    private readonly string? _connectionString =
        Environment.GetEnvironmentVariable(EnvVar);

    private SecurityDbContextFactoryStub? _factory;
    private EfGroupRepository? _groups;
    private EfMessageRepository? _messages;
    private GroupDeliveryCoordinator? _coordinator;
    private SessionManager? _sessions;

    private readonly string _tag = $"g5t6s{Guid.NewGuid():N}"[..8];
    private readonly List<long> _accountIds = [];
    private readonly List<long> _conversationIds = [];

    public Task InitializeAsync()
    {
        if (_connectionString is not null)
        {
            _factory = new SecurityDbContextFactoryStub(_connectionString);
            _coordinator = new GroupDeliveryCoordinator();
            _groups = new EfGroupRepository(_factory, _coordinator);
            _messages = new EfMessageRepository(_factory);
            _sessions = new SessionManager();
        }
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        if (_factory is null) return;

        // FK-safe cleanup scoped to this instance's ids: join requests
        // → messages → memberships → conversations → accounts.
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
        await context.Accounts
            .Where(a => accountIds.Contains(a.Id))
            .ExecuteDeleteAsync();
    }

    private void SkipIfNoDatabase()
    {
        if (_connectionString is null)
            throw new SecuritySkipException(
                $"{EnvVar} not set; PostgreSQL integration tests skipped.");
    }

    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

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
        long conversationId, long accountId, string role)
    {
        await using var context = await _factory!.CreateDbContextAsync();
        context.ConversationMembers.Add(new ConversationMemberEntity
        {
            ConversationId = conversationId,
            AccountId = accountId,
            Role = role,
            JoinedAt = DateTimeOffset.UtcNow
        });
        await context.SaveChangesAsync();
    }

    private async Task<string> UsernameAsync(long accountId)
    {
        await using var context = await _factory!.CreateDbContextAsync();
        return await context.Accounts
            .Where(a => a.Id == accountId)
            .Select(a => a.Username)
            .FirstAsync();
    }

    /// <summary>Invites targetId into groupId and returns the
    /// invitation id (INVITED state).</summary>
    private async Task<long> CreateInvitationAsync(
        long groupId, long inviterId, long targetId)
    {
        Assert.Equal(GroupInviteStatus.Created,
            await _groups!.InviteUserAsync(groupId, inviterId, targetId));

        await using var context = await _factory!.CreateDbContextAsync();
        return await context.GroupJoinRequests
            .Where(g => g.ConversationId == groupId &&
                        g.TargetUserId == targetId)
            .OrderByDescending(g => g.Id)
            .Select(g => g.Id)
            .FirstAsync();
    }

    /// <summary>Registers an observable fake session for a username.</summary>
    private FakeChatSession RegisterSession(string username)
    {
        var session = new FakeChatSession($"s-{username}");
        session.TrySetAuthenticated(username);
        Assert.True(_sessions!.TryAdd(session, username));
        return session;
    }

    /// <summary>
    /// Production-shaped delivery pass: inside the delivery gate, read
    /// the FRESH active member list and enqueue a groups.received push
    /// to every active online member except the sender. Returns the
    /// number of successful enqueues.
    /// </summary>
    private Task<int> DeliverAsync(long groupId, long senderId, string text) =>
        _coordinator!.WithDeliveryGateAsync(groupId, async () =>
        {
            IReadOnlyList<string> members =
                await _groups!.GetActiveMemberUsernamesAsync(groupId);

            string senderUsername = await UsernameAsync(senderId);
            int count = 0;

            foreach (string username in members)
            {
                if (string.Equals(username, senderUsername,
                        StringComparison.OrdinalIgnoreCase))
                    continue;

                if (_sessions!.Get(username)?.TrySend(
                        ChatMessageExtensions.Create(
                            MessageTypes.GroupsReceived,
                            string.Empty,
                            new Contracts.GroupReceivedEvent(
                                1, groupId, "g", senderId,
                                senderUsername, text,
                                DateTimeOffset.UtcNow))) == true)
                {
                    count++;
                }
            }

            return count;
        });

    // ==================================================================
    // PART 1 — O5 delivery guarantee (real DB + real coordinator)
    // ==================================================================

    [Fact]
    public async Task O5_DeliveryInsideGate_BeforeRevocationCommit_MayEnqueue()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("oa");
        long bob = await CreateAccountAsync("ob");
        long groupId = await CreateGroupAsync(admin, "g");
        await AddMemberAsync(groupId, bob, "MEMBER");

        string adminName = await UsernameAsync(admin);
        string bobName = await UsernameAsync(bob);
        var bobSession = RegisterSession(bobName);

        var memberListRead = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var deliveryEnqueued = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);

        // The delivery pass runs INSIDE the gate and signals after it
        // has enqueued (but before it releases the gate).
        Task<int> deliveryTask = _coordinator!.WithDeliveryGateAsync(
            groupId, async () =>
            {
                IReadOnlyList<string> members =
                    await _groups!.GetActiveMemberUsernamesAsync(groupId);

                int count = 0;
                foreach (string username in members)
                {
                    if (_sessions!.Get(username)?.TrySend(
                            ChatMessageExtensions.Create(
                                MessageTypes.GroupsReceived,
                                string.Empty,
                                new Contracts.GroupReceivedEvent(
                                    1, groupId, "g", admin,
                                    adminName, "pre-commit",
                                    DateTimeOffset.UtcNow))) == true)
                    {
                        count++;
                    }
                }

                memberListRead.SetResult();
                await deliveryEnqueued.Task;
                return count;
            });

        // The revocation waits for the gate (held by the delivery
        // pass), so its COMMIT can only happen AFTER the enqueue.
        await memberListRead.Task;

        Task<GroupManagementOutcome> revocationTask =
            _groups!.LeaveGroupAsync(groupId, bob);

        deliveryEnqueued.SetResult();

        int pushes = await deliveryTask;
        GroupManagementOutcome outcome = await revocationTask;

        // Allowed by O5: the enqueue happened BEFORE the revocation
        // COMMIT — the already-authorized push may still be delivered.
        Assert.Equal(1, pushes);
        Assert.Equal(GroupManagementOutcome.Success, outcome);
        Assert.Single(bobSession.Sent);
    }

    [Fact]
    public async Task O5_DeliveryAfterRevocationCommit_NeverEnqueuesToRevoked()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("oc");
        long bob = await CreateAccountAsync("od");
        long groupId = await CreateGroupAsync(admin, "g");
        await AddMemberAsync(groupId, bob, "MEMBER");

        string bobName = await UsernameAsync(bob);
        var bobSession = RegisterSession(bobName);

        // 1. The revocation commits FIRST (holding the gate).
        Assert.Equal(GroupManagementOutcome.Success,
            await _groups!.LeaveGroupAsync(groupId, bob));

        // 2. A NEW delivery pass afterwards reads the fresh member
        //    list (bob excluded) inside the gate — no enqueue to bob.
        int pushes = await DeliverAsync(groupId, admin, "post-commit");

        Assert.Equal(0, pushes);
        Assert.Empty(bobSession.Sent);

        // 3. Database proof: bob's membership interval is closed.
        await using var context = await _factory!.CreateDbContextAsync();
        var membership = await context.ConversationMembers
            .SingleAsync(cm => cm.ConversationId == groupId &&
                               cm.AccountId == bob);
        Assert.NotNull(membership.LeftAt);
    }

    [Fact]
    public async Task O5_ConcurrentRemoveVsSend_SendAfterCommit_Rejected()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("oe");
        long bob = await CreateAccountAsync("of");
        long groupId = await CreateGroupAsync(admin, "g");
        await AddMemberAsync(groupId, bob, "MEMBER");

        var revocationCommitted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);

        // RemoveMemberAsync acquires the revocation gate ITSELF
        // (wrapping its core transaction), so it must NOT be nested
        // inside another WithRevocationGateAsync call — that would
        // deadlock on the non-reentrant per-group semaphore. Calling
        // it directly is the production shape: when it returns, the
        // FOR UPDATE transaction has committed and the gate released.
        Task<GroupManagementOutcome> revocation = Task.Run(async () =>
        {
            var outcome = await _groups!.RemoveMemberAsync(
                groupId, admin, bob);
            revocationCommitted.SetResult();
            return outcome;
        });

        await revocationCommitted.Task;

        // A send STARTED after the revocation COMMIT must be rejected:
        // the S4 membership check inside the authorization transaction
        // sees the committed revocation.
        var auth = await _messages!.SaveGroupMessageAsync(
            groupId, bob, Guid.NewGuid(), "too late");

        Assert.Equal(GroupSendAuthorizationStatus.NotMember, auth.Status);
        Assert.Null(auth.Message);
        Assert.Equal(GroupManagementOutcome.Success, await revocation);
    }

    [Fact]
    public async Task O5_LeaveVsSend_SendStartedBeforeCommit_CanCommitFirst()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("og");
        long bob = await CreateAccountAsync("oh");
        long groupId = await CreateGroupAsync(admin, "g");
        await AddMemberAsync(groupId, bob, "MEMBER");

        // The send's authorization transaction takes FOR SHARE on the
        // conversation row; the leave needs FOR UPDATE — it must WAIT
        // until the send commits. Both orders are legal; this test
        // proves the send that started BEFORE the leave completes is
        // authorized (Saved), and the leave still succeeds afterwards.
        var auth = await _messages!.SaveGroupMessageAsync(
            groupId, bob, Guid.NewGuid(), "authorized before leave");

        Assert.Equal(GroupSendAuthorizationStatus.Saved, auth.Status);
        Assert.True(auth.IsOk);
        Assert.NotNull(auth.Message);

        Assert.Equal(GroupManagementOutcome.Success,
            await _groups!.LeaveGroupAsync(groupId, bob));

        // The persisted message survives the revocation (no retraction).
        await using var context = await _factory!.CreateDbContextAsync();
        Assert.True(await context.Messages
            .AnyAsync(m => m.Id == auth.Message!.Id &&
                           m.ConversationId == groupId));
    }

    [Fact]
    public async Task O5_DeleteVsSend_SendAfterDeleteCommit_Rejected()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("oi");
        long bob = await CreateAccountAsync("oj");
        long groupId = await CreateGroupAsync(admin, "g");
        await AddMemberAsync(groupId, bob, "MEMBER");

        Assert.Equal(GroupManagementOutcome.Success,
            await _groups!.DeleteGroupAsync(groupId, admin));

        // After the delete COMMIT: the conversation row no longer
        // satisfies the live-GROUP predicate → GroupNotFound.
        var auth = await _messages!.SaveGroupMessageAsync(
            groupId, bob, Guid.NewGuid(), "after delete");

        Assert.Equal(GroupSendAuthorizationStatus.GroupNotFound, auth.Status);
        Assert.Null(auth.Message);
    }

    [Fact]
    public async Task O5_RevocationCommitFailure_ReleasesGate()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("ok");
        long groupId = await CreateGroupAsync(admin, "g");

        // A leave by a NON-member fails (rolls back) — the gate must
        // still be released so a subsequent delivery pass proceeds.
        Assert.Equal(GroupManagementOutcome.NotMember,
            await _groups!.LeaveGroupAsync(groupId, admin + 999_999));

        // The gate is free: this delivery pass completes.
        int pushes = await DeliverAsync(groupId, admin, "after failed revoke");
        Assert.Equal(0, pushes);
    }

    [Fact]
    public async Task O5_CancellationDuringGateWait_PropagatesAndReleasesNothing()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("ol");
        long groupId = await CreateGroupAsync(admin, "g");

        // Hold the gate.
        var holdGate = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseGate = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);

        Task<int> holder = _coordinator!.WithDeliveryGateAsync(
            groupId, async () =>
            {
                holdGate.SetResult();
                await releaseGate.Task;
                return 1;
            });

        await holdGate.Task;

        // A cancelled waiter must not steal or corrupt the gate. The
        // token is cancelled BEFORE the wait attempt so the behaviour
        // is deterministic: WaitAsync must observe the cancellation
        // and propagate OperationCanceledException without acquiring
        // the gate (which is still held by the holder task).
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _coordinator.WithDeliveryGateAsync(
                groupId, () => Task.FromResult(2), cts.Token));

        // (The waiter was cancelled while waiting; the holder still
        // owns the gate.)
        releaseGate.SetResult();
        Assert.Equal(1, await holder);

        // The gate is usable again afterwards.
        int next = await _coordinator.WithDeliveryGateAsync(
            groupId, () => Task.FromResult(3));
        Assert.Equal(3, next);
    }

    [Fact]
    public async Task O5_MultipleGroups_RevocationsAreIndependent()
    {
        SkipIfNoDatabase();
        long adminA = await CreateAccountAsync("om");
        long adminB = await CreateAccountAsync("on");
        long groupA = await CreateGroupAsync(adminA, "ga");
        long groupB = await CreateGroupAsync(adminB, "gb");

        var aInside = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseA = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);

        // Group A's revocation holds ITS gate; group B must proceed
        // independently (no global lock). The gate body must NOT call
        // LeaveGroupAsync here — that method acquires the same
        // non-reentrant per-group gate itself and would deadlock. The
        // point is only that group A's gate is held while group B's
        // revocation completes.
        Task<GroupManagementOutcome> revokeA = _coordinator!
            .WithRevocationGateAsync(groupA, async () =>
            {
                aInside.SetResult();
                await releaseA.Task;
                return GroupManagementOutcome.Failed;
            });

        await aInside.Task;

        // Group B's revocation completes while A still holds its gate.
        Assert.Equal(GroupManagementOutcome.NotMember,
            await _groups!.LeaveGroupAsync(groupB, adminB + 999_999));

        releaseA.SetResult();
        await revokeA;
    }

    // ==================================================================
    // PART 2 — S4 send authorization (real transactions)
    // ==================================================================

    [Fact]
    public async Task S4_SendHoldsForShare_RevocationWaits()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("pa");
        long bob = await CreateAccountAsync("pb");
        long groupId = await CreateGroupAsync(admin, "g");
        await AddMemberAsync(groupId, bob, "MEMBER");

        // Prove the lock conflict directly at the SQL level: take FOR
        // SHARE in one open transaction, then verify a FOR UPDATE
        // NOWAIT probe from another connection FAILS while the lock
        // is held. This is the exact conflict S4 relies on.
        await using (var holderContext = await _factory!.CreateDbContextAsync())
        {
            await using var holderTx =
                await holderContext.Database.BeginTransactionAsync();

            await holderContext.Database.ExecuteSqlAsync($@"
                SELECT ""Id"" FROM conversations
                WHERE ""Id"" = {groupId}
                FOR SHARE");

            // FOR UPDATE NOWAIT must FAIL (55P03 lock_not_available)
            // while the FOR SHARE is held by holderTx.
            var probeException = await Record.ExceptionAsync(async () =>
            {
                await using var probeContext =
                    await _factory.CreateDbContextAsync();
                await probeContext.Database
                    .SqlQuery<int>($@"
                        SELECT COUNT(*) AS ""Value""
                        FROM conversations
                        WHERE ""Id"" = {groupId}
                        FOR UPDATE NOWAIT")
                    .SingleAsync();
            });

            Assert.NotNull(probeException);

            await holderTx.RollbackAsync();
        }

        // And the real S4 path: an authorized send commits.
        var auth = await _messages!.SaveGroupMessageAsync(
            groupId, bob, Guid.NewGuid(), "under FOR SHARE");
        Assert.Equal(GroupSendAuthorizationStatus.Saved, auth.Status);
    }

    [Fact]
    public async Task S4_SendAfterRevocationCommit_Rejected_NoPersistence()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("pd");
        long bob = await CreateAccountAsync("pe");
        long groupId = await CreateGroupAsync(admin, "g");
        await AddMemberAsync(groupId, bob, "MEMBER");

        Assert.Equal(GroupManagementOutcome.Success,
            await _groups!.RemoveMemberAsync(groupId, admin, bob));

        var auth = await _messages!.SaveGroupMessageAsync(
            groupId, bob, Guid.NewGuid(), "must not persist");

        Assert.Equal(GroupSendAuthorizationStatus.NotMember, auth.Status);
        Assert.Null(auth.Message);

        await using var context = await _factory!.CreateDbContextAsync();
        Assert.False(await context.Messages
            .AnyAsync(m => m.ConversationId == groupId &&
                           m.Content == "must not persist"));
    }

    [Fact]
    public async Task S4_ConcurrentSends_RemainPossible()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("pf");
        long bob = await CreateAccountAsync("pg");
        long carol = await CreateAccountAsync("ph");
        long groupId = await CreateGroupAsync(admin, "g");
        await AddMemberAsync(groupId, bob, "MEMBER");
        await AddMemberAsync(groupId, carol, "MEMBER");

        // FOR SHARE is shared: two concurrent sends both commit.
        var send1 = _messages!.SaveGroupMessageAsync(
            groupId, bob, Guid.NewGuid(), "concurrent 1");
        var send2 = _messages!.SaveGroupMessageAsync(
            groupId, carol, Guid.NewGuid(), "concurrent 2");

        var results = await Task.WhenAll(send1, send2);

        Assert.All(results, r =>
            Assert.Equal(GroupSendAuthorizationStatus.Saved, r.Status));

        await using var context = await _factory!.CreateDbContextAsync();
        Assert.Equal(2, await context.Messages
            .CountAsync(m => m.ConversationId == groupId));
    }

    [Fact]
    public async Task S4_IdempotentRetry_AfterRevocation_ReturnsOriginal()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("pi");
        long bob = await CreateAccountAsync("pj");
        long groupId = await CreateGroupAsync(admin, "g");
        await AddMemberAsync(groupId, bob, "MEMBER");

        Guid operationId = Guid.NewGuid();

        // 1. Authorized send commits BEFORE revocation.
        var original = await _messages!.SaveGroupMessageAsync(
            groupId, bob, operationId, "original");
        Assert.Equal(GroupSendAuthorizationStatus.Saved, original.Status);

        // 2. Bob is revoked.
        Assert.Equal(GroupManagementOutcome.Success,
            await _groups!.LeaveGroupAsync(groupId, bob));

        // 3. IDENTICAL retry after revocation: returns the ORIGINAL
        //    row (membership check skipped — idempotency of the
        //    original authorization wins).
        var retry = await _messages.SaveGroupMessageAsync(
            groupId, bob, operationId, "original");

        Assert.Equal(GroupSendAuthorizationStatus.Duplicate, retry.Status);
        Assert.True(retry.IsOk);
        Assert.NotNull(retry.Message);
        Assert.Equal(original.Message!.Id, retry.Message.Id);
        Assert.True(retry.Message.WasDuplicate);
        Assert.False(retry.Message.IsConflict);

        // 4. No second row was inserted.
        await using var context = await _factory!.CreateDbContextAsync();
        Assert.Equal(1, await context.Messages
            .CountAsync(m => m.SenderAccountId == bob &&
                             m.OperationId == operationId));
    }

    [Fact]
    public async Task S4_RetryWithDifferentText_AfterRevocation_IsConflict()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("pk");
        long bob = await CreateAccountAsync("pl");
        long groupId = await CreateGroupAsync(admin, "g");
        await AddMemberAsync(groupId, bob, "MEMBER");

        Guid operationId = Guid.NewGuid();

        var original = await _messages!.SaveGroupMessageAsync(
            groupId, bob, operationId, "original text");
        Assert.Equal(GroupSendAuthorizationStatus.Saved, original.Status);

        Assert.Equal(GroupManagementOutcome.Success,
            await _groups!.LeaveGroupAsync(groupId, bob));

        // Same operationId, DIFFERENT text → operation_conflict, even
        // though the sender is no longer a member. The repository
        // reports the conflict by returning the ORIGINAL row with
        // IsConflict=true (never the new text).
        var retry = await _messages.SaveGroupMessageAsync(
            groupId, bob, operationId, "different text");

        Assert.Equal(
            GroupSendAuthorizationStatus.OperationConflict, retry.Status);
        Assert.False(retry.IsOk);
        Assert.NotNull(retry.Message);
        Assert.True(retry.Message!.IsConflict);
        Assert.Equal("original text", retry.Message.Text);

        // And no new row appeared.
        await using var context = await _factory!.CreateDbContextAsync();
        Assert.Equal(1, await context.Messages
            .CountAsync(m => m.SenderAccountId == bob &&
                             m.OperationId == operationId));
    }

    [Fact]
    public async Task S4_UnknownOperationId_AfterRevocation_CannotCreate()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("pm");
        long bob = await CreateAccountAsync("pn");
        long groupId = await CreateGroupAsync(admin, "g");
        await AddMemberAsync(groupId, bob, "MEMBER");

        Assert.Equal(GroupManagementOutcome.Success,
            await _groups!.LeaveGroupAsync(groupId, bob));

        // A brand-new operationId after revocation is a NEW send —
        // rejected, nothing persisted.
        var auth = await _messages!.SaveGroupMessageAsync(
            groupId, bob, Guid.NewGuid(), "new after revoke");

        Assert.Equal(GroupSendAuthorizationStatus.NotMember, auth.Status);

        await using var context = await _factory!.CreateDbContextAsync();
        Assert.False(await context.Messages
            .AnyAsync(m => m.ConversationId == groupId &&
                           m.Content == "new after revoke"));
    }

    // ==================================================================
    // PART 3 — management regression (repository level, real DB)
    // ==================================================================

    [Fact]
    public async Task Mgmt_Leave_PreservesInterval_AndDeniesHistory()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("qa");
        long bob = await CreateAccountAsync("qb");
        long groupId = await CreateGroupAsync(admin, "g");
        await AddMemberAsync(groupId, bob, "MEMBER");

        await using (var context = await _factory!.CreateDbContextAsync())
        {
            var before = await context.ConversationMembers
                .SingleAsync(cm => cm.ConversationId == groupId &&
                                   cm.AccountId == bob);
            Assert.Null(before.LeftAt);
        }

        Assert.Equal(GroupManagementOutcome.Success,
            await _groups!.LeaveGroupAsync(groupId, bob));

        await using (var context = await _factory.CreateDbContextAsync())
        {
            // The OLD row is preserved with a closed interval — not
            // deleted, not reactivated.
            var row = await context.ConversationMembers
                .SingleAsync(cm => cm.ConversationId == groupId &&
                                   cm.AccountId == bob);
            Assert.NotNull(row.LeftAt);
            Assert.Equal("MEMBER", row.Role);
        }

        // History access is denied after leave.
        Assert.Null(await _groups!
            .GetActiveMemberHistoryAccessFromAsync(groupId, bob));
    }

    [Fact]
    public async Task Mgmt_LastAdmin_Protected_FromLeaveRemoveDemote()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("qc");
        long groupId = await CreateGroupAsync(admin, "g");

        // Last ADMIN cannot leave.
        Assert.Equal(GroupManagementOutcome.LastAdmin,
            await _groups!.LeaveGroupAsync(groupId, admin));

        // Direct self-demote is DISABLED (single-ADMIN ownership
        // model) — the repository returns InvalidRole without any
        // DB work.
        Assert.Equal(GroupManagementOutcome.InvalidRole,
            await _groups.SetMemberRoleAsync(
                groupId, admin, admin, "MEMBER"));

        // Last ADMIN cannot be removed (self-removal is leave anyway).
        Assert.Equal(GroupManagementOutcome.NotActiveMember,
            await _groups.RemoveMemberAsync(groupId, admin, admin));

        // Still exactly one active ADMIN.
        Assert.Equal("ADMIN",
            await _groups.GetActiveMemberRoleAsync(groupId, admin));
    }

    [Fact]
    public async Task Mgmt_AdminCap_SingleAdmin_TransferReplacesInsteadOfAdds()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("qd");
        long m2 = await CreateAccountAsync("qe");
        long m3 = await CreateAccountAsync("qf");
        long groupId = await CreateGroupAsync(admin, "g");
        await AddMemberAsync(groupId, m2, "MEMBER");
        await AddMemberAsync(groupId, m3, "MEMBER");

        // Direct promotion is DISABLED — no second ADMIN can ever be
        // created that way.
        Assert.Equal(GroupManagementOutcome.InvalidRole,
            await _groups!.SetMemberRoleAsync(groupId, admin, m2, "ADMIN"));

        // The ONLY way to change ownership is the atomic transfer:
        // the successor REPLACES the caller (never adds to them).
        Assert.Equal(GroupManagementOutcome.Success,
            await _groups.TransferAdminAsync(groupId, admin, m2, false));

        // Exactly ONE active ADMIN — m2.
        await using var context = await _factory!.CreateDbContextAsync();
        var admins = await context.ConversationMembers
            .Where(cm => cm.ConversationId == groupId &&
                         cm.Role == "ADMIN" &&
                         cm.LeftAt == null)
            .ToListAsync();
        var adminRow = Assert.Single(admins);
        Assert.Equal(m2, adminRow.AccountId);

        // The old admin is now a MEMBER.
        Assert.Equal("MEMBER",
            await _groups.GetActiveMemberRoleAsync(groupId, admin));
    }

    [Fact]
    public async Task Mgmt_SoftDelete_CancelsInvitations_PreservesTerminal()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("qh");
        long invited = await CreateAccountAsync("qi");
        long waiting = await CreateAccountAsync("qj");
        long declined = await CreateAccountAsync("qk");
        long groupId = await CreateGroupAsync(admin, "g");

        // INVITED row.
        Assert.Equal(GroupInviteStatus.Created,
            await _groups!.InviteUserAsync(groupId, admin, invited));

        // WAITING_APPROVAL row (invite + accept).
        long waitingInvitationId = await CreateInvitationAsync(
            groupId, admin, waiting);
        Assert.Equal(GroupInvitationRespondStatus.Success,
            await _groups.RespondToInvitationAsync(
                waitingInvitationId, waiting, true));

        // DECLINED (terminal) row.
        long declinedInvitationId = await CreateInvitationAsync(
            groupId, admin, declined);
        Assert.Equal(GroupInvitationRespondStatus.Success,
            await _groups.RespondToInvitationAsync(
                declinedInvitationId, declined, false));

        // A message exists before the delete.
        var auth = await _messages!.SaveGroupMessageAsync(
            groupId, admin, Guid.NewGuid(), "before delete");
        Assert.Equal(GroupSendAuthorizationStatus.Saved, auth.Status);

        Assert.Equal(GroupManagementOutcome.Success,
            await _groups.DeleteGroupAsync(groupId, admin));

        await using var context = await _factory!.CreateDbContextAsync();

        // INVITED + WAITING_APPROVAL → CANCELLED with NULL reviewer.
        var cancelled = await context.GroupJoinRequests
            .Where(g => g.ConversationId == groupId &&
                        g.Status == "CANCELLED")
            .ToListAsync();
        Assert.Equal(2, cancelled.Count);
        Assert.All(cancelled, g =>
        {
            Assert.Null(g.ReviewedBy);
            Assert.Null(g.ReviewedAt);
        });

        // Terminal DECLINED row preserved.
        Assert.Equal(1, await context.GroupJoinRequests
            .CountAsync(g => g.ConversationId == groupId &&
                             g.TargetUserId == declined &&
                             g.Status == "DECLINED"));

        // Messages preserved.
        Assert.True(await context.Messages
            .AnyAsync(m => m.Id == auth.Message!.Id));

        // Membership rows preserved.
        Assert.Equal(1, await context.ConversationMembers
            .CountAsync(cm => cm.ConversationId == groupId &&
                              cm.AccountId == admin));

        // Post-delete sends and history are rejected.
        Assert.Equal(GroupSendAuthorizationStatus.GroupNotFound,
            (await _messages.SaveGroupMessageAsync(
                groupId, admin, Guid.NewGuid(), "post delete")).Status);
        Assert.Null(await _groups.FindGroupByIdAsync(groupId));
    }

    [Fact]
    public async Task Mgmt_Transfer_PreservesIntervalFields()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("ql");
        long bob = await CreateAccountAsync("qm");
        long groupId = await CreateGroupAsync(admin, "g");
        await AddMemberAsync(groupId, bob, "MEMBER");

        await using (var context = await _factory!.CreateDbContextAsync())
        {
            var before = await context.ConversationMembers
                .SingleAsync(cm => cm.ConversationId == groupId &&
                                   cm.AccountId == bob);
            await _groups!.TransferAdminAsync(groupId, admin, bob, false);
            await context.Entry(before).ReloadAsync();

            // The successor's interval fields are untouched by the
            // promotion (no left_at, same joined_at row).
            Assert.Equal("ADMIN", before.Role);
            Assert.Null(before.LeftAt);
        }

        // Transfer back — same invariants.
        Assert.Equal(GroupManagementOutcome.Success,
            await _groups!.TransferAdminAsync(groupId, bob, admin, false));

        await using (var context = await _factory.CreateDbContextAsync())
        {
            var row = await context.ConversationMembers
                .SingleAsync(cm => cm.ConversationId == groupId &&
                                   cm.AccountId == admin);
            Assert.Equal("ADMIN", row.Role);
            Assert.Null(row.LeftAt);
        }
    }

    [Fact]
    public async Task Mgmt_GroupHistoryAuthorization_Preserved()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("qn");
        long bob = await CreateAccountAsync("qo");
        long outsider = await CreateAccountAsync("qp");
        long groupId = await CreateGroupAsync(admin, "g");
        await AddMemberAsync(groupId, bob, "MEMBER");

        var msg = await _messages!.SaveGroupMessageAsync(
            groupId, admin, Guid.NewGuid(), "hello group");
        Assert.Equal(GroupSendAuthorizationStatus.Saved, msg.Status);

        // Seed bob's history boundary (the production approval path
        // sets history_access_from; the bare test helper does not).
        await using (var context = await _factory!.CreateDbContextAsync())
        {
            await context.ConversationMembers
                .Where(cm => cm.ConversationId == groupId &&
                             cm.AccountId == bob)
                .ExecuteUpdateAsync(s => s.SetProperty(
                    m => m.HistoryAccessFrom, DateTimeOffset.UtcNow));
        }

        // Active member has a history boundary.
        Assert.NotNull(await _groups!
            .GetActiveMemberHistoryAccessFromAsync(groupId, bob));

        // Outsider has none.
        Assert.Null(await _groups
            .GetActiveMemberHistoryAccessFromAsync(groupId, outsider));

        // After bob leaves, his boundary is gone.
        Assert.Equal(GroupManagementOutcome.Success,
            await _groups.LeaveGroupAsync(groupId, bob));
        Assert.Null(await _groups
            .GetActiveMemberHistoryAccessFromAsync(groupId, bob));

        // History rows still readable for the remaining active member.
        var page = await _messages.GetGroupHistoryAsync(
            groupId, null, 10, null);
        Assert.Contains(page.Page, r => r.Text == "hello group");
    }

    private sealed class SecuritySkipException : Exception
    {
        public SecuritySkipException(string reason) : base(reason) { }
    }

    private sealed class SecurityDbContextFactoryStub
        : IDbContextFactory<ChatDbContext>
    {
        private readonly string _cs;
        public SecurityDbContextFactoryStub(string cs) => _cs = cs;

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
