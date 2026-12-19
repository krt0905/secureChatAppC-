using Chat.Server.Core;
using Chat.Server.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Chat.Server.Tests;

/// <summary>
/// M5-T1 integration tests for group creation against a real
/// PostgreSQL database (securechat_test). Covers the P0 rules:
/// successful creation (GROUP row + creator ADMIN membership),
/// unauthenticated/invalid-name rejection is handler-level (unit
/// tests), creator becomes ADMIN with no OWNER role, multiple-admin
/// schema compatibility, max-50-members policy headroom, atomic
/// rollback (no orphan conversation/membership), GROUP rows carry
/// NULL user_low_id/user_high_id, and PRIVATE messaging regression
/// (find-or-create still works after group creation). Skipped
/// entirely when CHATAPP_TEST_DB is not set. Synthetic data only;
/// cleans up its own rows (FK-safe order).
/// </summary>
public sealed class GroupCreationIntegrationTests : IAsyncLifetime
{
    private const string EnvVar = "CHATAPP_TEST_DB";

    private readonly string? _connectionString =
        Environment.GetEnvironmentVariable(EnvVar);

    private GroupCreationDbContextFactoryStub? _factory;
    private EfGroupRepository? _groups;
    private EfConversationRepository? _conversations;

    // Unique prefix per test-class instance so concurrent xUnit
    // classes sharing the database never collide.
    private readonly string _tag = $"g5t1{Guid.NewGuid():N}"[..8];
    private readonly List<long> _accountIds = [];
    private readonly List<long> _conversationIds = [];

    public Task InitializeAsync()
    {
        if (_connectionString is not null)
        {
            _factory = new GroupCreationDbContextFactoryStub(_connectionString);
            _groups = new EfGroupRepository(_factory, new GroupDeliveryCoordinator());
            _conversations = new EfConversationRepository(_factory);
        }
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        if (_factory is null) return;

        // FK-safe cleanup: social tables first, then messages,
        // then memberships, then conversations, then accounts
        // (same order as ConversationListIntegrationTests).
        await using var context = await _factory.CreateDbContextAsync();
        var accountIds = _accountIds.ToList();
        var conversationIds = _conversationIds.ToList();

        await context.FriendRequests
            .Where(fr => accountIds.Contains(fr.SenderId) ||
                         accountIds.Contains(fr.ReceiverId))
            .ExecuteDeleteAsync();
        await context.Friendships
            .Where(f => accountIds.Contains(f.UserId1) ||
                        accountIds.Contains(f.UserId2))
            .ExecuteDeleteAsync();
        await context.BlockedUsers
            .Where(b => accountIds.Contains(b.BlockerId) ||
                        accountIds.Contains(b.BlockedId))
            .ExecuteDeleteAsync();
        await context.UserProfiles
            .Where(p => accountIds.Contains(p.UserId))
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
            throw new GroupCreationSkipException(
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

    // ------------------------------------------------------------------
    // Successful creation
    // ------------------------------------------------------------------

    [Fact]
    public async Task CreateGroup_Succeeds_AndPersistsGroupRow()
    {
        SkipIfNoDatabase();
        long creator = await CreateAccountAsync("a");

        var (status, group) = await _groups!.CreateGroupAsync(
            creator, $"{_tag} Team");

        Assert.Equal(GroupCreationStatus.Created, status);
        Assert.NotNull(group);
        Assert.Equal($"{_tag} Team", group!.Name);
        Assert.Equal(creator, group.CreatorAccountId);
        _conversationIds.Add(group.ConversationId);

        // The row is readable back as a live GROUP conversation.
        var stored = await _groups.FindGroupByIdAsync(group.ConversationId);
        Assert.NotNull(stored);
        Assert.Equal(group.ConversationId, stored!.ConversationId);
        Assert.Equal($"{_tag} Team", stored.Name);
    }

    [Fact]
    public async Task CreateGroup_TypeIsGroup_AndPairColumnsAreNull()
    {
        SkipIfNoDatabase();
        long creator = await CreateAccountAsync("b");

        var (status, group) = await _groups!.CreateGroupAsync(creator, "g");
        Assert.Equal(GroupCreationStatus.Created, status);
        _conversationIds.Add(group!.ConversationId);

        await using var context = await _factory!.CreateDbContextAsync();
        var row = await context.Conversations
            .SingleAsync(c => c.Id == group.ConversationId);

        Assert.Equal("GROUP", row.Type);
        Assert.Null(context.Entry(row).Property("UserLowId").CurrentValue);
        Assert.Null(context.Entry(row).Property("UserHighId").CurrentValue);
        Assert.Equal(creator, row.CreatedByAccountId);
        Assert.Null(row.DeletedAt);
    }

    // ------------------------------------------------------------------
    // Creator becomes ADMIN; no OWNER role
    // ------------------------------------------------------------------

    [Fact]
    public async Task CreateGroup_CreatorBecomesActiveAdmin()
    {
        SkipIfNoDatabase();
        long creator = await CreateAccountAsync("c");

        var (status, group) = await _groups!.CreateGroupAsync(creator, "g");
        Assert.Equal(GroupCreationStatus.Created, status);
        _conversationIds.Add(group!.ConversationId);

        string? role = await _groups.GetActiveMemberRoleAsync(
            group.ConversationId, creator);

        Assert.Equal("ADMIN", role);

        // Exactly one active member (the creator) after creation.
        Assert.Equal(1, await _groups.CountActiveMembersAsync(
            group.ConversationId));

        await using var context = await _factory!.CreateDbContextAsync();
        var membership = await context.ConversationMembers
            .SingleAsync(cm => cm.ConversationId == group.ConversationId &&
                               cm.AccountId == creator);

        Assert.Null(membership.LeftAt);
        Assert.Equal("ADMIN", membership.Role);
    }

    [Fact]
    public async Task CreateGroup_NoOwnerRole_Possible()
    {
        SkipIfNoDatabase();
        long creator = await CreateAccountAsync("d");

        var (status, group) = await _groups!.CreateGroupAsync(creator, "g");
        Assert.Equal(GroupCreationStatus.Created, status);
        _conversationIds.Add(group!.ConversationId);

        await using var context = await _factory!.CreateDbContextAsync();
        var roles = await context.ConversationMembers
            .Where(cm => cm.ConversationId == group.ConversationId)
            .Select(cm => cm.Role)
            .ToListAsync();

        // Only ADMIN/MEMBER exist; OWNER is impossible
        // (CK_conversation_members_role).
        Assert.DoesNotContain("OWNER", roles);
        Assert.All(roles, r => Assert.Contains(r, new[] { "ADMIN", "MEMBER" }));
    }

    [Fact]
    public async Task CreateGroup_SingleAdmin_SchemaEnforced()
    {
        SkipIfNoDatabase();
        long creator = await CreateAccountAsync("e");
        long second = await CreateAccountAsync("e2");

        var (status, group) = await _groups!.CreateGroupAsync(creator, "g");
        Assert.Equal(GroupCreationStatus.Created, status);
        _conversationIds.Add(group!.ConversationId);

        // Single-ADMIN ownership model: the DB partial unique index
        // UX_conversation_members_single_admin REJECTS a second
        // ACTIVE ADMIN in the same group.
        await Assert.ThrowsAnyAsync<DbUpdateException>(async () =>
            await AddMemberAsync(group.ConversationId, second, "ADMIN"));

        await using var context = await _factory!.CreateDbContextAsync();
        var admins = await context.ConversationMembers
            .Where(cm => cm.ConversationId == group.ConversationId &&
                         cm.Role == "ADMIN" && cm.LeftAt == null)
            .ToListAsync();

        // Exactly ONE active ADMIN remains — the creator.
        Assert.Single(admins);
    }

    // ------------------------------------------------------------------
    // Max group size policy
    // ------------------------------------------------------------------

    [Fact]
    public async Task CreateGroup_Max50ActiveMembers_SchemaCompatible()
    {
        SkipIfNoDatabase();
        long creator = await CreateAccountAsync("f");

        var (status, group) = await _groups!.CreateGroupAsync(creator, "g");
        Assert.Equal(GroupCreationStatus.Created, status);
        _conversationIds.Add(group!.ConversationId);

        // Fill the group to the approved limit of 50 ACTIVE members
        // (creator + 49 MEMBERs) — the schema accepts exactly 50.
        for (int i = 0; i < GroupRules.MaxMembers - 1; i++)
        {
            long memberId = await CreateAccountAsync($"f{i}");
            await AddMemberAsync(group.ConversationId, memberId, "MEMBER");
        }

        Assert.Equal(GroupRules.MaxMembers,
            await _groups!.CountActiveMembersAsync(group.ConversationId));

        // The policy constant matches the approved decision.
        Assert.Equal(50, GroupRules.MaxMembers);
    }

    // ------------------------------------------------------------------
    // Atomicity / no orphans
    // ------------------------------------------------------------------

    [Fact]
    public async Task CreateGroup_UnknownCreator_RollsBack_NoOrphanConversation()
    {
        SkipIfNoDatabase();

        var (status, group) = await _groups!.CreateGroupAsync(
            long.MaxValue, "orphan-check");

        Assert.Equal(GroupCreationStatus.CreatorNotFound, status);
        Assert.Null(group);

        // No conversation row was left behind (the transaction rolled
        // back both INSERTs).
        await using var context = await _factory!.CreateDbContextAsync();
        bool orphan = await context.Conversations
            .AnyAsync(c => c.Type == "GROUP" && c.Name == "orphan-check" &&
                           c.CreatedByAccountId == null);
        Assert.False(orphan);
    }

    [Fact]
    public async Task CreateGroup_InvalidName_PersistsNothing()
    {
        SkipIfNoDatabase();
        long creator = await CreateAccountAsync("h");

        var (status, group) = await _groups!.CreateGroupAsync(creator, "   ");

        Assert.Equal(GroupCreationStatus.InvalidName, status);
        Assert.Null(group);

        await using var context = await _factory!.CreateDbContextAsync();
        int count = await context.Conversations
            .CountAsync(c => c.CreatedByAccountId == creator &&
                             c.Type == "GROUP");
        Assert.Equal(0, count);
    }

    // ------------------------------------------------------------------
    // PRIVATE messaging regression
    // ------------------------------------------------------------------

    [Fact]
    public async Task PrivateFindOrCreate_StillWorks_AfterGroupCreation()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("i");
        long bob = await CreateAccountAsync("i2");

        // Create a group first.
        var (status, group) = await _groups!.CreateGroupAsync(alice, "g");
        Assert.Equal(GroupCreationStatus.Created, status);
        _conversationIds.Add(group!.ConversationId);

        // The PRIVATE find-or-create path is unaffected: same pair
        // twice yields the SAME conversation, distinct from the group.
        var (s1, c1) = await _conversations!.FindOrCreatePrivateAsync(alice, bob);
        var (s2, c2) = await _conversations.FindOrCreatePrivateAsync(bob, alice);

        Assert.Equal(PrivateConversationStatus.Created, s1);
        Assert.Equal(PrivateConversationStatus.Found, s2);
        Assert.Equal(c1!.ConversationId, c2!.ConversationId);
        Assert.NotEqual(group.ConversationId, c1.ConversationId);
        _conversationIds.Add(c1.ConversationId);

        await using var context = await _factory!.CreateDbContextAsync();
        var privateRow = await context.Conversations
            .SingleAsync(c => c.Id == c1.ConversationId);
        Assert.Equal("PRIVATE", privateRow.Type);
    }

    [Fact]
    public async Task FindGroupById_PrivateOrMissing_ReturnsNull()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("j");
        long bob = await CreateAccountAsync("j2");

        var (_, priv) = await _conversations!.FindOrCreatePrivateAsync(alice, bob);
        _conversationIds.Add(priv!.ConversationId);

        // A PRIVATE conversation is not a GROUP conversation.
        Assert.Null(await _groups!.FindGroupByIdAsync(priv.ConversationId));

        // A nonexistent id is not a GROUP conversation either.
        Assert.Null(await _groups.FindGroupByIdAsync(long.MaxValue - 1));
    }

    // ------------------------------------------------------------------
    // R7-05 (G05/G10): the created group is returned by groups.list
    // immediately after creation — the sidebar's data source.
    // ------------------------------------------------------------------

    [Fact]
    public async Task CreatedGroup_AppearsInListActiveGroups_Immediately()
    {
        SkipIfNoDatabase();
        long creator = await CreateAccountAsync("k");
        long member = await CreateAccountAsync("k2");

        var (status, group) = await _groups!.CreateGroupAsync(creator, "gvis");
        Assert.Equal(GroupCreationStatus.Created, status);
        _conversationIds.Add(group!.ConversationId);

        // Creator sees the group in groups.list with the ADMIN role —
        // immediately, with NO delay/retry.
        var creatorGroups = await _groups.ListActiveGroupsAsync(creator);
        var listed = creatorGroups.SingleOrDefault(
            g => g.ConversationId == group.ConversationId);
        Assert.NotNull(listed);
        Assert.Equal("gvis", listed!.Name);
        Assert.Equal("ADMIN", listed.Role);

        // A selected member (added via the direct-add path) also sees
        // it immediately (G09).
        var add = await _groups.AddMemberAsync(
            group.ConversationId, creator, member);
        Assert.Equal(GroupManagementOutcome.Success, add);

        var memberGroups = await _groups.ListActiveGroupsAsync(member);
        Assert.Contains(memberGroups,
            g => g.ConversationId == group.ConversationId);

        // G10: a repeated refresh (list again) does NOT remove it.
        var refreshed = await _groups.ListActiveGroupsAsync(creator);
        Assert.Contains(refreshed,
            g => g.ConversationId == group.ConversationId);
    }

    [Fact]
    public async Task CreatedGroup_HiddenByUser_DisappearsFromList_UntilNewMessage()
    {
        SkipIfNoDatabase();
        long creator = await CreateAccountAsync("l");

        var (status, group) = await _groups!.CreateGroupAsync(creator, "ghide2");
        Assert.Equal(GroupCreationStatus.Created, status);
        _conversationIds.Add(group!.ConversationId);

        // R7-04 parity: hiding the created group removes it from the
        // caller's groups.list (the sidebar data source).
        Assert.True(await _conversations!.HideConversationAsync(
            group.ConversationId, creator));

        var afterHide = await _groups.ListActiveGroupsAsync(creator);
        Assert.DoesNotContain(afterHide,
            g => g.ConversationId == group.ConversationId);

        // The group itself is NOT deleted — memberships intact.
        Assert.NotNull(await _groups.FindGroupByIdAsync(group.ConversationId));
        Assert.Equal(1, await _groups.CountActiveMembersAsync(group.ConversationId));
    }

    private sealed class GroupCreationSkipException : Exception
    {
        public GroupCreationSkipException(string reason) : base(reason) { }
    }

    private sealed class GroupCreationDbContextFactoryStub
        : IDbContextFactory<ChatDbContext>
    {
        private readonly string _cs;
        public GroupCreationDbContextFactoryStub(string cs) => _cs = cs;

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
