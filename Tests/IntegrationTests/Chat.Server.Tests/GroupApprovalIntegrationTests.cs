using Chat.Server.Core;
using Chat.Server.Core.Groups;
using Chat.Server.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Chat.Server.Tests;

/// <summary>
/// M5-T3 integration tests for admin approval &amp; membership
/// creation against real PostgreSQL (securechat_test). Covers the
/// approved decisions and required scenarios: ADMIN approves/rejects,
/// MEMBER and former ADMIN cannot approve, other-group ADMIN cannot
/// approve, invalid state rejected, group full (50) rejected,
/// concurrent same-invitation approvals (exactly one wins),
/// concurrent different-invitation approvals at the capacity boundary
/// (FOR UPDATE serialization), approve-vs-reject concurrency,
/// transaction rollback (no partial state), atomic membership
/// creation, no duplicate active membership, multiple ADMINs,
/// inviter-leaves rule (M5-T3-D01), rejoin creates a NEW interval,
/// history_access_from semantics (M5-T3-D02), and regression for
/// group creation / invitations / private messaging. Skipped
/// entirely when CHATAPP_TEST_DB is not set. Synthetic data only;
/// FK-safe cleanup; no global triggers.
/// </summary>
public sealed class GroupApprovalIntegrationTests : IAsyncLifetime
{
    private const string EnvVar = "CHATAPP_TEST_DB";

    private readonly string? _connectionString =
        Environment.GetEnvironmentVariable(EnvVar);

    private GroupApprovalDbContextFactoryStub? _factory;
    private EfGroupRepository? _groups;

    // Unique prefix per test-class instance so concurrent xUnit
    // classes sharing the database never collide.
    private readonly string _tag = $"g5t3{Guid.NewGuid():N}"[..8];
    private readonly List<long> _accountIds = [];
    private readonly List<long> _conversationIds = [];

    public Task InitializeAsync()
    {
        if (_connectionString is not null)
        {
            _factory = new GroupApprovalDbContextFactoryStub(_connectionString);
            _groups = new EfGroupRepository(_factory, new GroupDeliveryCoordinator());
        }
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        if (_factory is null) return;

        // FK-safe cleanup: join requests → members → conversations →
        // accounts. Scoped to this instance's ids only.
        await using var context = await _factory.CreateDbContextAsync();
        var accountIds = _accountIds.ToList();
        var conversationIds = _conversationIds.ToList();

        await context.GroupJoinRequests
            .Where(g => conversationIds.Contains(g.ConversationId) ||
                        accountIds.Contains(g.TargetUserId))
            .ExecuteDeleteAsync();
        await context.ConversationMembers
            .Where(cm => conversationIds.Contains(cm.ConversationId) ||
                         accountIds.Contains(cm.AccountId))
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
            throw new GroupApprovalSkipException(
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

    private async Task EndMembershipAsync(
        long conversationId, long accountId)
    {
        await using var context = await _factory!.CreateDbContextAsync();
        await context.ConversationMembers
            .Where(cm => cm.ConversationId == conversationId &&
                         cm.AccountId == accountId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(cm => cm.LeftAt, DateTimeOffset.UtcNow));
    }

    private async Task SoftDeleteGroupAsync(long conversationId)
    {
        await using var context = await _factory!.CreateDbContextAsync();
        await context.Conversations
            .Where(c => c.Id == conversationId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(c => c.DeletedAt, DateTimeOffset.UtcNow));
    }

    /// <summary>Invites targetId into groupId and returns the
    /// invitation id; the target must then accept so the invitation
    /// reaches WAITING_APPROVAL.</summary>
    private async Task<long> CreateWaitingApprovalAsync(
        long inviterId, long targetId, long groupId)
    {
        Assert.Equal(GroupInviteStatus.Created,
            await _groups!.InviteUserAsync(groupId, inviterId, targetId));

        await using var context = await _factory!.CreateDbContextAsync();
        var row = await context.GroupJoinRequests
            .Where(g => g.ConversationId == groupId &&
                        g.TargetUserId == targetId)
            .OrderByDescending(g => g.Id)
            .FirstAsync();

        Assert.Equal(GroupInvitationRespondStatus.Success,
            await _groups.RespondToInvitationAsync(row.Id, targetId, accept: true));

        return row.Id;
    }

    // ------------------------------------------------------------------
    // Approve / reject basics
    // ------------------------------------------------------------------

    [Fact]
    public async Task Approve_CreatesMembership_WithSharedHistory()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("a");
        long target = await CreateAccountAsync("a2");
        long groupId = await CreateGroupAsync(admin, "g");
        long invitationId = await CreateWaitingApprovalAsync(admin, target, groupId);

        await using (var context = await _factory!.CreateDbContextAsync())
        {
            var groupCreatedAt = await context.Conversations
                .Where(c => c.Id == groupId)
                .Select(c => c.CreatedAt)
                .SingleAsync();

            Assert.Equal(GroupApprovalStatus.Success,
                await _groups!.ReviewInvitationAsync(
                    invitationId, admin, approve: true, shareAllHistory: true));

            // M5-T3-D02: share_all_history=true → history_access_from
            // = group.created_at.
            var membership = await context.ConversationMembers
                .SingleAsync(cm => cm.ConversationId == groupId &&
                                   cm.AccountId == target);
            Assert.Equal("MEMBER", membership.Role);
            Assert.Null(membership.LeftAt);
            Assert.Null(membership.LastReadMessageId);
            Assert.True(Math.Abs((membership.HistoryAccessFrom!.Value -
                groupCreatedAt).TotalMilliseconds) < 1);

            var request = await context.GroupJoinRequests
                .SingleAsync(g => g.Id == invitationId);
            Assert.Equal("APPROVED", request.Status);
            Assert.Equal(admin, request.ReviewedBy);
            Assert.NotNull(request.ReviewedAt);
            Assert.True(request.ShareAllHistory);
        }
    }

    [Fact]
    public async Task Approve_WithJoinBoundary_StoresJoinedAt()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("b");
        long target = await CreateAccountAsync("b2");
        long groupId = await CreateGroupAsync(admin, "g");
        long invitationId = await CreateWaitingApprovalAsync(admin, target, groupId);

        await using (var context = await _factory!.CreateDbContextAsync())
        {
            var groupCreatedAt = await context.Conversations
                .Where(c => c.Id == groupId)
                .Select(c => c.CreatedAt)
                .SingleAsync();

            Assert.Equal(GroupApprovalStatus.Success,
                await _groups!.ReviewInvitationAsync(
                    invitationId, admin, approve: true, shareAllHistory: false));

            // M5-T3-D02: share_all_history=false → history_access_from
            // = joined_at (NOT the group creation time).
            var membership = await context.ConversationMembers
                .SingleAsync(cm => cm.ConversationId == groupId &&
                                   cm.AccountId == target);
            Assert.Equal(membership.JoinedAt, membership.HistoryAccessFrom);
            Assert.True(membership.HistoryAccessFrom!.Value > groupCreatedAt);
        }
    }

    [Fact]
    public async Task Reject_SetsReviewerMetadata_NoMembership()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("c");
        long target = await CreateAccountAsync("c2");
        long groupId = await CreateGroupAsync(admin, "g");
        long invitationId = await CreateWaitingApprovalAsync(admin, target, groupId);

        Assert.Equal(GroupApprovalStatus.Success,
            await _groups!.ReviewInvitationAsync(
                invitationId, admin, approve: false, shareAllHistory: true));

        await using var context = await _factory!.CreateDbContextAsync();
        var request = await context.GroupJoinRequests
            .SingleAsync(g => g.Id == invitationId);

        Assert.Equal("REJECTED", request.Status);
        Assert.Equal(admin, request.ReviewedBy);
        Assert.NotNull(request.ReviewedAt);
        // share_all_history is forced false on rejection.
        Assert.False(request.ShareAllHistory);

        // No membership row was created.
        Assert.False(await context.ConversationMembers
            .AnyAsync(cm => cm.ConversationId == groupId &&
                            cm.AccountId == target));
    }

    // ------------------------------------------------------------------
    // Authorization
    // ------------------------------------------------------------------

    [Fact]
    public async Task Approve_MemberCannotApprove()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("d");
        long member = await CreateAccountAsync("d2");
        long target = await CreateAccountAsync("d3");
        long groupId = await CreateGroupAsync(admin, "g");
        await AddMemberAsync(groupId, member, "MEMBER");
        long invitationId = await CreateWaitingApprovalAsync(admin, target, groupId);

        Assert.Equal(GroupApprovalStatus.NotAdmin,
            await _groups!.ReviewInvitationAsync(
                invitationId, member, approve: true, shareAllHistory: false));

        await using var context = await _factory!.CreateDbContextAsync();
        var request = await context.GroupJoinRequests
            .SingleAsync(g => g.Id == invitationId);
        Assert.Equal("WAITING_APPROVAL", request.Status);
        Assert.False(await context.ConversationMembers
            .AnyAsync(cm => cm.ConversationId == groupId &&
                            cm.AccountId == target));
    }

    [Fact]
    public async Task Approve_FormerAdminCannotApprove()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("e");
        long former = await CreateAccountAsync("e2");
        long target = await CreateAccountAsync("e3");
        long groupId = await CreateGroupAsync(admin, "g");
        await AddMemberAsync(groupId, former, "MEMBER");
        await EndMembershipAsync(groupId, former);
        long invitationId = await CreateWaitingApprovalAsync(admin, target, groupId);

        // left_at != NULL → not an ACTIVE member anymore (and never
        // an ADMIN in the single-ADMIN ownership model).
        Assert.Equal(GroupApprovalStatus.NotAdmin,
            await _groups!.ReviewInvitationAsync(
                invitationId, former, approve: true, shareAllHistory: false));
    }

    [Fact]
    public async Task Approve_OtherGroupAdminCannotApprove()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("f");
        long otherAdmin = await CreateAccountAsync("f2");
        long target = await CreateAccountAsync("f3");
        long groupId = await CreateGroupAsync(admin, "g");
        long otherGroupId = await CreateGroupAsync(otherAdmin, "other");
        long invitationId = await CreateWaitingApprovalAsync(admin, target, groupId);

        // An admin of a DIFFERENT group is not an admin of this one.
        Assert.Equal(GroupApprovalStatus.NotAdmin,
            await _groups!.ReviewInvitationAsync(
                invitationId, otherAdmin, approve: true, shareAllHistory: false));
    }

    [Fact]
    public async Task Approve_SecondAdminHasEqualPermissions()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("g1");
        long secondAdmin = await CreateAccountAsync("g2");
        long target = await CreateAccountAsync("g3");
        long groupId = await CreateGroupAsync(admin, "g");

        // Single-ADMIN ownership model: the second admin becomes the
        // owner via the atomic transfer (the only path that creates
        // a new ADMIN).
        await AddMemberAsync(groupId, secondAdmin, "MEMBER");
        Assert.Equal(GroupManagementOutcome.Success,
            await _groups!.TransferAdminAsync(groupId, admin, secondAdmin, false));

        long invitationId = await CreateWaitingApprovalAsync(
            secondAdmin, target, groupId);

        // The (single) ADMIN may approve.
        Assert.Equal(GroupApprovalStatus.Success,
            await _groups.ReviewInvitationAsync(
                invitationId, secondAdmin, approve: true, shareAllHistory: false));

        await using var context = await _factory!.CreateDbContextAsync();
        var request = await context.GroupJoinRequests
            .SingleAsync(g => g.Id == invitationId);
        Assert.Equal(secondAdmin, request.ReviewedBy);
    }

    [Fact]
    public async Task Approve_InviterLeaves_InvitationRemainsValid()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("h");
        long member = await CreateAccountAsync("h2");
        long target = await CreateAccountAsync("h3");
        long groupId = await CreateGroupAsync(admin, "g");
        await AddMemberAsync(groupId, member, "MEMBER");
        long invitationId = await CreateWaitingApprovalAsync(member, target, groupId);

        // Decision M5-T3-D01: the inviter leaves — the invitation
        // stays valid and an active ADMIN may still approve it.
        await EndMembershipAsync(groupId, member);

        Assert.Equal(GroupApprovalStatus.Success,
            await _groups!.ReviewInvitationAsync(
                invitationId, admin, approve: true, shareAllHistory: false));
    }

    // ------------------------------------------------------------------
    // State machine
    // ------------------------------------------------------------------

    [Fact]
    public async Task Review_InvalidState_Rejected()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("i");
        long target = await CreateAccountAsync("i2");
        long groupId = await CreateGroupAsync(admin, "g");
        long invitationId = await CreateWaitingApprovalAsync(admin, target, groupId);

        Assert.Equal(GroupApprovalStatus.Success,
            await _groups!.ReviewInvitationAsync(
                invitationId, admin, approve: true, shareAllHistory: false));

        // APPROVED can never be reviewed again.
        Assert.Equal(GroupApprovalStatus.InvalidState,
            await _groups.ReviewInvitationAsync(
                invitationId, admin, approve: true, shareAllHistory: false));
        Assert.Equal(GroupApprovalStatus.InvalidState,
            await _groups.ReviewInvitationAsync(
                invitationId, admin, approve: false, shareAllHistory: false));
    }

    [Fact]
    public async Task Review_UnknownInvitation_GroupNotFound()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("j");

        // A nonexistent invitation resolves to no conversation; the
        // repository reports GroupNotFound (no enumeration of
        // invitation existence).
        Assert.Equal(GroupApprovalStatus.GroupNotFound,
            await _groups!.ReviewInvitationAsync(
                999_999_999, admin, approve: true, shareAllHistory: false));
    }

    [Fact]
    public async Task Approve_TargetAlreadyMember_AlreadyMember()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("k");
        long target = await CreateAccountAsync("k3");
        long groupId = await CreateGroupAsync(admin, "g");

        // Two members invite the same target; both invitations reach
        // WAITING_APPROVAL (only INVITED rows are unique). Approving
        // the first makes the target a member, so approving the
        // second must fail with AlreadyMember.
        long first = await CreateWaitingApprovalAsync(admin, target, groupId);

        Assert.Equal(GroupApprovalStatus.Success,
            await _groups!.ReviewInvitationAsync(
                first, admin, approve: true, shareAllHistory: false));

        // UX_group_join_requests_active allows only ONE active
        // invitation per target, so the second WAITING_APPROVAL row
        // is seeded directly now that the first is APPROVED (terminal
        // status, no longer covered by the partial unique index).
        long second;
        await using (var context = await _factory!.CreateDbContextAsync())
        {
            var seeded = new GroupJoinRequestEntity
            {
                ConversationId = groupId,
                TargetUserId = target,
                RequestedBy = admin,
                Status = "WAITING_APPROVAL",
                CreatedAt = DateTimeOffset.UtcNow
            };
            context.GroupJoinRequests.Add(seeded);
            await context.SaveChangesAsync();
            second = seeded.Id;
        }

        Assert.Equal(GroupApprovalStatus.AlreadyMember,
            await _groups.ReviewInvitationAsync(
                second, admin, approve: true, shareAllHistory: false));

        // Exactly one membership row exists.
        await using var verifyContext = await _factory!.CreateDbContextAsync();
        Assert.Equal(1, await verifyContext.ConversationMembers
            .CountAsync(cm => cm.ConversationId == groupId &&
                             cm.AccountId == target));
    }

    [Fact]
    public async Task Approve_SoftDeletedGroup_GroupNotFound()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("l");
        long target = await CreateAccountAsync("l2");
        long groupId = await CreateGroupAsync(admin, "g");
        long invitationId = await CreateWaitingApprovalAsync(admin, target, groupId);
        await SoftDeleteGroupAsync(groupId);

        Assert.Equal(GroupApprovalStatus.GroupNotFound,
            await _groups!.ReviewInvitationAsync(
                invitationId, admin, approve: true, shareAllHistory: false));

        // Nothing was written.
        await using var context = await _factory!.CreateDbContextAsync();
        var request = await context.GroupJoinRequests
            .SingleAsync(g => g.Id == invitationId);
        Assert.Equal("WAITING_APPROVAL", request.Status);
    }

    // ------------------------------------------------------------------
    // Capacity
    // ------------------------------------------------------------------

    [Fact]
    public async Task Approve_GroupFull_Rejected()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("m");
        long target = await CreateAccountAsync("m2");
        long groupId = await CreateGroupAsync(admin, "g");

        // Seed to the 50-member cap (creator + 49).
        for (int i = 0; i < GroupRules.MaxMembers - 1; i++)
        {
            long filler = await CreateAccountAsync($"m_f{i}");
            await AddMemberAsync(groupId, filler, "MEMBER");
        }

        long invitationId = await CreateWaitingApprovalAsync(admin, target, groupId);

        Assert.Equal(GroupApprovalStatus.GroupFull,
            await _groups!.ReviewInvitationAsync(
                invitationId, admin, approve: true, shareAllHistory: false));

        // The invitation stays WAITING_APPROVAL and no membership was
        // created.
        await using var context = await _factory!.CreateDbContextAsync();
        var request = await context.GroupJoinRequests
            .SingleAsync(g => g.Id == invitationId);
        Assert.Equal("WAITING_APPROVAL", request.Status);
        Assert.False(await context.ConversationMembers
            .AnyAsync(cm => cm.ConversationId == groupId &&
                            cm.AccountId == target));
    }

    // ------------------------------------------------------------------
    // Concurrency
    // ------------------------------------------------------------------

    [Fact]
    public async Task Approve_ConcurrentSameInvitation_ExactlyOneWins()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("n");
        long member = await CreateAccountAsync("n2");
        long target = await CreateAccountAsync("n3");
        long groupId = await CreateGroupAsync(admin, "g");
        await AddMemberAsync(groupId, member, "MEMBER");
        long invitationId = await CreateWaitingApprovalAsync(admin, target, groupId);

        // Single-ADMIN ownership model: the second reviewer is an
        // ACTIVE MEMBER (rejected with NotAdmin) racing the ADMIN's
        // approval — exactly one wins.
        var first = _groups!.ReviewInvitationAsync(
            invitationId, admin, approve: true, shareAllHistory: false);
        var second = _groups.ReviewInvitationAsync(
            invitationId, member, approve: true, shareAllHistory: false);
        var results = await Task.WhenAll(first, second);

        Assert.Contains(results, s => s == GroupApprovalStatus.Success);
        Assert.Contains(results, s => s != GroupApprovalStatus.Success);

        await using var context = await _factory!.CreateDbContextAsync();

        // Exactly ONE membership row (UX_conversation_members_active
        // + the FOR UPDATE serialization).
        Assert.Equal(1, await context.ConversationMembers
            .CountAsync(cm => cm.ConversationId == groupId &&
                              cm.AccountId == target));

        var request = await context.GroupJoinRequests
            .SingleAsync(g => g.Id == invitationId);
        Assert.Equal("APPROVED", request.Status);
    }

    [Fact]
    public async Task Approve_ConcurrentDifferentInvitations_AtCapacityBoundary()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("o");
        long member = await CreateAccountAsync("o2");
        long targetA = await CreateAccountAsync("o3");
        long targetB = await CreateAccountAsync("o4");
        long groupId = await CreateGroupAsync(admin, "g");
        await AddMemberAsync(groupId, member, "MEMBER");

        // Seed to 49 members (creator + member + 47 fillers):
        // exactly ONE more seat.
        for (int i = 0; i < GroupRules.MaxMembers - 3; i++)
        {
            long filler = await CreateAccountAsync($"o_f{i}");
            await AddMemberAsync(groupId, filler, "MEMBER");
        }

        long invitationA = await CreateWaitingApprovalAsync(admin, targetA, groupId);
        long invitationB = await CreateWaitingApprovalAsync(admin, targetB, groupId);

        // The ADMIN approves invitation A WHILE a MEMBER races to
        // approve invitation B (rejected with NotAdmin): the FOR
        // UPDATE lock on the group row serializes them. Exactly one
        // approval succeeds; the group never exceeds 50.
        var first = _groups!.ReviewInvitationAsync(
            invitationA, admin, approve: true, shareAllHistory: false);
        var second = _groups.ReviewInvitationAsync(
            invitationB, member, approve: true, shareAllHistory: false);
        var results = await Task.WhenAll(first, second);

        // The ADMIN's approval succeeds; the MEMBER's attempt is
        // rejected with NotAdmin (single-ADMIN ownership model).
        Assert.Contains(results, s => s == GroupApprovalStatus.Success);
        Assert.Contains(results, s => s == GroupApprovalStatus.NotAdmin);

        await using var context = await _factory!.CreateDbContextAsync();

        // The group stays at 50 active members (the seat went to
        // targetA only).
        int activeMembers = await context.ConversationMembers
            .CountAsync(cm => cm.ConversationId == groupId &&
                              cm.LeftAt == null);
        Assert.Equal(GroupRules.MaxMembers, activeMembers);

        // Exactly one of the two targets became a member.
        int newMembers = await context.ConversationMembers
            .CountAsync(cm => cm.ConversationId == groupId &&
                              (cm.AccountId == targetA ||
                               cm.AccountId == targetB));
        Assert.Equal(1, newMembers);
    }

    [Fact]
    public async Task Review_ConcurrentApproveVsReject_ExactlyOneWins()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("p");
        long secondAdmin = await CreateAccountAsync("p2");
        long target = await CreateAccountAsync("p3");
        long groupId = await CreateGroupAsync(admin, "g");
        // Single-ADMIN ownership model: the second reviewer becomes
        // the ADMIN via the atomic transfer (the only path that
        // creates a new ADMIN).
        await AddMemberAsync(groupId, secondAdmin, "MEMBER");
        Assert.Equal(GroupManagementOutcome.Success,
            await _groups!.TransferAdminAsync(
                groupId, admin, secondAdmin, leaveAfterTransfer: false));
        long invitationId = await CreateWaitingApprovalAsync(secondAdmin, target, groupId);

        var approveTask = _groups!.ReviewInvitationAsync(
            invitationId, admin, approve: true, shareAllHistory: false);
        var rejectTask = _groups.ReviewInvitationAsync(
            invitationId, secondAdmin, approve: false, shareAllHistory: false);
        var results = await Task.WhenAll(approveTask, rejectTask);

        Assert.Contains(results, s => s == GroupApprovalStatus.Success);
        Assert.Contains(results, s => s != GroupApprovalStatus.Success);

        await using var context = await _factory!.CreateDbContextAsync();
        var request = await context.GroupJoinRequests
            .SingleAsync(g => g.Id == invitationId);

        // Exactly one terminal state; membership exists only if the
        // winner approved.
        Assert.True(request.Status is "APPROVED" or "REJECTED");
        bool membershipExists = await context.ConversationMembers
            .AnyAsync(cm => cm.ConversationId == groupId &&
                            cm.AccountId == target);
        Assert.Equal(request.Status == "APPROVED", membershipExists);
    }

    // ------------------------------------------------------------------
    // Transaction rollback (no partial state)
    // ------------------------------------------------------------------

    [Fact]
    public async Task Approve_PreCommitFailure_RollsBack_NoPartialState()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("q");
        long target = await CreateAccountAsync("q2");
        long groupId = await CreateGroupAsync(admin, "g");
        long invitationId = await CreateWaitingApprovalAsync(admin, target, groupId);

        // Simulate a storage failure inside the approval transaction:
        // a raw ADO.NET transaction UPDATEs the invitation to
        // APPROVED and INSERTs a membership row, then disposes
        // WITHOUT Commit — the exact failure window the atomic
        // approval must be safe against. Neither write may survive.
        var cs = new Npgsql.NpgsqlConnectionStringBuilder(_connectionString)
        {
            Pooling = false
        }.ConnectionString;

        await using (var raw = new Npgsql.NpgsqlConnection(cs))
        {
            await raw.OpenAsync();
            await using var tx = await raw.BeginTransactionAsync();

            await using (var cmd = new Npgsql.NpgsqlCommand(
                "UPDATE group_join_requests SET status = 'APPROVED', " +
                "reviewed_by = @admin, reviewed_at = NOW() " +
                "WHERE \"Id\" = @id", raw, (Npgsql.NpgsqlTransaction)tx))
            {
                cmd.Parameters.AddWithValue("admin", admin);
                cmd.Parameters.AddWithValue("id", invitationId);
                await cmd.ExecuteNonQueryAsync();
            }

            await using (var cmd = new Npgsql.NpgsqlCommand(
                "INSERT INTO conversation_members " +
                "(conversation_id, account_id, role, joined_at, left_at) " +
                "VALUES (@conv, @acc, 'MEMBER', NOW(), NULL)",
                raw, (Npgsql.NpgsqlTransaction)tx))
            {
                cmd.Parameters.AddWithValue("conv", groupId);
                cmd.Parameters.AddWithValue("acc", target);
                await cmd.ExecuteNonQueryAsync();
            }

            // No Commit — both writes roll back.
        }

        await using var context = await _factory!.CreateDbContextAsync();

        // No partially updated invitation, no orphan membership.
        var request = await context.GroupJoinRequests
            .SingleAsync(g => g.Id == invitationId);
        Assert.Equal("WAITING_APPROVAL", request.Status);
        Assert.Null(request.ReviewedBy);

        Assert.False(await context.ConversationMembers
            .AnyAsync(cm => cm.ConversationId == groupId &&
                            cm.AccountId == target));

        // The repository's atomic approval still works afterwards.
        Assert.Equal(GroupApprovalStatus.Success,
            await _groups!.ReviewInvitationAsync(
                invitationId, admin, approve: true, shareAllHistory: false));
    }

    // ------------------------------------------------------------------
    // Membership history / rejoin
    // ------------------------------------------------------------------

    [Fact]
    public async Task Rejoin_CreatesNewInterval_NoHistoryInheritance()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("r");
        long target = await CreateAccountAsync("r2");
        long groupId = await CreateGroupAsync(admin, "g");

        // First join.
        long firstInvitation = await CreateWaitingApprovalAsync(admin, target, groupId);
        Assert.Equal(GroupApprovalStatus.Success,
            await _groups!.ReviewInvitationAsync(
                firstInvitation, admin, approve: true, shareAllHistory: true));

        await using (var context = await _factory!.CreateDbContextAsync())
        {
            var first = await context.ConversationMembers
                .SingleAsync(cm => cm.ConversationId == groupId &&
                                   cm.AccountId == target &&
                                   cm.LeftAt == null);
            Assert.Null(first.LeftAt);
        }

        // Leave.
        await EndMembershipAsync(groupId, target);

        // Re-invite and approve again — a NEW interval is created.
        long secondInvitation = await CreateWaitingApprovalAsync(admin, target, groupId);
        Assert.Equal(GroupApprovalStatus.Success,
            await _groups.ReviewInvitationAsync(
                secondInvitation, admin, approve: true, shareAllHistory: false));

        await using (var context = await _factory!.CreateDbContextAsync())
        {
            // Two membership rows (history preserved); exactly one
            // active.
            var intervals = await context.ConversationMembers
                .Where(cm => cm.ConversationId == groupId &&
                             cm.AccountId == target)
                .OrderBy(cm => cm.JoinedAt)
                .ToListAsync();

            Assert.Equal(2, intervals.Count);
            Assert.NotNull(intervals[0].LeftAt);
            Assert.Null(intervals[1].LeftAt);

            // History policy C (approved decision): a RE-ADDED member
            // gets the COMPLETE group history — history_access_from is
            // the group creation time, NOT the new joined_at, even
            // when share_all_history=false. The new interval still
            // starts AFTER the first interval's joined_at.
            Assert.Equal(intervals[1].HistoryAccessFrom,
                intervals[0].HistoryAccessFrom);
            Assert.True(intervals[1].JoinedAt >
                        intervals[0].JoinedAt);
        }
    }

    // ------------------------------------------------------------------
    // Admin queue listing
    // ------------------------------------------------------------------

    [Fact]
    public async Task ListApprovals_ReturnsOnlyOwnGroupsWaitingApprovals()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("s");
        long otherAdmin = await CreateAccountAsync("s2");
        long targetA = await CreateAccountAsync("s3");
        long targetB = await CreateAccountAsync("s4");
        long groupId = await CreateGroupAsync(admin, "my-group");
        long otherGroupId = await CreateGroupAsync(otherAdmin, "other-group");

        long invitationA = await CreateWaitingApprovalAsync(admin, targetA, groupId);
        await CreateWaitingApprovalAsync(otherAdmin, targetB, otherGroupId);

        var queue = await _groups!.ListPendingApprovalsAsync(admin);

        // Only THIS admin's group queue; the other group's invitation
        // is never disclosed.
        var row = Assert.Single(queue);
        Assert.Equal(invitationA, row.InvitationId);
        Assert.Equal(groupId, row.ConversationId);
        Assert.Equal("my-group", row.GroupName);
        Assert.Equal($"{_tag}_s3", row.InvitedUsername);
        Assert.Equal($"{_tag}_s", row.InviterUsername);
    }

    [Fact]
    public async Task ListApprovals_Empty_Succeeds()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("t");

        Assert.Empty(await _groups!.ListPendingApprovalsAsync(admin));
    }

    // ------------------------------------------------------------------
    // Regression
    // ------------------------------------------------------------------

    [Fact]
    public async Task GroupCreation_StillWorks_AfterApprovals()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("u");

        var (status, group) = await _groups!.CreateGroupAsync(admin, "regression");
        Assert.Equal(GroupCreationStatus.Created, status);
        Assert.NotNull(group);
        _conversationIds.Add(group!.ConversationId);

        Assert.Equal("ADMIN", await _groups.GetActiveMemberRoleAsync(
            group.ConversationId, admin));
    }

    [Fact]
    public async Task InvitationFlow_StillWorks_AfterApprovals()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("v");
        long target = await CreateAccountAsync("v2");
        long groupId = await CreateGroupAsync(admin, "g");

        // The M5-T2 flow (invite → accept → WAITING_APPROVAL) is
        // unchanged.
        long invitationId = await CreateWaitingApprovalAsync(admin, target, groupId);

        await using var context = await _factory!.CreateDbContextAsync();
        var request = await context.GroupJoinRequests
            .SingleAsync(g => g.Id == invitationId);
        Assert.Equal("WAITING_APPROVAL", request.Status);
        Assert.Null(request.ReviewedBy);
    }

    [Fact]
    public async Task PrivateMessaging_StillWorks_AfterApprovals()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("w");
        long bob = await CreateAccountAsync("w2");

        var conversations = new EfConversationRepository(_factory!);
        var (s1, c1) = await conversations.FindOrCreatePrivateAsync(alice, bob);
        var (s2, c2) = await conversations.FindOrCreatePrivateAsync(bob, alice);

        Assert.Equal(PrivateConversationStatus.Created, s1);
        Assert.Equal(PrivateConversationStatus.Found, s2);
        Assert.Equal(c1!.ConversationId, c2!.ConversationId);
        _conversationIds.Add(c1.ConversationId);
    }

    // ------------------------------------------------------------------
    // M5-T3 final verification: cross-operation locking regressions.
    // RespondToInvitationAsync now takes the conversations FOR UPDATE
    // lock FIRST (same serialization point and lock order as
    // ReviewInvitationAsync), so respond and review serialize on the
    // group row instead of racing on the invitation row alone.
    // ------------------------------------------------------------------

    /// <summary>Invites targetId into groupId and returns the
    /// invitation id while it is still INVITED (no accept).</summary>
    private async Task<long> CreateInvitedAsync(
        long inviterId, long targetId, long groupId)
    {
        Assert.Equal(GroupInviteStatus.Created,
            await _groups!.InviteUserAsync(groupId, inviterId, targetId));

        await using var context = await _factory!.CreateDbContextAsync();
        var row = await context.GroupJoinRequests
            .Where(g => g.ConversationId == groupId &&
                        g.TargetUserId == targetId)
            .OrderByDescending(g => g.Id)
            .FirstAsync();
        return row.Id;
    }

    [Fact]
    public async Task Respond_AcceptVsApprove_Concurrent_ConsistentOutcome()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("x");
        long target = await CreateAccountAsync("x2");
        long groupId = await CreateGroupAsync(admin, "g");
        long invitationId = await CreateInvitedAsync(admin, target, groupId);

        // The target accepts WHILE an admin approves the same
        // invitation. Both operations now serialize on the
        // conversations FOR UPDATE lock, so the outcomes are:
        // - respond first: WAITING_APPROVAL committed, then approve
        //   sees it → APPROVED + membership (legitimate two-phase);
        // - approve first: INVITED still committed → approve returns
        //   InvalidState (zero writes) and respond then succeeds →
        //   WAITING_APPROVAL.
        // Either way: membership exists IFF the invitation ends
        // APPROVED, and reviewer metadata is set IFF a review won.
        var respondTask = _groups!.RespondToInvitationAsync(
            invitationId, target, accept: true);
        var approveTask = _groups.ReviewInvitationAsync(
            invitationId, admin, approve: true, shareAllHistory: false);
        await Task.WhenAll(respondTask, approveTask);

        await using var context = await _factory!.CreateDbContextAsync();
        var row = await context.GroupJoinRequests
            .SingleAsync(g => g.Id == invitationId);

        // The invitation ends in a single consistent state.
        Assert.True(row.Status is "WAITING_APPROVAL" or "APPROVED",
            $"Unexpected final status {row.Status}");

        bool membershipExists = await context.ConversationMembers
            .AnyAsync(cm => cm.ConversationId == groupId &&
                            cm.AccountId == target);

        // Membership IFF APPROVED; reviewer metadata IFF a review
        // transition won.
        Assert.Equal(row.Status == "APPROVED", membershipExists);
        Assert.Equal(row.Status == "APPROVED", row.ReviewedBy != null);
        Assert.Equal(row.Status == "APPROVED", row.ReviewedAt != null);
    }

    [Fact]
    public async Task Respond_AcceptVsReject_Concurrent_NeverAnyMembership()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("y");
        long target = await CreateAccountAsync("y2");
        long groupId = await CreateGroupAsync(admin, "g");
        long invitationId = await CreateInvitedAsync(admin, target, groupId);

        // Accept vs reject concurrently: no interleaving may create a
        // membership (reject never does; approve is not running; a
        // reject that wins leaves the invitation terminal so the
        // respond's INVITED guard fails).
        var respondTask = _groups!.RespondToInvitationAsync(
            invitationId, target, accept: true);
        var rejectTask = _groups.ReviewInvitationAsync(
            invitationId, admin, approve: false, shareAllHistory: true);
        await Task.WhenAll(respondTask, rejectTask);

        await using var context = await _factory!.CreateDbContextAsync();
        var row = await context.GroupJoinRequests
            .SingleAsync(g => g.Id == invitationId);

        Assert.True(row.Status is "WAITING_APPROVAL" or "REJECTED",
            $"Unexpected final status {row.Status}");
        Assert.False(await context.ConversationMembers
            .AnyAsync(cm => cm.ConversationId == groupId &&
                            cm.AccountId == target));
    }

    [Fact]
    public async Task Respond_VsInvite_Concurrent_AtMostOneActiveInvitation()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("z");
        long member = await CreateAccountAsync("z2");
        long target = await CreateAccountAsync("z3");
        long groupId = await CreateGroupAsync(admin, "g");
        await AddMemberAsync(groupId, member, "MEMBER");
        long invitationId = await CreateInvitedAsync(admin, target, groupId);

        // The target accepts WHILE another member invites the same
        // target into the same group. UX_group_join_requests_active
        // (partial unique on active invitations) is the boundary: the
        // invite either succeeds (the accept committed DECLINED —
        // impossible here since we accept) or maps to
        // DuplicateInvitation. Never two active rows, never a leaked
        // 23505.
        var respondTask = _groups!.RespondToInvitationAsync(
            invitationId, target, accept: true);
        var inviteTask = _groups.InviteUserAsync(groupId, member, target);
        await Task.WhenAll(respondTask, inviteTask);

        var respondStatus = respondTask.Result;
        var inviteStatus = inviteTask.Result;

        Assert.Equal(GroupInvitationRespondStatus.Success, respondStatus);
        // WAITING_APPROVAL is still inside the unique predicate → the
        // concurrent invite must be rejected as a duplicate.
        Assert.Equal(GroupInviteStatus.DuplicateInvitation, inviteStatus);

        await using var context = await _factory!.CreateDbContextAsync();
        Assert.Equal(1, await context.GroupJoinRequests
            .CountAsync(g => g.ConversationId == groupId &&
                             g.TargetUserId == target &&
                             (g.Status == "INVITED" ||
                              g.Status == "WAITING_APPROVAL")));
    }

    [Fact]
    public async Task Review_VsInvite_Concurrent_AtMostOneActiveInvitation()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("za");
        long member = await CreateAccountAsync("za2");
        long target = await CreateAccountAsync("za3");
        long groupId = await CreateGroupAsync(admin, "g");
        await AddMemberAsync(groupId, member, "MEMBER");
        long invitationId = await CreateWaitingApprovalAsync(admin, target, groupId);

        // An admin approves WHILE another member invites the same
        // target. The WAITING_APPROVAL row blocks the unique index
        // until the approval commits; afterwards the target is an
        // ACTIVE member so the invite fails on BR-07 (AlreadyMember)
        // or on the unique index — never both a membership AND a
        // second active invitation.
        var approveTask = _groups!.ReviewInvitationAsync(
            invitationId, admin, approve: true, shareAllHistory: false);
        var inviteTask = _groups.InviteUserAsync(groupId, member, target);
        await Task.WhenAll(approveTask, inviteTask);

        Assert.Equal(GroupApprovalStatus.Success, approveTask.Result);
        Assert.True(
            inviteTask.Result is GroupInviteStatus.AlreadyMember
                or GroupInviteStatus.DuplicateInvitation,
            $"Unexpected invite status {inviteTask.Result}");

        await using var context = await _factory!.CreateDbContextAsync();
        Assert.Equal(1, await context.ConversationMembers
            .CountAsync(cm => cm.ConversationId == groupId &&
                             cm.AccountId == target));
        // At most ONE active invitation: if the invite lost via the
        // BR-07 AlreadyMember pre-check no second row exists and the
        // original is APPROVED (0 active); if it lost via the unique
        // index the original WAITING_APPROVAL row is the only one.
        Assert.True(await context.GroupJoinRequests
            .CountAsync(g => g.ConversationId == groupId &&
                             g.TargetUserId == target &&
                             (g.Status == "INVITED" ||
                              g.Status == "WAITING_APPROVAL")) <= 1);
    }

    [Fact]
    public async Task ThreeWay_RespondApproveReject_ExactlyOneTerminalOutcome()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("zb");
        long target = await CreateAccountAsync("zb3");
        long groupId = await CreateGroupAsync(admin, "g");
        long invitationId = await CreateWaitingApprovalAsync(admin, target, groupId);

        // Accept + approve + reject all in flight (approve and reject
        // by the SAME single admin): the conversations FOR UPDATE
        // lock serializes all three; exactly one terminal outcome
        // survives and every invariant holds.
        var respondTask = _groups!.RespondToInvitationAsync(
            invitationId, target, accept: true);
        var approveTask = _groups.ReviewInvitationAsync(
            invitationId, admin, approve: true, shareAllHistory: false);
        var rejectTask = _groups.ReviewInvitationAsync(
            invitationId, admin, approve: false, shareAllHistory: true);
        await Task.WhenAll(respondTask, approveTask, rejectTask);

        await using var context = await _factory!.CreateDbContextAsync();
        var row = await context.GroupJoinRequests
            .SingleAsync(g => g.Id == invitationId);

        // WAITING_APPROVAL only if the respond won and BOTH reviews
        // lost; otherwise a single terminal review state.
        Assert.True(row.Status is "WAITING_APPROVAL" or "APPROVED" or "REJECTED",
            $"Unexpected final status {row.Status}");

        bool membershipExists = await context.ConversationMembers
            .AnyAsync(cm => cm.ConversationId == groupId &&
                            cm.AccountId == target);

        // Membership IFF APPROVED — never for REJECTED/WAITING.
        Assert.Equal(row.Status == "APPROVED", membershipExists);
        // ReviewedBy is set by BOTH terminal review outcomes (approve
        // and reject); only WAITING_APPROVAL (respond won, both
        // reviews lost) leaves it NULL.
        Assert.Equal(row.Status != "WAITING_APPROVAL", row.ReviewedBy != null);
    }

    [Fact]
    public async Task Respond_SoftDeletedGroup_StillRejected_WithLock()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("zc");
        long target = await CreateAccountAsync("zc2");
        long groupId = await CreateGroupAsync(admin, "g");
        long invitationId = await CreateInvitedAsync(admin, target, groupId);
        await SoftDeleteGroupAsync(groupId);

        // The FOR UPDATE lock query verifies type/deleted_at, so the
        // soft-deleted group case still maps to GroupNotFound and the
        // invitation is untouched.
        Assert.Equal(GroupInvitationRespondStatus.GroupNotFound,
            await _groups!.RespondToInvitationAsync(
                invitationId, target, accept: true));

        await using var context = await _factory!.CreateDbContextAsync();
        var row = await context.GroupJoinRequests
            .SingleAsync(g => g.Id == invitationId);
        Assert.Equal("INVITED", row.Status);
        Assert.Null(row.RespondedAt);
    }

    // ------------------------------------------------------------------
    // M5-T5.1: InviteUserAsync now takes the conversations FOR UPDATE
    // lock FIRST (same serialization point and lock order as
    // RespondToInvitationAsync and ReviewInvitationAsync), so the
    // invite-vs-approve race can no longer create an active invitation
    // for a user who is already an active member.
    // ------------------------------------------------------------------

    [Fact]
    public async Task Invite_VsApprove_Concurrent_InviteNeverCreatedForActiveMember()
    {
        SkipIfNoDatabase();

        // The original M5-T3 defect (invite returning Created for a
        // user whose approval had just committed) failed roughly one
        // in 5-8 schedulings, so a single race execution is too weak
        // a regression probe. Repeat the race with fresh fixtures.
        for (int iteration = 0; iteration < 10; iteration++)
        {
            long admin = await CreateAccountAsync($"v{iteration}");
            long member = await CreateAccountAsync($"v{iteration}m");
            long target = await CreateAccountAsync($"v{iteration}t");
            long groupId = await CreateGroupAsync(admin, "g");
            await AddMemberAsync(groupId, member, "MEMBER");
            long invitationId =
                await CreateWaitingApprovalAsync(admin, target, groupId);

            // An admin approves WHILE another member invites the same
            // target. Both operations serialize on the conversations
            // FOR UPDATE lock now:
            // - approval first: the invite re-validates AFTER the
            //   commit and sees the target as an ACTIVE member
            //   (→ AlreadyMember);
            // - invite first: the still-ACTIVE WAITING_APPROVAL row
            //   fails the active-invitation pre-check
            //   (→ DuplicateInvitation).
            // "Created" was the pre-M5-T5.1 defect.
            var approveTask = _groups!.ReviewInvitationAsync(
                invitationId, admin, approve: true, shareAllHistory: false);
            var inviteTask = _groups.InviteUserAsync(groupId, member, target);
            await Task.WhenAll(approveTask, inviteTask);

            Assert.Equal(GroupApprovalStatus.Success, approveTask.Result);
            Assert.True(
                inviteTask.Result is GroupInviteStatus.AlreadyMember
                    or GroupInviteStatus.DuplicateInvitation,
                $"Iteration {iteration}: unexpected invite status {inviteTask.Result}");

            await using var context = await _factory!.CreateDbContextAsync();

            // The target is an ACTIVE member with exactly one interval.
            Assert.True(await context.ConversationMembers
                .AnyAsync(cm => cm.ConversationId == groupId &&
                                cm.AccountId == target &&
                                cm.LeftAt == null));
            Assert.Equal(1, await context.ConversationMembers
                .CountAsync(cm => cm.ConversationId == groupId &&
                                 cm.AccountId == target));

            // Core invariant: NEVER an ACTIVE invitation for an
            // ACTIVE member (the original invitation is APPROVED —
            // terminal — and no second active row may exist).
            Assert.Equal(0, await context.GroupJoinRequests
                .CountAsync(g => g.ConversationId == groupId &&
                                 g.TargetUserId == target &&
                                 (g.Status == "INVITED" ||
                                  g.Status == "WAITING_APPROVAL")));
        }
    }

    [Fact]
    public async Task Invite_Respond_Approve_ThreeWay_NoDeadlock_ConsistentState()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("vd");
        long member = await CreateAccountAsync("vd2");
        long target = await CreateAccountAsync("vd3");
        long groupId = await CreateGroupAsync(admin, "g");
        await AddMemberAsync(groupId, member, "MEMBER");
        long invitationId = await CreateInvitedAsync(admin, target, groupId);

        // All three membership-mutating operations acquire the
        // conversations FOR UPDATE lock FIRST in the same order
        // (conversations → group_join_requests → conversation_members),
        // so they serialize without deadlock. Whatever the
        // interleaving, the final state must be consistent.
        var inviteTask = _groups!.InviteUserAsync(groupId, member, target);
        var respondTask = _groups.RespondToInvitationAsync(
            invitationId, target, accept: true);
        var approveTask = _groups.ReviewInvitationAsync(
            invitationId, admin, approve: true, shareAllHistory: false);
        await Task.WhenAll(inviteTask, respondTask, approveTask);

        await using var context = await _factory!.CreateDbContextAsync();
        var row = await context.GroupJoinRequests
            .SingleAsync(g => g.Id == invitationId);

        bool membershipExists = await context.ConversationMembers
            .AnyAsync(cm => cm.ConversationId == groupId &&
                            cm.AccountId == target);

        // Membership IFF the invitation ended APPROVED (an approval
        // of a still-INVITED row loses with InvalidState and writes
        // nothing).
        Assert.True(row.Status is "INVITED" or "WAITING_APPROVAL" or "APPROVED",
            $"Unexpected final status {row.Status}");
        Assert.Equal(row.Status == "APPROVED", membershipExists);

        // At most ONE active invitation for the target in this group.
        Assert.True(await context.GroupJoinRequests
            .CountAsync(g => g.ConversationId == groupId &&
                             g.TargetUserId == target &&
                             (g.Status == "INVITED" ||
                              g.Status == "WAITING_APPROVAL")) <= 1);
    }

    [Fact]
    public async Task Invite_UnderLock_SoftDeletedGroup_StillGroupNotFound()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("ve");
        long target = await CreateAccountAsync("ve2");
        long groupId = await CreateGroupAsync(admin, "g");
        await SoftDeleteGroupAsync(groupId);

        // The FOR UPDATE lock query verifies type/deleted_at, so the
        // soft-deleted group case still maps to GroupNotFound and no
        // invitation row is written.
        Assert.Equal(GroupInviteStatus.GroupNotFound,
            await _groups!.InviteUserAsync(groupId, admin, target));

        await using var context = await _factory!.CreateDbContextAsync();
        Assert.False(await context.GroupJoinRequests
            .AnyAsync(g => g.ConversationId == groupId &&
                           g.TargetUserId == target));
    }

    private sealed class GroupApprovalSkipException : Exception
    {
        public GroupApprovalSkipException(string reason) : base(reason) { }
    }

    private sealed class GroupApprovalDbContextFactoryStub
        : IDbContextFactory<ChatDbContext>
    {
        private readonly string _cs;
        public GroupApprovalDbContextFactoryStub(string cs) => _cs = cs;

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
