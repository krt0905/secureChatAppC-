using Chat.Server.Core;
using Chat.Server.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Chat.Server.Tests;

/// <summary>
/// Round 6 P0 integration tests for per-user conversation hiding
/// against a real PostgreSQL database (securechat_test). Covers the
/// D-series acceptance criteria:
/// D01 caller hides own conversation (upsert succeeds),
/// D02 other participant retains history and still lists it,
/// D03 non-member rejected,
/// D04 duplicate hide is idempotent,
/// D05 hidden conversation omitted from the caller's list,
/// D06 new message causes reappearance,
/// D07 migration/schema verified (conversation_hides exists).
/// Skipped entirely when CHATAPP_TEST_DB is not set. Synthetic data
/// only; cleans up its own rows (FK-safe order).
/// </summary>
public sealed class ConversationHideIntegrationTests : IAsyncLifetime
{
    private const string EnvVar = "CHATAPP_TEST_DB";

    private readonly string? _connectionString =
        Environment.GetEnvironmentVariable(EnvVar);

    private ConversationHideDbContextFactoryStub? _factory;
    private EfConversationRepository? _conversations;
    private EfMessageRepository? _messages;

    private readonly string _tag = $"ch{Guid.NewGuid():N}"[..8];
    private readonly List<long> _accountIds = [];

    public Task InitializeAsync()
    {
        if (_connectionString is not null)
        {
            _factory = new ConversationHideDbContextFactoryStub(_connectionString);
            _conversations = new EfConversationRepository(_factory);
            _messages = new EfMessageRepository(_factory);
        }
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        if (_factory is null) return;

        await using var context = await _factory.CreateDbContextAsync();
        var accountIds = _accountIds.ToList();

        var conversationIds = await context.Conversations
            .Where(c => c.Members.Any(m => accountIds.Contains(m.AccountId)))
            .Select(c => c.Id)
            .ToListAsync();

        await context.ConversationHides
            .Where(h => accountIds.Contains(h.UserId))
            .ExecuteDeleteAsync();
        await context.Messages
            .Where(m => accountIds.Contains(m.SenderAccountId) ||
                        (m.ConversationId != null &&
                         conversationIds.Contains(m.ConversationId.Value)))
            .ExecuteDeleteAsync();
        await context.ConversationMembers
            .Where(cm => accountIds.Contains(cm.AccountId))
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
            throw new ConversationHideSkipException(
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

    private async Task<long> SaveMessageAsync(
        long conversationId, long senderId, string text)
    {
        var saved = await _messages!.SavePrivateAsync(
            conversationId, senderId, Guid.NewGuid(), text);
        Assert.NotNull(saved);
        return saved!.Id;
    }

    // ------------------------------------------------------------------
    // D07: migration / schema
    // ------------------------------------------------------------------

    [Fact]
    public async Task D07_MigrationApplied_ConversationHidesTableExists()
    {
        SkipIfNoDatabase();
        await using var context = await _factory!.CreateDbContextAsync();

        bool applied = await context.Database
            .SqlQuery<bool>($@"
                SELECT EXISTS (
                    SELECT 1 FROM information_schema.tables
                    WHERE table_schema = 'public'
                      AND table_name = 'conversation_hides') AS ""Value""")
            .SingleAsync();

        Assert.True(applied,
            "conversation_hides table missing — AddConversationHides " +
            "migration was not applied to the test database.");
    }

    // ------------------------------------------------------------------
    // D01 + D04: hide + idempotency
    // ------------------------------------------------------------------

    [Fact]
    public async Task D01_MemberHidesOwnConversation_Succeeds()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("a");
        long bob = await CreateAccountAsync("b");

        var (_, conversation) = await _conversations!.FindOrCreatePrivateAsync(alice, bob);
        long conversationId = conversation!.ConversationId;

        bool hidden = await _conversations.HideConversationAsync(conversationId, alice);
        Assert.True(hidden);

        // The hide row exists for alice only.
        await using var context = await _factory!.CreateDbContextAsync();
        var hide = await context.ConversationHides.AsNoTracking()
            .SingleAsync(h => h.ConversationId == conversationId &&
                              h.UserId == alice);
        Assert.Equal(conversationId, hide.ConversationId);
        Assert.Equal(alice, hide.UserId);
    }

    [Fact]
    public async Task D04_DuplicateHide_IsIdempotent()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("a");
        long bob = await CreateAccountAsync("b");

        var (_, conversation) = await _conversations!.FindOrCreatePrivateAsync(alice, bob);
        long conversationId = conversation!.ConversationId;

        Assert.True(await _conversations.HideConversationAsync(conversationId, alice));
        Assert.True(await _conversations.HideConversationAsync(conversationId, alice));
        Assert.True(await _conversations.HideConversationAsync(conversationId, alice));

        // Still exactly ONE row (upsert refreshed the timestamp).
        await using var context = await _factory!.CreateDbContextAsync();
        int rows = await context.ConversationHides.AsNoTracking()
            .CountAsync(h => h.ConversationId == conversationId &&
                             h.UserId == alice);
        Assert.Equal(1, rows);
    }

    // ------------------------------------------------------------------
    // D02: other participant unaffected
    // ------------------------------------------------------------------

    [Fact]
    public async Task D02_OtherParticipant_RetainsHistoryAndList()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("a");
        long bob = await CreateAccountAsync("b");

        var (_, conversation) = await _conversations!.FindOrCreatePrivateAsync(alice, bob);
        long conversationId = conversation!.ConversationId;
        await SaveMessageAsync(conversationId, alice, "hello bob");

        // Alice hides; Bob must be completely unaffected.
        Assert.True(await _conversations.HideConversationAsync(conversationId, alice));

        // Bob still lists the conversation...
        var bobRows = await _conversations.ListPrivateConversationsAsync(bob);
        Assert.Contains(bobRows, r => r.ConversationId == conversationId);

        // ...and the shared history is intact for Bob.
        var history = await _messages!.GetPrivateHistoryAsync(
            conversationId, beforeId: null, limit: 50);
        Assert.Contains(history.Page, m => m.Text == "hello bob");
    }

    // ------------------------------------------------------------------
    // D03: non-member rejected
    // ------------------------------------------------------------------

    [Fact]
    public async Task D03_NonMemberHide_IsRejected()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("a");
        long bob = await CreateAccountAsync("b");
        long mallory = await CreateAccountAsync("m");

        var (_, conversation) = await _conversations!.FindOrCreatePrivateAsync(alice, bob);
        long conversationId = conversation!.ConversationId;

        bool hidden = await _conversations.HideConversationAsync(conversationId, mallory);
        Assert.False(hidden);

        // No hide row was created for Mallory.
        await using var context = await _factory!.CreateDbContextAsync();
        int rows = await context.ConversationHides.AsNoTracking()
            .CountAsync(h => h.ConversationId == conversationId &&
                             h.UserId == mallory);
        Assert.Equal(0, rows);
    }

    // ------------------------------------------------------------------
    // D05: hidden conversation omitted from the caller's list
    // ------------------------------------------------------------------

    [Fact]
    public async Task D05_HiddenConversation_OmittedFromCallerList()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("a");
        long bob = await CreateAccountAsync("b");

        var (_, conversation) = await _conversations!.FindOrCreatePrivateAsync(alice, bob);
        long conversationId = conversation!.ConversationId;
        await SaveMessageAsync(conversationId, alice, "before hide");

        Assert.True(await _conversations.HideConversationAsync(conversationId, alice));

        // Alice no longer sees it...
        var aliceRows = await _conversations.ListPrivateConversationsAsync(alice);
        Assert.DoesNotContain(aliceRows, r => r.ConversationId == conversationId);

        // ...but Bob still does (D02 cross-check).
        var bobRows = await _conversations.ListPrivateConversationsAsync(bob);
        Assert.Contains(bobRows, r => r.ConversationId == conversationId);
    }

    // ------------------------------------------------------------------
    // D06: new message causes reappearance
    // ------------------------------------------------------------------

    [Fact]
    public async Task D06_NewMessageAfterHide_CausesReappearance()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("a");
        long bob = await CreateAccountAsync("b");

        var (_, conversation) = await _conversations!.FindOrCreatePrivateAsync(alice, bob);
        long conversationId = conversation!.ConversationId;

        Assert.True(await _conversations.HideConversationAsync(conversationId, alice));
        var hiddenRows = await _conversations.ListPrivateConversationsAsync(alice);
        Assert.DoesNotContain(hiddenRows, r => r.ConversationId == conversationId);

        // Bob sends a NEW message after the hide timestamp.
        await Task.Delay(20);
        await SaveMessageAsync(conversationId, bob, "ping after hide");

        // The conversation reappears in Alice's list (approved policy:
        // hidden_at < newest live message created_at).
        var aliceRows = await _conversations.ListPrivateConversationsAsync(alice);
        Assert.Contains(aliceRows, r => r.ConversationId == conversationId);
    }

    private sealed class ConversationHideSkipException : Exception
    {
        public ConversationHideSkipException(string reason) : base(reason) { }
    }

    private sealed class ConversationHideDbContextFactoryStub
        : IDbContextFactory<ChatDbContext>
    {
        private readonly string _cs;
        public ConversationHideDbContextFactoryStub(string cs) => _cs = cs;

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
