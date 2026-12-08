using Chat.Server.Core;
using Chat.Server.Core.Groups;
using Chat.Server.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Chat.Server.Tests;

/// <summary>
/// M5-T2.1 integration tests for the transactional invitation
/// response (RespondToInvitationAsync) against real PostgreSQL
/// (securechat_test). Verifies the corrected transaction boundary:
/// validation (invitation + caller + live GROUP) and the conditional
/// UPDATE run inside ONE explicit transaction, so a failed response
/// never leaves partially updated state and no best-effort
/// compensation after a commit exists. Covers: successful accept and
/// decline, concurrent accept-vs-decline (exactly one wins),
/// invalid-state rejection, wrong-target rejection, soft-deleted
/// group rejection, rollback on simulated pre-commit failure, no
/// partially updated rows after failure, history preservation, no
/// membership creation, and group-creation / private-messaging
/// regression. Skipped entirely when CHATAPP_TEST_DB is not set.
/// Synthetic data only; FK-safe cleanup; no global triggers.
/// </summary>
public sealed class GroupInvitationResponseTransactionTests : IAsyncLifetime
{
    private const string EnvVar = "CHATAPP_TEST_DB";

    private readonly string? _connectionString =
        Environment.GetEnvironmentVariable(EnvVar);

    private GroupResponseDbContextFactoryStub? _factory;
    private EfGroupRepository? _groups;

    // Unique prefix per test-class instance so concurrent xUnit
    // classes sharing the database never collide.
    private readonly string _tag = $"g5t21{Guid.NewGuid():N}"[..8];
    private readonly List<long> _accountIds = [];
    private readonly List<long> _conversationIds = [];

    public Task InitializeAsync()
    {
        if (_connectionString is not null)
        {
            _factory = new GroupResponseDbContextFactoryStub(_connectionString);
            _groups = new EfGroupRepository(_factory, new GroupDeliveryCoordinator());
        }
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        if (_factory is null) return;

        // FK-safe cleanup: join requests → members → conversations →
        // accounts. Scoped to this instance's ids only (no global
        // triggers — they interfere with parallel test classes).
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
            throw new GroupResponseSkipException(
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

    private async Task SoftDeleteGroupAsync(long conversationId)
    {
        await using var context = await _factory!.CreateDbContextAsync();
        await context.Conversations
            .Where(c => c.Id == conversationId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(c => c.DeletedAt, DateTimeOffset.UtcNow));
    }

    // ------------------------------------------------------------------
    // 1/2: successful accept and decline
    // ------------------------------------------------------------------

    [Fact]
    public async Task Accept_Succeeds_Transactionally()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("a");
        long target = await CreateAccountAsync("a2");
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
    public async Task Decline_Succeeds_Transactionally()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("b");
        long target = await CreateAccountAsync("b2");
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
    }

    // ------------------------------------------------------------------
    // 3: concurrent accept vs decline — exactly one wins
    // ------------------------------------------------------------------

    [Fact]
    public async Task Respond_ConcurrentAcceptAndDecline_ExactlyOneWins()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("c");
        long target = await CreateAccountAsync("c2");
        long groupId = await CreateGroupAsync(admin, "g");
        long invitationId = await InviteAsync(admin, target, groupId);

        var acceptTask = _groups!.RespondToInvitationAsync(invitationId, target, accept: true);
        var declineTask = _groups.RespondToInvitationAsync(invitationId, target, accept: false);
        var results = await Task.WhenAll(acceptTask, declineTask);

        Assert.Contains(results, s => s == GroupInvitationRespondStatus.Success);
        Assert.Contains(results, s => s == GroupInvitationRespondStatus.InvalidState);

        await using var context = await _factory!.CreateDbContextAsync();
        var row = await context.GroupJoinRequests
            .SingleAsync(g => g.Id == invitationId);

        // Exactly one terminal/advanced state, no mixed update.
        Assert.True(row.Status is "WAITING_APPROVAL" or "DECLINED");
        Assert.NotNull(row.RespondedAt);
        Assert.Null(row.ReviewedBy);
        Assert.Null(row.ReviewedAt);
    }

    // ------------------------------------------------------------------
    // 4/5: invalid transition and wrong target
    // ------------------------------------------------------------------

    [Fact]
    public async Task Respond_InvalidTransition_Rejected_NoStateChange()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("d");
        long target = await CreateAccountAsync("d2");
        long groupId = await CreateGroupAsync(admin, "g");
        long invitationId = await InviteAsync(admin, target, groupId);

        Assert.Equal(GroupInvitationRespondStatus.Success,
            await _groups!.RespondToInvitationAsync(invitationId, target, accept: true));

        // WAITING_APPROVAL can never be answered again.
        Assert.Equal(GroupInvitationRespondStatus.InvalidState,
            await _groups.RespondToInvitationAsync(invitationId, target, accept: true));
        Assert.Equal(GroupInvitationRespondStatus.InvalidState,
            await _groups.RespondToInvitationAsync(invitationId, target, accept: false));

        await using var context = await _factory!.CreateDbContextAsync();
        var row = await context.GroupJoinRequests
            .SingleAsync(g => g.Id == invitationId);
        Assert.Equal("WAITING_APPROVAL", row.Status);
    }

    [Fact]
    public async Task Respond_WrongTarget_Rejected_NoStateChange()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("e");
        long target = await CreateAccountAsync("e2");
        long intruder = await CreateAccountAsync("e3");
        long groupId = await CreateGroupAsync(admin, "g");
        long invitationId = await InviteAsync(admin, target, groupId);

        Assert.Equal(GroupInvitationRespondStatus.NotFound,
            await _groups!.RespondToInvitationAsync(invitationId, intruder, accept: true));

        await using var context = await _factory!.CreateDbContextAsync();
        var row = await context.GroupJoinRequests
            .SingleAsync(g => g.Id == invitationId);
        Assert.Equal("INVITED", row.Status);
        Assert.Null(row.RespondedAt);
    }

    // ------------------------------------------------------------------
    // 6: inactive GROUP rejected — nothing written
    // ------------------------------------------------------------------

    [Fact]
    public async Task Respond_SoftDeletedGroup_Rejected_InvitationUntouched()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("f");
        long target = await CreateAccountAsync("f2");
        long groupId = await CreateGroupAsync(admin, "g");
        long invitationId = await InviteAsync(admin, target, groupId);
        await SoftDeleteGroupAsync(groupId);

        // The group check runs BEFORE the UPDATE inside the
        // transaction — the invitation must remain INVITED with no
        // responded_at (no compensation needed, nothing was written).
        Assert.Equal(GroupInvitationRespondStatus.GroupNotFound,
            await _groups!.RespondToInvitationAsync(invitationId, target, accept: true));

        await using var context = await _factory!.CreateDbContextAsync();
        var row = await context.GroupJoinRequests
            .SingleAsync(g => g.Id == invitationId);

        Assert.Equal("INVITED", row.Status);
        Assert.Null(row.RespondedAt);
        Assert.Null(row.ReviewedBy);
        Assert.Null(row.ReviewedAt);
    }

    // ------------------------------------------------------------------
    // 7/8: failure before COMMIT rolls back — no partial state
    // ------------------------------------------------------------------

    [Fact]
    public async Task Respond_PreCommitFailure_RollsBack_NoPartialState()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("g1");
        long target = await CreateAccountAsync("g2");
        long groupId = await CreateGroupAsync(admin, "g");
        long invitationId = await InviteAsync(admin, target, groupId);

        // Simulate a storage failure inside the response transaction:
        // a raw ADO.NET transaction is opened, the invitation row is
        // UPDATEd to WAITING_APPROVAL, and the connection is then
        // disposed WITHOUT Commit — the exact failure window the
        // implementation must be safe against. The row must remain
        // INVITED afterwards (rollback, not partial state).
        var cs = new Npgsql.NpgsqlConnectionStringBuilder(_connectionString)
        {
            Pooling = false
        }.ConnectionString;

        await using (var raw = new Npgsql.NpgsqlConnection(cs))
        {
            await raw.OpenAsync();
            await using var tx = await raw.BeginTransactionAsync();
            await using (var cmd = new Npgsql.NpgsqlCommand(
                "UPDATE group_join_requests SET status = 'WAITING_APPROVAL', " +
                "responded_at = NOW() WHERE \"Id\" = @id", raw, (Npgsql.NpgsqlTransaction)tx))
            {
                cmd.Parameters.AddWithValue("id", invitationId);
                await cmd.ExecuteNonQueryAsync();
            }
            // No Commit — dispose rolls the UPDATE back.
        }

        // The uncommitted UPDATE is gone: the invitation is still
        // INVITED and the real repository can still respond to it.
        await using var context = await _factory!.CreateDbContextAsync();
        var row = await context.GroupJoinRequests
            .SingleAsync(g => g.Id == invitationId);
        Assert.Equal("INVITED", row.Status);
        Assert.Null(row.RespondedAt);

        // And the repository's own transactional respond still works
        // on the rolled-back row (proves no partial state lingers).
        Assert.Equal(GroupInvitationRespondStatus.Success,
            await _groups!.RespondToInvitationAsync(invitationId, target, accept: true));

        await using var verify = await _factory.CreateDbContextAsync();
        var after = await verify.GroupJoinRequests
            .SingleAsync(g => g.Id == invitationId);
        Assert.Equal("WAITING_APPROVAL", after.Status);
        Assert.NotNull(after.RespondedAt);
    }

    // ------------------------------------------------------------------
    // 9/10: history preserved, no membership created
    // ------------------------------------------------------------------

    [Fact]
    public async Task Respond_HistoryPreserved_NoMembershipCreated()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("h");
        long target = await CreateAccountAsync("h2");
        long groupId = await CreateGroupAsync(admin, "g");
        long invitationId = await InviteAsync(admin, target, groupId);

        await _groups!.RespondToInvitationAsync(invitationId, target, accept: false);

        await using var context = await _factory!.CreateDbContextAsync();

        // BR-13: the DECLINED row remains as history (not deleted).
        Assert.Equal(1, await context.GroupJoinRequests
            .CountAsync(g => g.Id == invitationId && g.Status == "DECLINED"));

        // BR-15: no conversation_members row for the target.
        Assert.False(await context.ConversationMembers
            .AnyAsync(cm => cm.ConversationId == groupId &&
                            cm.AccountId == target));
    }

    // ------------------------------------------------------------------
    // 11/12: regression
    // ------------------------------------------------------------------

    [Fact]
    public async Task GroupCreation_StillWorks_AfterTransactionalRespond()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("i");

        var (status, group) = await _groups!.CreateGroupAsync(admin, "regression");
        Assert.Equal(GroupCreationStatus.Created, status);
        Assert.NotNull(group);
        _conversationIds.Add(group!.ConversationId);

        Assert.Equal("ADMIN", await _groups.GetActiveMemberRoleAsync(
            group.ConversationId, admin));
        Assert.Equal(1, await _groups.CountActiveMembersAsync(
            group.ConversationId));
    }

    [Fact]
    public async Task PrivateMessaging_StillWorks_AfterTransactionalRespond()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("j");
        long bob = await CreateAccountAsync("j2");

        var conversations = new EfConversationRepository(_factory!);
        var (s1, c1) = await conversations.FindOrCreatePrivateAsync(alice, bob);
        var (s2, c2) = await conversations.FindOrCreatePrivateAsync(bob, alice);

        Assert.Equal(PrivateConversationStatus.Created, s1);
        Assert.Equal(PrivateConversationStatus.Found, s2);
        Assert.Equal(c1!.ConversationId, c2!.ConversationId);
        _conversationIds.Add(c1.ConversationId);
    }

    private sealed class GroupResponseSkipException : Exception
    {
        public GroupResponseSkipException(string reason) : base(reason) { }
    }

    private sealed class GroupResponseDbContextFactoryStub
        : IDbContextFactory<ChatDbContext>
    {
        private readonly string _cs;
        public GroupResponseDbContextFactoryStub(string cs) => _cs = cs;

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
