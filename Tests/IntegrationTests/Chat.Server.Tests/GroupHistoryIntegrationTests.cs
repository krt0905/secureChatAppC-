using Chat.Server.Core;
using Chat.Server.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Chat.Server.Tests;

/// <summary>
/// M5-T5 integration tests for group history against a real
/// PostgreSQL database (securechat_test). Covers the P0 rules at the
/// repository + authorization-data level: active ADMIN/MEMBER access,
/// non-member and former member rejection (no active membership →
/// null boundary), soft-deleted GROUP rejected (FindGroupByIdAsync),
/// PRIVATE conversation rejected, cross-group isolation, the
/// history_access_from boundary (share_all_history=true →
/// group.created_at; false → joined_at; rejoin uses the LATEST
/// interval only), the exact timestamp boundary (inclusive >=),
/// keyset pagination (empty history, partial page, exactly-full final
/// page, multiple pages, no missing/duplicate messages) and PRIVATE +
/// Global Chat regression. Skipped entirely when CHATAPP_TEST_DB is
/// not set. Synthetic data only; cleans up its own rows (FK-safe
/// order).
/// </summary>
public sealed class GroupHistoryIntegrationTests : IAsyncLifetime
{
    private const string EnvVar = "CHATAPP_TEST_DB";

    private readonly string? _connectionString =
        Environment.GetEnvironmentVariable(EnvVar);

    private GroupHistoryDbContextFactoryStub? _factory;
    private EfGroupRepository? _groups;
    private EfMessageRepository? _messages;
    private EfConversationRepository? _conversations;

    // Unique prefix per test-class instance so concurrent xUnit
    // classes sharing the database never collide.
    private readonly string _tag = $"g5t5{Guid.NewGuid():N}"[..8];
    private readonly List<long> _accountIds = [];
    private readonly List<long> _conversationIds = [];

    public Task InitializeAsync()
    {
        if (_connectionString is not null)
        {
            _factory = new GroupHistoryDbContextFactoryStub(_connectionString);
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
            throw new GroupHistorySkipException(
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

    /// <summary>Adds a membership with explicit joined_at and
    /// history_access_from (mirrors the approval write).</summary>
    private async Task AddMemberAsync(
        long conversationId,
        long accountId,
        string role,
        DateTimeOffset joinedAt,
        DateTimeOffset? historyAccessFrom)
    {
        await using var context = await _factory!.CreateDbContextAsync();
        context.ConversationMembers.Add(new ConversationMemberEntity
        {
            ConversationId = conversationId,
            AccountId = accountId,
            Role = role,
            JoinedAt = joinedAt,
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

    private async Task SoftDeleteGroupAsync(long conversationId)
    {
        await using var context = await _factory!.CreateDbContextAsync();
        await context.Conversations
            .Where(c => c.Id == conversationId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(c => c.DeletedAt, DateTimeOffset.UtcNow));
    }

    private async Task<long> SaveGroupMessageAsync(
        long conversationId, long senderId, string text, DateTimeOffset? createdAt = null)
    {
        var saved = await _messages!.SavePrivateAsync(
            conversationId, senderId, Guid.NewGuid(), text);

        Assert.NotNull(saved);

        if (createdAt.HasValue)
        {
            // Pin created_at for boundary tests (the save path uses
            // NOW(); tests that need an exact boundary update it).
            await using var context = await _factory!.CreateDbContextAsync();
            await context.Messages
                .Where(m => m.Id == saved!.Id)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(m => m.CreatedAt, createdAt.Value));
        }

        return saved!.Id;
    }

    /// <summary>
    /// PostgreSQL timestamptz stores MICROSECOND precision while .NET
    /// DateTimeOffset carries 100-ns ticks — Npgsql truncates the last
    /// digit on write. Boundary values must be microsecond-aligned so
    /// round-trip comparisons are exact (see the boundary report in
    /// AgentReport/M5_T5_REPORT.md).
    /// </summary>
    private static DateTimeOffset TruncateToMicroseconds(DateTimeOffset value) =>
        new(value.Ticks - value.Ticks % 10, value.Offset);

    // ------------------------------------------------------------------
    // Authorization data (active membership → boundary)
    // ------------------------------------------------------------------

    [Fact]
    public async Task ActiveAdmin_CreatorMembership_NullBoundary_FullHistory()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("admin");
        long groupId = await CreateGroupAsync(admin, $"{_tag} full");

        // The creator's membership has history_access_from = NULL.
        var boundary = await _groups!.GetActiveMemberHistoryAccessFromAsync(
            groupId, admin);

        Assert.Null(boundary);

        // Full history: every message is readable.
        long before = await SaveGroupMessageAsync(groupId, admin, "before-anyone");
        var page = await _messages!.GetGroupHistoryAsync(groupId, null, 50, boundary);

        Assert.Contains(page.Page, m => m.Id == before);
    }

    [Fact]
    public async Task ActiveMember_JoinBoundary_ExcludesMessagesBeforeJoin()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("admin2");
        long member = await CreateAccountAsync("member2");
        long groupId = await CreateGroupAsync(admin, $"{_tag} join");

        DateTimeOffset beforeJoin = DateTimeOffset.UtcNow.AddMinutes(-10);
        DateTimeOffset joinedAt = TruncateToMicroseconds(
            DateTimeOffset.UtcNow.AddMinutes(-5));

        long msgBefore = await SaveGroupMessageAsync(
            groupId, admin, "before join", beforeJoin);

        await AddMemberAsync(groupId, member, "MEMBER", joinedAt, joinedAt);

        long msgAfter = await SaveGroupMessageAsync(groupId, member, "after join");

        var boundary = await _groups!.GetActiveMemberHistoryAccessFromAsync(
            groupId, member);
        Assert.Equal(joinedAt, boundary);

        var page = await _messages!.GetGroupHistoryAsync(
            groupId, null, 50, boundary);

        // Messages before join are excluded; after join included.
        Assert.DoesNotContain(page.Page, m => m.Id == msgBefore);
        Assert.Contains(page.Page, m => m.Id == msgAfter);
        Assert.Equal("after join", page.Page.Single().Text);
    }

    [Fact]
    public async Task ExactTimestampBoundary_Inclusive_MessageAtBoundaryIncluded()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("admin3");
        long member = await CreateAccountAsync("member3");
        long groupId = await CreateGroupAsync(admin, $"{_tag} exact");

        DateTimeOffset joinedAt = new(2026, 6, 15, 12, 0, 0, TimeSpan.Zero);

        // A message EXACTLY at the boundary (same instant, microsecond
        // precision preserved by timestamptz) must be INCLUDED — the
        // approved rule is inclusive (created_at >= history_access_from).
        long atBoundary = await SaveGroupMessageAsync(
            groupId, admin, "exactly at boundary", joinedAt);

        long beforeBoundary = await SaveGroupMessageAsync(
            groupId, admin, "one microsecond before",
            joinedAt.AddTicks(-1));

        await AddMemberAsync(groupId, member, "MEMBER", joinedAt, joinedAt);

        var boundary = await _groups!.GetActiveMemberHistoryAccessFromAsync(
            groupId, member);

        var page = await _messages!.GetGroupHistoryAsync(
            groupId, null, 50, boundary);

        Assert.Contains(page.Page, m => m.Id == atBoundary);
        Assert.DoesNotContain(page.Page, m => m.Id == beforeBoundary);
    }

    [Fact]
    public async Task ShareAllHistoryTrue_BoundaryIsGroupCreatedAt_AllPriorMessagesVisible()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("admin4");
        long member = await CreateAccountAsync("member4");
        long groupId = await CreateGroupAsync(admin, $"{_tag} share");

        // A message sent BEFORE the new member joined.
        long prior = await SaveGroupMessageAsync(groupId, admin, "prior history");

        var group = await _groups!.FindGroupByIdAsync(groupId);
        Assert.NotNull(group);

        // share_all_history=true → history_access_from = group.created_at
        // (decision M5-T3-D02). joined_at is later than created_at.
        await AddMemberAsync(
            groupId, member, "MEMBER",
            group!.CreatedAtUtc.AddMinutes(1),
            group.CreatedAtUtc);

        var boundary = await _groups.GetActiveMemberHistoryAccessFromAsync(
            groupId, member);
        Assert.Equal(group.CreatedAtUtc, boundary);

        var page = await _messages!.GetGroupHistoryAsync(groupId, null, 50, boundary);

        // The prior message IS visible (created_at >= group.created_at).
        Assert.Contains(page.Page, m => m.Id == prior);
    }

    [Fact]
    public async Task Rejoin_UsesLatestIntervalOnly_NoPermissionCombining()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("admin5");
        long member = await CreateAccountAsync("member5");
        long groupId = await CreateGroupAsync(admin, $"{_tag} rejoin");

        // Interval 1: member joined early (old boundary).
        DateTimeOffset firstJoin = DateTimeOffset.UtcNow.AddMinutes(-20);
        await AddMemberAsync(groupId, member, "MEMBER", firstJoin, firstJoin);

        long veryOld = await SaveGroupMessageAsync(
            groupId, admin, "very old message", firstJoin.AddMinutes(-5));

        // Member leaves; interval 1 ends.
        await EndMembershipAsync(groupId, member);

        // Interval 2: rejoin NOW with share_all_history=false → the
        // new boundary is the LATEST joined_at, not the old one.
        DateTimeOffset rejoinAt = TruncateToMicroseconds(
            DateTimeOffset.UtcNow.AddMinutes(-1));
        await AddMemberAsync(groupId, member, "MEMBER", rejoinAt, rejoinAt);

        long recent = await SaveGroupMessageAsync(groupId, admin, "recent message");

        // The ACTIVE membership resolves to the LATEST interval only.
        var boundary = await _groups!.GetActiveMemberHistoryAccessFromAsync(
            groupId, member);
        Assert.Equal(rejoinAt, boundary);

        var page = await _messages!.GetGroupHistoryAsync(groupId, null, 50, boundary);

        // The old-interval message is NOT readable again — previous
        // intervals never combine (decision M5-T3-D02).
        Assert.DoesNotContain(page.Page, m => m.Id == veryOld);
        Assert.Contains(page.Page, m => m.Id == recent);
    }

    [Fact]
    public async Task FormerMember_NoActiveMembership_NullBoundaryMustBeRejected()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("admin6");
        long member = await CreateAccountAsync("member6");
        long groupId = await CreateGroupAsync(admin, $"{_tag} former");

        await AddMemberAsync(
            groupId, member, "MEMBER",
            DateTimeOffset.UtcNow.AddMinutes(-5),
            DateTimeOffset.UtcNow.AddMinutes(-5));

        await EndMembershipAsync(groupId, member);

        // No ACTIVE membership → null boundary. The handler treats
        // null-from-this-method as "no access" (it cross-checks
        // GetActiveMemberRoleAsync); the repository-level contract is
        // that a null boundary means FULL history, so the handler —
        // not the repository — must reject former members.
        var boundary = await _groups!.GetActiveMemberHistoryAccessFromAsync(
            groupId, member);
        Assert.Null(boundary);

        var role = await _groups.GetActiveMemberRoleAsync(groupId, member);
        Assert.Null(role);
    }

    // ------------------------------------------------------------------
    // Live GROUP resolution (handler authorization data)
    // ------------------------------------------------------------------

    [Fact]
    public async Task History_SoftDeletedGroup_FindGroupReturnsNull()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("admin7");
        long groupId = await CreateGroupAsync(admin, $"{_tag} deleted");

        Assert.NotNull(await _groups!.FindGroupByIdAsync(groupId));

        await SoftDeleteGroupAsync(groupId);

        // The handler maps null → generic group_not_found.
        Assert.Null(await _groups.FindGroupByIdAsync(groupId));
    }

    [Fact]
    public async Task History_PrivateConversation_FindGroupReturnsNull()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("alice8");
        long bob = await CreateAccountAsync("bob8");

        var (_, conversation) = await _conversations!.FindOrCreatePrivateAsync(
            alice, bob);
        _conversationIds.Add(conversation!.ConversationId);

        // A PRIVATE conversation is never a GROUP — the handler maps
        // this to the generic group_not_found (no enumeration).
        Assert.Null(await _groups!.FindGroupByIdAsync(
            conversation.ConversationId));
    }

    // ------------------------------------------------------------------
    // Cross-group isolation
    // ------------------------------------------------------------------

    [Fact]
    public async Task CrossGroupIsolation_OtherGroupsMessagesNeverReturned()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("admin9");
        long groupA = await CreateGroupAsync(admin, $"{_tag} A");
        long groupB = await CreateGroupAsync(admin, $"{_tag} B");

        long msgA = await SaveGroupMessageAsync(groupA, admin, "in group A");
        long msgB = await SaveGroupMessageAsync(groupB, admin, "in group B");

        var pageA = await _messages!.GetGroupHistoryAsync(groupA, null, 50, null);

        Assert.Contains(pageA.Page, m => m.Id == msgA);
        Assert.DoesNotContain(pageA.Page, m => m.Id == msgB);

        var pageB = await _messages.GetGroupHistoryAsync(groupB, null, 50, null);

        Assert.Contains(pageB.Page, m => m.Id == msgB);
        Assert.DoesNotContain(pageB.Page, m => m.Id == msgA);
    }

    // ------------------------------------------------------------------
    // Keyset pagination
    // ------------------------------------------------------------------

    [Fact]
    public async Task Pagination_EmptyHistory_SuccessEmptyPage()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("admin10");
        long groupId = await CreateGroupAsync(admin, $"{_tag} empty");

        var page = await _messages!.GetGroupHistoryAsync(groupId, null, 50, null);

        Assert.Empty(page.Page);
        Assert.False(page.HasMore);
    }

    [Fact]
    public async Task Pagination_PartialPage_HasMoreFalse()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("admin11");
        long groupId = await CreateGroupAsync(admin, $"{_tag} partial");

        for (int i = 1; i <= 3; i++)
        {
            await SaveGroupMessageAsync(groupId, admin, $"msg-{i}");
        }

        var page = await _messages.GetGroupHistoryAsync(groupId, null, 50, null);

        Assert.Equal(3, page.Page.Count);
        Assert.False(page.HasMore);
        // Ordered oldest → newest.
        Assert.Equal("msg-1", page.Page[0].Text);
        Assert.Equal("msg-3", page.Page[2].Text);
    }

    [Fact]
    public async Task Pagination_ExactlyFullFinalPage_HasMoreFalse()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("admin12");
        long groupId = await CreateGroupAsync(admin, $"{_tag} exactfull");

        // Exactly 2 messages, page size 2 — the limit+1 probe must
        // report hasMore=false (M4-T5.1 convention).
        await SaveGroupMessageAsync(groupId, admin, "msg-1");
        await SaveGroupMessageAsync(groupId, admin, "msg-2");

        var page = await _messages.GetGroupHistoryAsync(groupId, null, 2, null);

        Assert.Equal(2, page.Page.Count);
        Assert.False(page.HasMore);
    }

    [Fact]
    public async Task Pagination_MultiplePages_NoMissingNoDuplicates()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("admin13");
        long groupId = await CreateGroupAsync(admin, $"{_tag} pages");

        const int total = 5;
        var created = new List<long>();
        for (int i = 1; i <= total; i++)
        {
            created.Add(await SaveGroupMessageAsync(groupId, admin, $"msg-{i}"));
        }

        var seen = new List<long>();
        long? beforeId = null;

        while (true)
        {
            var page = await _messages!.GetGroupHistoryAsync(
                groupId, beforeId, 2, null);

            seen.AddRange(page.Page.Select(m => m.Id));

            if (!page.HasMore)
                break;

            beforeId = page.Page[0].Id;
        }

        // All 5 messages returned exactly once, no missing, no dupes.
        // Each page is ordered oldest → newest, so the concatenated
        // walk is page-wise (not globally) descending.
        Assert.Equal(total, seen.Count);
        Assert.Equal(total, seen.Distinct().Count());
        Assert.Equal(created.ToHashSet(), seen.ToHashSet());
    }

    // ------------------------------------------------------------------
    // Regression: PRIVATE + Global Chat unaffected
    // ------------------------------------------------------------------

    [Fact]
    public async Task Regression_PrivateHistoryStillWorks_AlongsideGroupHistory()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("alice14");
        long bob = await CreateAccountAsync("bob14");
        long groupId = await CreateGroupAsync(alice, $"{_tag} reg1");

        await SaveGroupMessageAsync(groupId, alice, "group text");

        var (_, conversation) = await _conversations!.FindOrCreatePrivateAsync(
            alice, bob);
        _conversationIds.Add(conversation!.ConversationId);

        await _messages!.SavePrivateAsync(
            conversation.ConversationId, alice, Guid.NewGuid(), "private hi");

        // Private history is unchanged (no boundary filter).
        var privatePage = await _messages.GetPrivateHistoryAsync(
            conversation.ConversationId, null, 50);

        Assert.Single(privatePage.Page);
        Assert.Equal("private hi", privatePage.Page[0].Text);

        // Group history is separate.
        var groupPage = await _messages.GetGroupHistoryAsync(groupId, null, 50, null);
        Assert.Single(groupPage.Page);
        Assert.Equal("group text", groupPage.Page[0].Text);
    }

    [Fact]
    public async Task Regression_GlobalChatStillWorks_AlongsideGroupHistory()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("admin15");
        long groupId = await CreateGroupAsync(admin, $"{_tag} reg2");

        await SaveGroupMessageAsync(groupId, admin, "group text");

        var global = await _messages!.SaveAsync(
            $"{_tag}_admin15", "global hello");

        Assert.NotNull(global);

        // Global history still returns ONLY conversation_id IS NULL rows.
        var globalPage = await _messages.GetHistoryAsync(null, 50);
        Assert.Contains(globalPage.Page, m => m.Id == global!.Id);
        Assert.DoesNotContain(globalPage.Page, m => m.Text == "group text");
    }

    private sealed class GroupHistorySkipException : Exception
    {
        public GroupHistorySkipException(string reason) : base(reason) { }
    }

    private sealed class GroupHistoryDbContextFactoryStub
        : IDbContextFactory<ChatDbContext>
    {
        private readonly string _cs;
        public GroupHistoryDbContextFactoryStub(string cs) => _cs = cs;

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
