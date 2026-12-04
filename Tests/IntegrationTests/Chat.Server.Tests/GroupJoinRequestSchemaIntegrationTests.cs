using Chat.Server.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Chat.Server.Tests;

/// <summary>
/// M2-T4 schema integration tests against real PostgreSQL
/// (securechat_test). Verifies group_join_requests invariants:
/// status check, no self-invite, review-field consistency, one
/// active request per (conversation, target), FK behavior, and
/// preservation of existing membership history. Skipped when
/// CHATAPP_TEST_DB is not set. Synthetic data only.
/// </summary>
public sealed class GroupJoinRequestSchemaIntegrationTests : IAsyncLifetime
{
    private const string EnvVar = "CHATAPP_TEST_DB";

    private readonly string? _connectionString = Environment.GetEnvironmentVariable(EnvVar);
    private DbContextFactoryStub? _factory;

    private readonly string _tag = "m2t4_" + Guid.NewGuid().ToString("N")[..8];
    private readonly List<long> _accountIds = [];
    private readonly List<long> _conversationIds = [];

    public Task InitializeAsync()
    {
        if (_connectionString is not null)
            _factory = new DbContextFactoryStub(_connectionString);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        if (_factory is null)
            return;

        // FK-safe cleanup: join requests → members → conversations → accounts.
        await using var context = _factory.CreateDbContext();
        var conversationIds = _conversationIds.ToList();
        var accountIds = _accountIds.ToList();

        var requests = await context.GroupJoinRequests
            .Where(g => conversationIds.Contains(g.ConversationId) || accountIds.Contains(g.TargetUserId))
            .ToListAsync();
        context.GroupJoinRequests.RemoveRange(requests);

        var members = await context.ConversationMembers
            .Where(cm => conversationIds.Contains(cm.ConversationId) || accountIds.Contains(cm.AccountId))
            .ToListAsync();
        context.ConversationMembers.RemoveRange(members);

        var conversations = await context.Conversations
            .Where(c => conversationIds.Contains(c.Id))
            .ToListAsync();
        context.Conversations.RemoveRange(conversations);

        await context.SaveChangesAsync();

        await using var context2 = _factory.CreateDbContext();
        var accounts = await context2.Accounts
            .Where(a => accountIds.Contains(a.Id))
            .ToListAsync();
        context2.Accounts.RemoveRange(accounts);
        await context2.SaveChangesAsync();
    }

    private void SkipIfNoDatabase()
    {
        if (_connectionString is null)
            throw new SkipException($"{EnvVar} not set; PostgreSQL integration tests skipped.");
    }

    private async Task<long> CreateAccountAsync(string name)
    {
        await using var context = _factory!.CreateDbContext();
        var account = new AccountEntity
        {
            Username = name,
            NormalizedUsername = name.ToUpperInvariant(),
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

    private async Task<ConversationEntity> CreateGroupAsync(long creatorId, string name)
    {
        await using var context = _factory!.CreateDbContext();
        var conversation = new ConversationEntity
        {
            Type = "GROUP",
            Name = name,
            CreatedByAccountId = creatorId,
            CreatedAt = DateTimeOffset.UtcNow
        };
        context.Conversations.Add(conversation);
        await context.SaveChangesAsync();
        _conversationIds.Add(conversation.Id);
        return conversation;
    }

    private async Task AddMemberAsync(long conversationId, long accountId, string role)
    {
        await using var context = _factory.CreateDbContext();
        context.ConversationMembers.Add(new ConversationMemberEntity
        {
            ConversationId = conversationId,
            AccountId = accountId,
            Role = role,
            JoinedAt = DateTimeOffset.UtcNow
        });
        await context.SaveChangesAsync();
    }

    private async Task<GroupJoinRequestEntity> CreateRequestAsync(
        long conversationId, long targetUserId, long requestedBy,
        string status = "INVITED",
        DateTimeOffset? respondedAt = null,
        long? reviewedBy = null,
        DateTimeOffset? reviewedAt = null,
        bool shareAllHistory = false)
    {
        await using var context = _factory.CreateDbContext();
        var request = new GroupJoinRequestEntity
        {
            ConversationId = conversationId,
            TargetUserId = targetUserId,
            RequestedBy = requestedBy,
            Status = status,
            RespondedAt = respondedAt,
            ReviewedBy = reviewedBy,
            ReviewedAt = reviewedAt,
            ShareAllHistory = shareAllHistory,
            CreatedAt = DateTimeOffset.UtcNow
        };
        context.GroupJoinRequests.Add(request);
        await context.SaveChangesAsync();
        return request;
    }

    // ---- basic persistence ----

    [Fact]
    public async Task GroupJoinRequest_Invited_Succeeds()
    {
        SkipIfNoDatabase();
        var admin = await CreateAccountAsync($"{_tag}_a");
        var target = await CreateAccountAsync($"{_tag}_b");
        var group = await CreateGroupAsync(admin, $"g-{_tag}_1");

        var request = await CreateRequestAsync(group.Id, target, admin);

        Assert.NotEqual(0, request.Id);
        Assert.Equal("INVITED", request.Status);
        Assert.Null(request.RespondedAt);
        Assert.Null(request.ReviewedBy);
        Assert.Null(request.ReviewedAt);
        Assert.False(request.ShareAllHistory);
    }

    [Fact]
    public async Task GroupJoinRequest_AllStatuses_AcceptedByCheckConstraint()
    {
        SkipIfNoDatabase();
        var admin = await CreateAccountAsync($"{_tag}_c");
        var target = await CreateAccountAsync($"{_tag}_d");
        var group = await CreateGroupAsync(admin, $"g-{_tag}_2");

        // INVITED and WAITING_APPROVAL are active states.
        var invited = await CreateRequestAsync(group.Id, target, admin, status: "INVITED");
        Assert.Equal("INVITED", invited.Status);

        // Terminal states need matching review fields; DECLINED is the
        // target's own decision so review fields stay NULL.
        var declined = await CreateRequestAsync(group.Id, target, admin,
            status: "DECLINED", respondedAt: DateTimeOffset.UtcNow);
        Assert.Equal("DECLINED", declined.Status);

        var cancelled = await CreateRequestAsync(group.Id, target, admin, status: "CANCELLED");
        Assert.Equal("CANCELLED", cancelled.Status);

        var approved = await CreateRequestAsync(group.Id, target, admin,
            status: "APPROVED",
            respondedAt: DateTimeOffset.UtcNow.AddMinutes(-1),
            reviewedBy: admin,
            reviewedAt: DateTimeOffset.UtcNow,
            shareAllHistory: true);
        Assert.Equal("APPROVED", approved.Status);
        Assert.True(approved.ShareAllHistory);
    }

    [Fact]
    public async Task GroupJoinRequest_InvalidStatus_Rejected()
    {
        SkipIfNoDatabase();
        var admin = await CreateAccountAsync($"{_tag}_e");
        var target = await CreateAccountAsync($"{_tag}_f");
        var group = await CreateGroupAsync(admin, $"g-{_tag}_3");

        await Assert.ThrowsAsync<DbUpdateException>(
            () => CreateRequestAsync(group.Id, target, admin, status: "MAYBE"));
    }

    // ---- business rules ----

    [Fact]
    public async Task GroupJoinRequest_SelfInvite_Rejected()
    {
        SkipIfNoDatabase();
        var admin = await CreateAccountAsync($"{_tag}_g");
        var group = await CreateGroupAsync(admin, $"g-{_tag}_4");

        // requested_by = target_user_id violates CK_group_join_requests_no_self.
        await Assert.ThrowsAsync<DbUpdateException>(
            () => CreateRequestAsync(group.Id, admin, admin));
    }

    [Fact]
    public async Task GroupJoinRequest_DuplicateActiveInvitation_Rejected()
    {
        SkipIfNoDatabase();
        var admin = await CreateAccountAsync($"{_tag}_h");
        var target = await CreateAccountAsync($"{_tag}_i");
        var group = await CreateGroupAsync(admin, $"g-{_tag}_5");

        await CreateRequestAsync(group.Id, target, admin, status: "INVITED");

        // Second INVITED for same (conversation, target) violates
        // UX_group_join_requests_active.
        await Assert.ThrowsAsync<DbUpdateException>(
            () => CreateRequestAsync(group.Id, target, admin, status: "INVITED"));
    }

    [Fact]
    public async Task GroupJoinRequest_WaitingApproval_BlocksNewInvitation()
    {
        SkipIfNoDatabase();
        var admin = await CreateAccountAsync($"{_tag}_j");
        var target = await CreateAccountAsync($"{_tag}_k");
        var group = await CreateGroupAsync(admin, $"g-{_tag}_6");

        await CreateRequestAsync(group.Id, target, admin,
            status: "WAITING_APPROVAL", respondedAt: DateTimeOffset.UtcNow);

        // WAITING_APPROVAL is still an active state — a new INVITED
        // for the same pair must be rejected.
        await Assert.ThrowsAsync<DbUpdateException>(
            () => CreateRequestAsync(group.Id, target, admin, status: "INVITED"));
    }

    [Fact]
    public async Task GroupJoinRequest_TerminalStatus_AllowsNewInvitation()
    {
        SkipIfNoDatabase();
        var admin = await CreateAccountAsync($"{_tag}_l");
        var target = await CreateAccountAsync($"{_tag}_m");
        var group = await CreateGroupAsync(admin, $"g-{_tag}_7");

        var declined = await CreateRequestAsync(group.Id, target, admin,
            status: "DECLINED", respondedAt: DateTimeOffset.UtcNow);

        // Terminal rows are history; a fresh INVITED is allowed.
        var retry = await CreateRequestAsync(group.Id, target, admin, status: "INVITED");
        Assert.NotEqual(declined.Id, retry.Id);
    }

    [Fact]
    public async Task GroupJoinRequest_SameTargetDifferentGroups_BothAllowed()
    {
        SkipIfNoDatabase();
        var admin = await CreateAccountAsync($"{_tag}_n");
        var target = await CreateAccountAsync($"{_tag}_o");
        var group1 = await CreateGroupAsync(admin, $"g-{_tag}_8a");
        var group2 = await CreateGroupAsync(admin, $"g-{_tag}_8b");

        var r1 = await CreateRequestAsync(group1.Id, target, admin);
        var r2 = await CreateRequestAsync(group2.Id, target, admin);

        Assert.NotEqual(r1.Id, r2.Id);
    }

    [Fact]
    public async Task GroupJoinRequest_Approved_RequiresReviewerAndTimestamp()
    {
        SkipIfNoDatabase();
        var admin = await CreateAccountAsync($"{_tag}_p");
        var target = await CreateAccountAsync($"{_tag}_q");
        var group = await CreateGroupAsync(admin, $"g-{_tag}_9");

        // APPROVED without reviewed_by/reviewed_at violates
        // CK_group_join_requests_review.
        await Assert.ThrowsAsync<DbUpdateException>(
            () => CreateRequestAsync(group.Id, target, admin, status: "APPROVED"));
    }

    [Fact]
    public async Task GroupJoinRequest_Rejected_RequiresReviewerAndTimestamp()
    {
        SkipIfNoDatabase();
        var admin = await CreateAccountAsync($"{_tag}_r");
        var target = await CreateAccountAsync($"{_tag}_s");
        var group = await CreateGroupAsync(admin, $"g-{_tag}_10");

        await Assert.ThrowsAsync<DbUpdateException>(
            () => CreateRequestAsync(group.Id, target, admin, status: "REJECTED"));
    }

    [Fact]
    public async Task GroupJoinRequest_NonAdminTerminalStatus_MustNotCarryReviewer()
    {
        SkipIfNoDatabase();
        var admin = await CreateAccountAsync($"{_tag}_t");
        var target = await CreateAccountAsync($"{_tag}_u");
        var group = await CreateGroupAsync(admin, $"g-{_tag}_11");

        // DECLINED is the target's own decision; review fields must be
        // NULL (CK_group_join_requests_review).
        await Assert.ThrowsAsync<DbUpdateException>(
            () => CreateRequestAsync(group.Id, target, admin,
                status: "DECLINED", reviewedBy: admin, reviewedAt: DateTimeOffset.UtcNow));
    }

    [Fact]
    public async Task GroupJoinRequest_ShareAllHistory_Persisted()
    {
        SkipIfNoDatabase();
        var admin = await CreateAccountAsync($"{_tag}_v");
        var target = await CreateAccountAsync($"{_tag}_w");
        var group = await CreateGroupAsync(admin, $"g-{_tag}_12");

        var approvedAt = DateTimeOffset.UtcNow;
        var approved = await CreateRequestAsync(group.Id, target, admin,
            status: "APPROVED",
            respondedAt: approvedAt.AddMinutes(-1),
            reviewedBy: admin,
            reviewedAt: approvedAt,
            shareAllHistory: true);

        await using var context = _factory.CreateDbContext();
        var stored = await context.GroupJoinRequests.SingleAsync(g => g.Id == approved.Id);
        Assert.True(stored.ShareAllHistory);
        Assert.Equal(admin, stored.ReviewedBy);
        // timestamptz stores microsecond precision; compare with tolerance.
        Assert.True(Math.Abs((stored.ReviewedAt!.Value - approvedAt).TotalMilliseconds) < 1);
    }

    // ---- foreign keys ----

    [Fact]
    public async Task GroupJoinRequest_ConversationFk_Cascade_RemovesRequests()
    {
        SkipIfNoDatabase();
        var admin = await CreateAccountAsync($"{_tag}_x");
        var target = await CreateAccountAsync($"{_tag}_y");
        var group = await CreateGroupAsync(admin, $"g-{_tag}_13");
        await CreateRequestAsync(group.Id, target, admin);

        await using var context = _factory.CreateDbContext();
        var tracked = await context.Conversations.SingleAsync(c => c.Id == group.Id);
        context.Conversations.Remove(tracked);
        await context.SaveChangesAsync();

        var remaining = await context.GroupJoinRequests
            .CountAsync(g => g.ConversationId == group.Id);
        Assert.Equal(0, remaining);
    }

    [Fact]
    public async Task GroupJoinRequest_TargetAccountFk_Restrict_PreventsAccountDeletion()
    {
        SkipIfNoDatabase();
        var admin = await CreateAccountAsync($"{_tag}_z");
        var target = await CreateAccountAsync($"{_tag}_z2");
        var group = await CreateGroupAsync(admin, $"g-{_tag}_14");
        await CreateRequestAsync(group.Id, target, admin);

        await using var context = _factory.CreateDbContext();
        var account = await context.Accounts.SingleAsync(a => a.Id == target);
        context.Accounts.Remove(account);
        await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
    }

    [Fact]
    public async Task GroupJoinRequest_ReviewerAccountFk_Restrict_PreventsAccountDeletion()
    {
        SkipIfNoDatabase();
        var admin = await CreateAccountAsync($"{_tag}_z3");
        var target = await CreateAccountAsync($"{_tag}_z4");
        var group = await CreateGroupAsync(admin, $"g-{_tag}_15");
        await CreateRequestAsync(group.Id, target, admin,
            status: "APPROVED",
            respondedAt: DateTimeOffset.UtcNow.AddMinutes(-1),
            reviewedBy: admin,
            reviewedAt: DateTimeOffset.UtcNow);

        await using var context = _factory.CreateDbContext();
        var account = await context.Accounts.SingleAsync(a => a.Id == admin);
        context.Accounts.Remove(account);
        await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
    }

    // ---- existing data preservation ----

    [Fact]
    public async Task ExistingMembershipHistory_Preserved_AlongsideJoinRequests()
    {
        SkipIfNoDatabase();
        var admin = await CreateAccountAsync($"{_tag}_z5");
        var target = await CreateAccountAsync($"{_tag}_z6");
        var group = await CreateGroupAsync(admin, $"g-{_tag}_16");

        // Membership history: join, leave, re-join.
        await using (var context = _factory.CreateDbContext())
        {
            context.ConversationMembers.Add(new ConversationMemberEntity
            {
                ConversationId = group.Id, AccountId = admin, Role = "ADMIN",
                JoinedAt = DateTimeOffset.UtcNow.AddMinutes(-10),
                LeftAt = DateTimeOffset.UtcNow.AddMinutes(-5)
            });
            context.ConversationMembers.Add(new ConversationMemberEntity
            {
                ConversationId = group.Id, AccountId = admin, Role = "ADMIN",
                JoinedAt = DateTimeOffset.UtcNow
            });
            await context.SaveChangesAsync();
        }

        // A join request for another user coexists with the history.
        await CreateRequestAsync(group.Id, target, admin, status: "INVITED");

        await using var verify = _factory.CreateDbContext();
        var memberships = await verify.ConversationMembers
            .Where(cm => cm.ConversationId == group.Id && cm.AccountId == admin)
            .OrderBy(cm => cm.JoinedAt)
            .ToListAsync();
        Assert.Equal(2, memberships.Count);
        Assert.NotNull(memberships[0].LeftAt);
        Assert.Null(memberships[1].LeftAt);

        var requests = await verify.GroupJoinRequests
            .CountAsync(g => g.ConversationId == group.Id);
        Assert.Equal(1, requests);
    }

    [Fact]
    public async Task LegacyMessages_Preserved_AfterMigration()
    {
        SkipIfNoDatabase();

        // The 2 legacy Global Chat rows (conversation_id NULL) must
        // still exist after the M2-T4 migration.
        await using var context = _factory.CreateDbContext();
        var legacyCount = await context.Messages.CountAsync(m => m.ConversationId == null);
        Assert.True(legacyCount >= 2);
    }

    private sealed class DbContextFactoryStub : IDbContextFactory<ChatDbContext>
    {
        private readonly string _cs;
        public DbContextFactoryStub(string cs) => _cs = cs;

        public ChatDbContext CreateDbContext()
        {
            var options = new DbContextOptionsBuilder<ChatDbContext>()
                .UseNpgsql(_cs)
                .Options;
            return new ChatDbContext(options);
        }

        public Task<ChatDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(CreateDbContext());
    }

    private sealed class SkipException : Exception
    {
        public SkipException(string message) : base(message) { }
    }
}
