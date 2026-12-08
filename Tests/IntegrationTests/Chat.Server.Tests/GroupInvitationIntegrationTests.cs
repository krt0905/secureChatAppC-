using Chat.Server.Core;
using Chat.Server.Core.Groups;
using Chat.Server.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Chat.Server.Tests;

/// <summary>
/// M5-T2 integration tests for group invitations against a real
/// PostgreSQL database (securechat_test). Covers the P0 rules:
/// ADMIN/MEMBER invitations persist, non-member/self/active-member/
/// duplicate rejection, concurrent-invite uniqueness
/// (UX_group_join_requests_active), direction preservation, inbox
/// isolation, accept → WAITING_APPROVAL (responded_at set, reviewer
/// fields NULL, NO membership), decline → DECLINED (history
/// preserved), wrong-target rejection, repeated-response rejection,
/// concurrent accept-vs-decline (exactly one wins), PRIVATE and
/// soft-deleted rejection, and PRIVATE/group-creation regression.
/// Skipped entirely when CHATAPP_TEST_DB is not set. Synthetic data
/// only; cleans up its own rows (FK-safe order).
/// </summary>
public sealed class GroupInvitationIntegrationTests : IAsyncLifetime
{
    private const string EnvVar = "CHATAPP_TEST_DB";

    private readonly string? _connectionString =
        Environment.GetEnvironmentVariable(EnvVar);

    private GroupInvitationDbContextFactoryStub? _factory;
    private EfGroupRepository? _groups;

    // Unique prefix per test-class instance so concurrent xUnit
    // classes sharing the database never collide.
    private readonly string _tag = $"g5t2{Guid.NewGuid():N}"[..8];
    private readonly List<long> _accountIds = [];
    private readonly List<long> _conversationIds = [];

    public Task InitializeAsync()
    {
        if (_connectionString is not null)
        {
            _factory = new GroupInvitationDbContextFactoryStub(_connectionString);
            _groups = new EfGroupRepository(_factory, new GroupDeliveryCoordinator());
        }
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        if (_factory is null) return;

        // FK-safe cleanup: join requests → members → conversations →
        // accounts (same order as GroupJoinRequestSchemaIntegrationTests).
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
            throw new GroupInvitationSkipException(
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

    private async Task<long> CreatePrivateConversationAsync(long a, long b)
    {
        await using var context = await _factory!.CreateDbContextAsync();
        var conversation = new ConversationEntity
        {
            Type = "PRIVATE",
            CreatedByAccountId = a,
            CreatedAt = DateTimeOffset.UtcNow
        };
        context.Entry(conversation).Property("UserLowId").CurrentValue = Math.Min(a, b);
        context.Entry(conversation).Property("UserHighId").CurrentValue = Math.Max(a, b);
        context.Conversations.Add(conversation);
        await context.SaveChangesAsync();
        _conversationIds.Add(conversation.Id);
        return conversation.Id;
    }

    private async Task SoftDeleteGroupAsync(long conversationId)
    {
        await using var context = await _factory!.CreateDbContextAsync();
        await context.Conversations
            .Where(c => c.Id == conversationId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(c => c.DeletedAt, DateTimeOffset.UtcNow));
    }

    // ------------------------------------------------------------------
    // Invite persistence (AC-01/AC-02)
    // ------------------------------------------------------------------

    [Fact]
    public async Task Invite_AdminInvitation_Persists()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("a");
        long target = await CreateAccountAsync("a2");
        long groupId = await CreateGroupAsync(admin, "g");

        Assert.Equal(GroupInviteStatus.Created,
            await _groups!.InviteUserAsync(groupId, admin, target));

        await using var context = await _factory!.CreateDbContextAsync();
        var row = await context.GroupJoinRequests
            .SingleAsync(g => g.ConversationId == groupId &&
                              g.TargetUserId == target);

        Assert.Equal("INVITED", row.Status);
        Assert.Equal(admin, row.RequestedBy);
        Assert.Null(row.RespondedAt);
        Assert.Null(row.ReviewedBy);
        Assert.Null(row.ReviewedAt);
    }

    [Fact]
    public async Task Invite_MemberInvitation_Persists()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("b");
        long member = await CreateAccountAsync("b2");
        long target = await CreateAccountAsync("b3");
        long groupId = await CreateGroupAsync(admin, "g");
        await AddMemberAsync(groupId, member, "MEMBER");

        // BR-03: a plain MEMBER may invite too.
        Assert.Equal(GroupInviteStatus.Created,
            await _groups!.InviteUserAsync(groupId, member, target));

        await using var context = await _factory!.CreateDbContextAsync();
        var row = await context.GroupJoinRequests
            .SingleAsync(g => g.ConversationId == groupId &&
                              g.TargetUserId == target);
        Assert.Equal(member, row.RequestedBy);
    }

    [Fact]
    public async Task Invite_NonMember_Rejected()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("c");
        long outsider = await CreateAccountAsync("c2");
        long target = await CreateAccountAsync("c3");
        long groupId = await CreateGroupAsync(admin, "g");

        Assert.Equal(GroupInviteStatus.NotMember,
            await _groups!.InviteUserAsync(groupId, outsider, target));

        await using var context = await _factory!.CreateDbContextAsync();
        Assert.False(await context.GroupJoinRequests
            .AnyAsync(g => g.ConversationId == groupId));
    }

    [Fact]
    public async Task Invite_FormerMember_Rejected()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("d");
        long former = await CreateAccountAsync("d2");
        long target = await CreateAccountAsync("d3");
        long groupId = await CreateGroupAsync(admin, "g");
        await AddMemberAsync(groupId, former, "MEMBER");
        await EndMembershipAsync(groupId, former);

        // left_at != NULL → not an active member (BR-02).
        Assert.Equal(GroupInviteStatus.NotMember,
            await _groups!.InviteUserAsync(groupId, former, target));
    }

    [Fact]
    public async Task Invite_SelfInvitation_Rejected()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("e");
        long groupId = await CreateGroupAsync(admin, "g");

        Assert.Equal(GroupInviteStatus.SelfInvite,
            await _groups!.InviteUserAsync(groupId, admin, admin));
    }

    [Fact]
    public async Task Invite_ExistingActiveMember_Rejected()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("f");
        long member = await CreateAccountAsync("f2");
        long groupId = await CreateGroupAsync(admin, "g");
        await AddMemberAsync(groupId, member, "MEMBER");

        Assert.Equal(GroupInviteStatus.AlreadyMember,
            await _groups!.InviteUserAsync(groupId, admin, member));
    }

    [Fact]
    public async Task Invite_DuplicateActiveInvitation_Rejected()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("g1");
        long target = await CreateAccountAsync("g2");
        long groupId = await CreateGroupAsync(admin, "g");

        Assert.Equal(GroupInviteStatus.Created,
            await _groups!.InviteUserAsync(groupId, admin, target));

        // Second (sequential) active invitation for the same pair.
        Assert.Equal(GroupInviteStatus.DuplicateInvitation,
            await _groups!.InviteUserAsync(groupId, admin, target));
    }

    [Fact]
    public async Task Invite_ConcurrentInvitations_ExactlyOneActiveRow()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("h");
        long member = await CreateAccountAsync("h2");
        long target = await CreateAccountAsync("h3");
        long groupId = await CreateGroupAsync(admin, "g");
        await AddMemberAsync(groupId, member, "MEMBER");

        // Two members invite the same target simultaneously: the
        // partial unique index UX_group_join_requests_active lets at
        // most one ACTIVE row exist; the loser maps to
        // DuplicateInvitation (never silent data loss).
        var first = _groups!.InviteUserAsync(groupId, admin, target);
        var second = _groups.InviteUserAsync(groupId, member, target);
        var results = await Task.WhenAll(first, second);

        Assert.Contains(results, s => s == GroupInviteStatus.Created);
        Assert.Contains(results, s => s == GroupInviteStatus.DuplicateInvitation);

        await using var context = await _factory!.CreateDbContextAsync();
        int activeCount = await context.GroupJoinRequests
            .CountAsync(g => g.ConversationId == groupId &&
                             g.TargetUserId == target &&
                             (g.Status == "INVITED" ||
                              g.Status == "WAITING_APPROVAL"));
        Assert.Equal(1, activeCount);
    }

    [Fact]
    public async Task Invite_PreservesDirection_InviterAndTarget()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("i");
        long target = await CreateAccountAsync("i2");
        long groupId = await CreateGroupAsync(admin, "g");

        await _groups!.InviteUserAsync(groupId, admin, target);

        await using var context = await _factory!.CreateDbContextAsync();
        var row = await context.GroupJoinRequests
            .SingleAsync(g => g.ConversationId == groupId);

        // BR-09: requested_by = inviter, target_user_id = target —
        // never reordered.
        Assert.Equal(admin, row.RequestedBy);
        Assert.Equal(target, row.TargetUserId);
    }

    [Fact]
    public async Task Invite_UnknownTargetAccount_Rejected()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("j");
        long groupId = await CreateGroupAsync(admin, "g");

        Assert.Equal(GroupInviteStatus.TargetNotFound,
            await _groups!.InviteUserAsync(groupId, admin, long.MaxValue - 1));
    }

    // ------------------------------------------------------------------
    // PRIVATE / soft-deleted rejection (BR-04)
    // ------------------------------------------------------------------

    [Fact]
    public async Task Invite_IntoPrivateConversation_Rejected()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("k");
        long bob = await CreateAccountAsync("k2");
        long target = await CreateAccountAsync("k3");
        long privateId = await CreatePrivateConversationAsync(alice, bob);

        Assert.Equal(GroupInviteStatus.GroupNotFound,
            await _groups!.InviteUserAsync(privateId, alice, target));
    }

    [Fact]
    public async Task Invite_IntoSoftDeletedGroup_Rejected()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("l");
        long target = await CreateAccountAsync("l2");
        long groupId = await CreateGroupAsync(admin, "g");
        await SoftDeleteGroupAsync(groupId);

        Assert.Equal(GroupInviteStatus.GroupNotFound,
            await _groups!.InviteUserAsync(groupId, admin, target));
    }

    // ------------------------------------------------------------------
    // Incoming list (AC-15)
    // ------------------------------------------------------------------

    [Fact]
    public async Task ListIncoming_FiltersByTarget()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("m");
        long target = await CreateAccountAsync("m2");
        long other = await CreateAccountAsync("m3");
        long groupId = await CreateGroupAsync(admin, "shared-group");

        await _groups!.InviteUserAsync(groupId, admin, target);
        await _groups.InviteUserAsync(groupId, admin, other);

        var forTarget = await _groups.ListIncomingInvitationsAsync(target);
        var forOther = await _groups.ListIncomingInvitationsAsync(other);

        var targetRow = Assert.Single(forTarget);
        Assert.Equal(groupId, targetRow.ConversationId);
        Assert.Equal("shared-group", targetRow.GroupName);
        Assert.Equal($"{_tag}_m", targetRow.InviterUsername);
        Assert.Equal("INVITED", targetRow.Status);

        Assert.Single(forOther);
    }

    [Fact]
    public async Task ListIncoming_Empty_Succeeds()
    {
        SkipIfNoDatabase();
        long user = await CreateAccountAsync("n");

        Assert.Empty(await _groups!.ListIncomingInvitationsAsync(user));
    }

    [Fact]
    public async Task ListIncoming_TerminalRowsNotListed()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("o");
        long target = await CreateAccountAsync("o2");
        long groupId = await CreateGroupAsync(admin, "g");

        long invitationId = await InviteAsync(admin, target, groupId);
        await _groups!.RespondToInvitationAsync(invitationId, target, accept: false);

        // The DECLINED row remains in the database (history) but is
        // no longer listed in the inbox.
        await using var context = await _factory!.CreateDbContextAsync();
        Assert.True(await context.GroupJoinRequests
            .AnyAsync(g => g.Id == invitationId && g.Status == "DECLINED"));

        Assert.Empty(await _groups.ListIncomingInvitationsAsync(target));
    }

    // ------------------------------------------------------------------
    // Accept flow (AC-08/09/10)
    // ------------------------------------------------------------------

    [Fact]
    public async Task Accept_TransitionsToWaitingApproval_WithRespondedAt_NoReviewer()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("p");
        long target = await CreateAccountAsync("p2");
        long groupId = await CreateGroupAsync(admin, "g");
        long invitationId = await InviteAsync(admin, target, groupId);

        Assert.Equal(GroupInvitationRespondStatus.Success,
            await _groups!.RespondToInvitationAsync(invitationId, target, accept: true));

        await using var context = await _factory!.CreateDbContextAsync();
        var row = await context.GroupJoinRequests
            .SingleAsync(g => g.Id == invitationId);

        Assert.Equal("WAITING_APPROVAL", row.Status);
        Assert.NotNull(row.RespondedAt);
        Assert.Null(row.ReviewedBy);
        Assert.Null(row.ReviewedAt);
    }

    [Fact]
    public async Task Accept_CreatesNoMembership()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("q");
        long target = await CreateAccountAsync("q2");
        long groupId = await CreateGroupAsync(admin, "g");
        long invitationId = await InviteAsync(admin, target, groupId);

        await _groups!.RespondToInvitationAsync(invitationId, target, accept: true);

        // BR-15: no conversation_members row for the target.
        await using var context = await _factory!.CreateDbContextAsync();
        Assert.False(await context.ConversationMembers
            .AnyAsync(cm => cm.ConversationId == groupId &&
                            cm.AccountId == target));
    }

    [Fact]
    public async Task Accept_WrongTarget_Rejected()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("r");
        long target = await CreateAccountAsync("r2");
        long intruder = await CreateAccountAsync("r3");
        long groupId = await CreateGroupAsync(admin, "g");
        long invitationId = await InviteAsync(admin, target, groupId);

        Assert.Equal(GroupInvitationRespondStatus.NotFound,
            await _groups!.RespondToInvitationAsync(invitationId, intruder, accept: true));

        // The invitation is untouched.
        await using var context = await _factory!.CreateDbContextAsync();
        var row = await context.GroupJoinRequests
            .SingleAsync(g => g.Id == invitationId);
        Assert.Equal("INVITED", row.Status);
    }

    [Fact]
    public async Task Accept_RepeatedResponse_Rejected()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("s");
        long target = await CreateAccountAsync("s2");
        long groupId = await CreateGroupAsync(admin, "g");
        long invitationId = await InviteAsync(admin, target, groupId);

        Assert.Equal(GroupInvitationRespondStatus.Success,
            await _groups!.RespondToInvitationAsync(invitationId, target, accept: true));

        // Second response (accept or decline) hits a non-INVITED row.
        Assert.Equal(GroupInvitationRespondStatus.InvalidState,
            await _groups.RespondToInvitationAsync(invitationId, target, accept: true));
        Assert.Equal(GroupInvitationRespondStatus.InvalidState,
            await _groups.RespondToInvitationAsync(invitationId, target, accept: false));
    }

    [Fact]
    public async Task Accept_UnknownInvitation_NotFound()
    {
        SkipIfNoDatabase();
        long target = await CreateAccountAsync("t");

        Assert.Equal(GroupInvitationRespondStatus.NotFound,
            await _groups!.RespondToInvitationAsync(999_999_999, target, accept: true));
    }

    // ------------------------------------------------------------------
    // Decline flow (AC-11/12)
    // ------------------------------------------------------------------

    [Fact]
    public async Task Decline_TransitionsToDeclined_AndRemainsInHistory()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("u");
        long target = await CreateAccountAsync("u2");
        long groupId = await CreateGroupAsync(admin, "g");
        long invitationId = await InviteAsync(admin, target, groupId);

        Assert.Equal(GroupInvitationRespondStatus.Success,
            await _groups!.RespondToInvitationAsync(invitationId, target, accept: false));

        await using var context = await _factory!.CreateDbContextAsync();
        var row = await context.GroupJoinRequests
            .SingleAsync(g => g.Id == invitationId);

        Assert.Equal("DECLINED", row.Status);
        Assert.NotNull(row.RespondedAt);
        Assert.Null(row.ReviewedBy);
        Assert.Null(row.ReviewedAt);

        // BR-13: the row is preserved as history (not deleted).
        Assert.Equal(1, await context.GroupJoinRequests
            .CountAsync(g => g.Id == invitationId));
    }

    // ------------------------------------------------------------------
    // Concurrency: accept vs decline (requirement 18)
    // ------------------------------------------------------------------

    [Fact]
    public async Task Respond_ConcurrentAcceptAndDecline_ExactlyOneWins()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("v");
        long target = await CreateAccountAsync("v2");
        long groupId = await CreateGroupAsync(admin, "g");
        long invitationId = await InviteAsync(admin, target, groupId);

        // The conditional UPDATE (guarded on status = 'INVITED') lets
        // exactly one response win; the loser observes 0 affected
        // rows and maps to InvalidState.
        var acceptTask = _groups!.RespondToInvitationAsync(invitationId, target, accept: true);
        var declineTask = _groups.RespondToInvitationAsync(invitationId, target, accept: false);
        var results = await Task.WhenAll(acceptTask, declineTask);

        Assert.Contains(results, s => s == GroupInvitationRespondStatus.Success);
        Assert.Contains(results, s => s == GroupInvitationRespondStatus.InvalidState);

        await using var context = await _factory!.CreateDbContextAsync();
        var row = await context.GroupJoinRequests
            .SingleAsync(g => g.Id == invitationId);

        Assert.True(row.Status is "WAITING_APPROVAL" or "DECLINED");
        Assert.NotNull(row.RespondedAt);
    }

    // ------------------------------------------------------------------
    // Regression (requirements 21/22)
    // ------------------------------------------------------------------

    [Fact]
    public async Task PrivateMessaging_StillWorks_AfterInvitations()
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

    [Fact]
    public async Task GroupCreation_StillWorks_AfterInvitations()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("x");

        var (status, group) = await _groups!.CreateGroupAsync(admin, "regression");
        Assert.Equal(GroupCreationStatus.Created, status);
        Assert.NotNull(group);
        _conversationIds.Add(group!.ConversationId);

        Assert.Equal("ADMIN", await _groups.GetActiveMemberRoleAsync(
            group.ConversationId, admin));
    }

    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    private async Task<long> InviteAsync(
        long inviterId, long targetId, long groupId)
    {
        Assert.Equal(GroupInviteStatus.Created,
            await _groups!.InviteUserAsync(groupId, inviterId, targetId));

        await using var context = await _factory!.CreateDbContextAsync();
        var row = await context.GroupJoinRequests
            .SingleAsync(g => g.ConversationId == groupId &&
                              g.TargetUserId == targetId);
        return row.Id;
    }

    private sealed class GroupInvitationSkipException : Exception
    {
        public GroupInvitationSkipException(string reason) : base(reason) { }
    }

    private sealed class GroupInvitationDbContextFactoryStub
        : IDbContextFactory<ChatDbContext>
    {
        private readonly string _cs;
        public GroupInvitationDbContextFactoryStub(string cs) => _cs = cs;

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
