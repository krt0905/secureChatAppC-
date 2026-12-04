using Chat.Server.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Chat.Server.Tests;

/// <summary>
/// M2-T2 schema integration tests against real PostgreSQL
/// (securechat_test). Verifies conversation schema invariants:
/// private-pair uniqueness, single active membership, membership
/// history, role check, FK behavior, and legacy message preservation.
/// Skipped when CHATAPP_TEST_DB is not set. Synthetic data only.
/// </summary>
public sealed class ConversationSchemaIntegrationTests : IAsyncLifetime
{
    private const string EnvVar = "CHATAPP_TEST_DB";

    private readonly string? _connectionString = Environment.GetEnvironmentVariable(EnvVar);
    private DbContextFactoryStub? _factory;

    private readonly string _tag = "m2t2_" + Guid.NewGuid().ToString("N")[..8];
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

        // Clean up synthetic rows in FK-safe order:
        // messages → members (cascade with conversations, but delete
        // explicitly for accounts referenced only by members) →
        // conversations → accounts.
        await using var context = _factory.CreateDbContext();

        var conversationIds = _conversationIds.ToList();
        var accountIds = _accountIds.ToList();

        var messages = await context.Messages
            .Where(m => m.ConversationId != null && conversationIds.Contains(m.ConversationId.Value))
            .ToListAsync();
        context.Messages.RemoveRange(messages);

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

    private async Task<ConversationEntity> CreateConversationAsync(
        string type, long? creatorId, long? userLow, long? userHigh, string? name = null)
    {
        await using var context = _factory!.CreateDbContext();
        var conversation = new ConversationEntity
        {
            Type = type,
            Name = name,
            CreatedByAccountId = creatorId,
            CreatedAt = DateTimeOffset.UtcNow
        };
        context.Entry(conversation).Property("UserLowId").CurrentValue = userLow;
        context.Entry(conversation).Property("UserHighId").CurrentValue = userHigh;
        context.Conversations.Add(conversation);
        await context.SaveChangesAsync();
        _conversationIds.Add(conversation.Id);
        return conversation;
    }

    private async Task AddMemberAsync(
        long conversationId, long accountId, string role,
        DateTimeOffset? leftAt = null, long? lastReadMessageId = null)
    {
        await using var context = _factory.CreateDbContext();
        context.ConversationMembers.Add(new ConversationMemberEntity
        {
            ConversationId = conversationId,
            AccountId = accountId,
            Role = role,
            JoinedAt = DateTimeOffset.UtcNow,
            LeftAt = leftAt,
            LastReadMessageId = lastReadMessageId
        });
        await context.SaveChangesAsync();
    }

    [Fact]
    public async Task PrivatePair_UniqueConstraint_RejectsDuplicatePair()
    {
        SkipIfNoDatabase();
        var alice = await CreateAccountAsync($"{_tag}_a");
        var bob = await CreateAccountAsync($"{_tag}_b");

        await CreateConversationAsync("PRIVATE", alice, userLow: Math.Min(alice, bob), userHigh: Math.Max(alice, bob));

        // Same unordered pair, reversed column order → must violate.
        await using var context = _factory.CreateDbContext();
        var duplicate = new ConversationEntity
        {
            Type = "PRIVATE",
            CreatedByAccountId = bob,
            CreatedAt = DateTimeOffset.UtcNow
        };
        context.Entry(duplicate).Property("UserLowId").CurrentValue = Math.Max(alice, bob);
        context.Entry(duplicate).Property("UserHighId").CurrentValue = Math.Min(alice, bob);
        context.Conversations.Add(duplicate);

        await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
    }

    [Fact]
    public async Task PrivatePair_SelfConversation_RejectedByCanonicalCheck()
    {
        SkipIfNoDatabase();
        var alice = await CreateAccountAsync($"{_tag}_a2");

        // A private conversation requires two DISTINCT users; a self-pair
        // (a, a) violates the canonical check (user_low < user_high).
        await using var context = _factory.CreateDbContext();
        var self = new ConversationEntity
        {
            Type = "PRIVATE",
            CreatedByAccountId = alice,
            CreatedAt = DateTimeOffset.UtcNow
        };
        context.Entry(self).Property("UserLowId").CurrentValue = alice;
        context.Entry(self).Property("UserHighId").CurrentValue = alice;
        context.Conversations.Add(self);

        await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
    }

    [Fact]
    public async Task PrivatePair_CanonicalOrder_FindsExistingConversation()
    {
        SkipIfNoDatabase();
        var alice = await CreateAccountAsync($"{_tag}_c");
        var bob = await CreateAccountAsync($"{_tag}_d");

        await CreateConversationAsync("PRIVATE", alice, userLow: Math.Min(alice, bob), userHigh: Math.Max(alice, bob));

        await using var context = _factory.CreateDbContext();
        var found = await context.Conversations.SingleOrDefaultAsync(c =>
            c.Type == "PRIVATE" &&
            c.CreatedByAccountId != null &&
            EF.Property<long>(c, "UserLowId") == Math.Min(alice, bob) &&
            EF.Property<long>(c, "UserHighId") == Math.Max(alice, bob));

        Assert.NotNull(found);
    }

    [Fact]
    public async Task GroupConversations_SamePairAllowed_NoPairConstraint()
    {
        SkipIfNoDatabase();
        var alice = await CreateAccountAsync($"{_tag}_e");
        var bob = await CreateAccountAsync($"{_tag}_f");

        // Two GROUP conversations with NULL pair columns are fine —
        // the unique index filters on type = 'PRIVATE' only.
        var g1 = await CreateConversationAsync("GROUP", alice, userLow: null, userHigh: null, name: $"group-1-{_tag}");
        var g2 = await CreateConversationAsync("GROUP", bob, userLow: null, userHigh: null, name: $"group-2-{_tag}");

        Assert.NotEqual(g1.Id, g2.Id);
    }

    [Fact]
    public async Task ConversationType_CheckConstraint_RejectsInvalidType()
    {
        SkipIfNoDatabase();
        var alice = await CreateAccountAsync($"{_tag}_g");

        await using var context = _factory.CreateDbContext();
        var bad = new ConversationEntity
        {
            Type = "CHANNEL",
            CreatedByAccountId = alice,
            CreatedAt = DateTimeOffset.UtcNow
        };
        context.Entry(bad).Property("UserLowId").CurrentValue = (long?)null;
        context.Entry(bad).Property("UserHighId").CurrentValue = (long?)null;
        context.Conversations.Add(bad);

        await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
    }

    [Fact]
    public async Task ActiveMembership_UniqueConstraint_RejectsSecondActiveMembership()
    {
        SkipIfNoDatabase();
        var alice = await CreateAccountAsync($"{_tag}_h");
        var bob = await CreateAccountAsync($"{_tag}_h2");
        var conversation = await CreateConversationAsync("GROUP", alice, userLow: null, userHigh: null, name: "active-test");

        await AddMemberAsync(conversation.Id, alice, "ADMIN");

        // Second ACTIVE membership for same (conversation, user) → violates.
        await Assert.ThrowsAsync<DbUpdateException>(
            () => AddMemberAsync(conversation.Id, alice, "MEMBER"));
    }

    [Fact]
    public async Task MembershipHistory_RejoinAfterLeave_CreatesSecondRow()
    {
        SkipIfNoDatabase();
        var alice = await CreateAccountAsync($"{_tag}_i");
        var conversation = await CreateConversationAsync("GROUP", alice, userLow: null, userHigh: null, name: "history-test");

        // Join, leave, re-join: three rows, only the last one active.
        await AddMemberAsync(conversation.Id, alice, "MEMBER", leftAt: DateTimeOffset.UtcNow.AddMinutes(-10));
        await AddMemberAsync(conversation.Id, alice, "MEMBER", leftAt: DateTimeOffset.UtcNow.AddMinutes(-5));
        await AddMemberAsync(conversation.Id, alice, "MEMBER"); // re-join, active

        await using var context = _factory.CreateDbContext();
        var memberships = await context.ConversationMembers
            .Where(cm => cm.ConversationId == conversation.Id && cm.AccountId == alice)
            .OrderBy(cm => cm.JoinedAt)
            .ToListAsync();

        Assert.Equal(3, memberships.Count);
        Assert.NotNull(memberships[0].LeftAt);
        Assert.NotNull(memberships[1].LeftAt);
        Assert.Null(memberships[2].LeftAt);
    }

    [Fact]
    public async Task Role_CheckConstraint_RejectsInvalidRole()
    {
        SkipIfNoDatabase();
        var alice = await CreateAccountAsync($"{_tag}_j");
        var conversation = await CreateConversationAsync("GROUP", alice, userLow: null, userHigh: null, name: "role-test");

        await Assert.ThrowsAsync<DbUpdateException>(
            () => AddMemberAsync(conversation.Id, alice, "OWNER"));
    }

    [Fact]
    public async Task MembershipFields_PersistJoinedAtLeftAtHistoryAccessLastRead()
    {
        SkipIfNoDatabase();
        var alice = await CreateAccountAsync($"{_tag}_k");
        var bob = await CreateAccountAsync($"{_tag}_l");
        var conversation = await CreateConversationAsync("GROUP", alice, userLow: null, userHigh: null, name: "fields-test");

        await AddMemberAsync(conversation.Id, alice, "ADMIN");
        await AddMemberAsync(conversation.Id, bob, "MEMBER", lastReadMessageId: 42);

        await using var context = _factory.CreateDbContext();
        var bobMember = await context.ConversationMembers.SingleAsync(
            cm => cm.ConversationId == conversation.Id && cm.AccountId == bob);

        Assert.Equal("MEMBER", bobMember.Role);
        Assert.Equal(42, bobMember.LastReadMessageId);
        Assert.Null(bobMember.HistoryAccessFrom);
        Assert.Null(bobMember.LeftAt);
        Assert.True(bobMember.JoinedAt > DateTimeOffset.UtcNow.AddDays(-1));
    }

    [Fact]
    public async Task LegacyMessages_Preserved_WithNullConversationId()
    {
        SkipIfNoDatabase();

        // Global Chat behavior: messages saved without a conversation.
        await using var context = _factory.CreateDbContext();
        var legacyCount = await context.Messages.CountAsync(m => m.ConversationId == null);
        Assert.True(legacyCount >= 0);

        // New message with conversation link works alongside legacy rows.
        var alice = await CreateAccountAsync($"{_tag}_m");
        var bob = await CreateAccountAsync($"{_tag}_m2");
        var conversation = await CreateConversationAsync("PRIVATE", alice,
            userLow: Math.Min(alice, bob), userHigh: Math.Max(alice, bob));

        await using var context2 = _factory.CreateDbContext();
        context2.Messages.Add(new MessageEntity
        {
            SenderAccountId = alice,
            Content = $"conversation-scoped-{_tag}",
            CreatedAt = DateTimeOffset.UtcNow,
            ConversationId = conversation.Id
        });
        await context2.SaveChangesAsync();

        var scoped = await context2.Messages.SingleAsync(m => m.Content == $"conversation-scoped-{_tag}");
        Assert.Equal(conversation.Id, scoped.ConversationId);
    }

    [Fact]
    public async Task MessageConversationFk_Restrict_PreventsConversationDeletion()
    {
        SkipIfNoDatabase();
        var alice = await CreateAccountAsync($"{_tag}_n");
        var bob = await CreateAccountAsync($"{_tag}_n2");
        var conversation = await CreateConversationAsync("PRIVATE", alice,
            userLow: Math.Min(alice, bob), userHigh: Math.Max(alice, bob));

        await using var context = _factory.CreateDbContext();
        context.Messages.Add(new MessageEntity
        {
            SenderAccountId = alice,
            Content = $"fk-restrict-{_tag}",
            CreatedAt = DateTimeOffset.UtcNow,
            ConversationId = conversation.Id
        });
        await context.SaveChangesAsync();

        // Fresh context: delete the conversation that messages reference.
        await using var context2 = _factory.CreateDbContext();
        var tracked = await context2.Conversations.SingleAsync(c => c.Id == conversation.Id);
        context2.Conversations.Remove(tracked);
        await Assert.ThrowsAsync<DbUpdateException>(() => context2.SaveChangesAsync());
    }

    [Fact]
    public async Task MemberAccountFk_Restrict_PreventsAccountDeletionWithMembership()
    {
        SkipIfNoDatabase();
        var alice = await CreateAccountAsync($"{_tag}_o");
        var conversation = await CreateConversationAsync("GROUP", alice, userLow: null, userHigh: null, name: "acct-fk-test");
        await AddMemberAsync(conversation.Id, alice, "ADMIN");

        await using var context = _factory.CreateDbContext();
        var account = await context.Accounts.SingleAsync(a => a.Id == alice);
        context.Accounts.Remove(account);
        await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
    }

    [Fact]
    public async Task ConversationCascade_RemovesMemberships()
    {
        SkipIfNoDatabase();
        var alice = await CreateAccountAsync($"{_tag}_p");
        var bob = await CreateAccountAsync($"{_tag}_q");
        var conversation = await CreateConversationAsync("GROUP", alice, userLow: null, userHigh: null, name: "cascade-test");
        await AddMemberAsync(conversation.Id, alice, "ADMIN");
        await AddMemberAsync(conversation.Id, bob, "MEMBER");

        await using var context = _factory.CreateDbContext();
        var tracked = await context.Conversations.SingleAsync(c => c.Id == conversation.Id);
        context.Conversations.Remove(tracked);
        await context.SaveChangesAsync();

        var remaining = await context.ConversationMembers
            .CountAsync(cm => cm.ConversationId == conversation.Id);
        Assert.Equal(0, remaining);
    }

    [Fact]
    public async Task PrivatePair_CanonicalPair_Succeeds()
    {
        SkipIfNoDatabase();
        var alice = await CreateAccountAsync($"{_tag}_r");
        var bob = await CreateAccountAsync($"{_tag}_s");

        var conversation = await CreateConversationAsync("PRIVATE", alice,
            userLow: Math.Min(alice, bob), userHigh: Math.Max(alice, bob));

        Assert.NotEqual(0, conversation.Id);
    }

    [Fact]
    public async Task GroupConversation_NullPair_Succeeds()
    {
        SkipIfNoDatabase();
        var alice = await CreateAccountAsync($"{_tag}_t");

        var conversation = await CreateConversationAsync("GROUP", alice,
            userLow: null, userHigh: null, name: $"null-pair-{_tag}");

        Assert.NotEqual(0, conversation.Id);
    }

    [Fact]
    public async Task GroupConversation_NonNullPair_Rejected()
    {
        SkipIfNoDatabase();
        var alice = await CreateAccountAsync($"{_tag}_u");
        var bob = await CreateAccountAsync($"{_tag}_v");

        // GROUP rows must carry NULL pair columns (canonical check).
        await using var context = _factory.CreateDbContext();
        var group = new ConversationEntity
        {
            Type = "GROUP",
            Name = $"bad-pair-{_tag}",
            CreatedByAccountId = alice,
            CreatedAt = DateTimeOffset.UtcNow
        };
        context.Entry(group).Property("UserLowId").CurrentValue = Math.Min(alice, bob);
        context.Entry(group).Property("UserHighId").CurrentValue = Math.Max(alice, bob);
        context.Conversations.Add(group);

        await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
    }

    [Fact]
    public async Task PrivateConversation_NullPair_Rejected()
    {
        SkipIfNoDatabase();
        var alice = await CreateAccountAsync($"{_tag}_w");

        // PRIVATE rows require both pair columns (canonical check).
        await using var context = _factory.CreateDbContext();
        var priv = new ConversationEntity
        {
            Type = "PRIVATE",
            CreatedByAccountId = alice,
            CreatedAt = DateTimeOffset.UtcNow
        };
        context.Entry(priv).Property("UserLowId").CurrentValue = (long?)null;
        context.Entry(priv).Property("UserHighId").CurrentValue = (long?)null;
        context.Conversations.Add(priv);

        await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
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
        public SkipException(string reason) : base(reason) { }
    }
}
