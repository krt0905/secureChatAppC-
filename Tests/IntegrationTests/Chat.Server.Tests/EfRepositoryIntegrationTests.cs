using Chat.Server.Core;
using Chat.Server.Core.Auth;
using Chat.Server.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Chat.Server.Tests;

/// <summary>
/// Integration tests against a real PostgreSQL database (M2-T1.2).
/// Skipped entirely when CHATAPP_TEST_DB is not set, so the default
/// unit-test run never requires a running database.
/// Uses synthetic data only; cleans up its own rows.
/// </summary>
public sealed class EfRepositoryIntegrationTests : IAsyncLifetime
{
    private const string EnvVar = "CHATAPP_TEST_DB";

    private readonly string? _connectionString = Environment.GetEnvironmentVariable(EnvVar);
    private IDbContextFactory<ChatDbContext>? _factory;
    private EfAccountRepository? _accounts;
    private EfMessageRepository? _messages;
    private PasswordHasher? _hasher;

    private readonly string _username = $"itest_{Guid.NewGuid():N}"[..20];
    private readonly string _password = "Integration-Test-Passw0rd!";

    /// <summary>Conversation id created by the isolation test (GH-T07);
    /// removed again in DisposeAsync so the shared database stays clean.</summary>
    private long? _isolationConversationId;
    private string? _isolationOtherUsername;

    public async Task InitializeAsync()
    {
        if (_connectionString is null)
            return;

        _factory = new DbContextFactoryStub(_connectionString);

        _accounts = new EfAccountRepository(_factory);
        _messages = new EfMessageRepository(_factory);
        _hasher = new PasswordHasher();
    }

    public async Task DisposeAsync()
    {
        if (_factory is null)
            return;

        // Clean up synthetic rows created by this test class.
        // M3-T3: accounts now have 1:1 profile and settings rows with
        // ON DELETE RESTRICT FKs, so those must be removed first.
        await using var context = await _factory.CreateDbContextAsync();
        var account = await context.Accounts
            .SingleOrDefaultAsync(a => a.NormalizedUsername == _username.ToUpperInvariant());
        if (account is not null)
        {
            // M4-T5.2: the isolation test creates a PRIVATE conversation
            // (messages FK is ON DELETE RESTRICT, so its messages must
            // be deleted before the conversation row).
            if (_isolationConversationId is long conversationId)
            {
                await context.Messages
                    .Where(m => m.ConversationId == conversationId)
                    .ExecuteDeleteAsync();
                await context.Conversations
                    .Where(c => c.Id == conversationId)
                    .ExecuteDeleteAsync();
            }

            if (_isolationOtherUsername is not null)
            {
                await context.Accounts
                    .Where(a => a.NormalizedUsername == _isolationOtherUsername.ToUpperInvariant())
                    .ExecuteDeleteAsync();
            }

            context.Messages.RemoveRange(
                context.Messages.Where(m => m.SenderAccountId == account.Id));

            var profile = await context.UserProfiles
                .SingleOrDefaultAsync(p => p.UserId == account.Id);
            if (profile is not null)
                context.UserProfiles.Remove(profile);

            var settings = await context.UserSettings
                .SingleOrDefaultAsync(s => s.UserId == account.Id);
            if (settings is not null)
                context.UserSettings.Remove(settings);

            context.Accounts.Remove(account);
            await context.SaveChangesAsync();
        }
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

    private void SkipIfNoDatabase()
    {
        Skip.If(_connectionString is null, $"{EnvVar} not set; PostgreSQL integration tests skipped.");
    }

    [Fact]
    public async Task RegisterAccount_PersistsAccount()
    {
        SkipIfNoDatabase();

        bool created = await _accounts!.RegisterAsync(_username, _password, _hasher!);
        Assert.True(created);

        var found = await _accounts!.FindByUsernameAsync(_username);
        Assert.NotNull(found);
        Assert.Equal(_username.ToUpperInvariant(), found!.NormalizedUsername);
        Assert.Equal(600_000, found.PasswordIterations);
        Assert.Equal(16, found.PasswordSalt.Length);
        Assert.Equal(32, found.PasswordHash.Length);
    }

    [Fact]
    public async Task RegisterDuplicateUsername_ReturnsFalse()
    {
        SkipIfNoDatabase();

        Assert.True(await _accounts!.RegisterAsync(_username, _password, _hasher!));
        Assert.False(await _accounts!.RegisterAsync(_username, "Another-Passw0rd!", _hasher!));
    }

    [Fact]
    public async Task FindByUsername_IsCaseInsensitive()
    {
        SkipIfNoDatabase();

        Assert.True(await _accounts!.RegisterAsync(_username, _password, _hasher!));
        var found = await _accounts!.FindByUsernameAsync(_username.ToUpperInvariant());
        Assert.NotNull(found);
    }

    [Fact]
    public async Task PasswordHash_VerifiesAgainstStoredData()
    {
        SkipIfNoDatabase();

        Assert.True(await _accounts!.RegisterAsync(_username, _password, _hasher!));
        var account = await _accounts!.FindByUsernameAsync(_username);

        Assert.True(_hasher!.VerifyPassword(
            _password, account!.PasswordSalt, account.PasswordHash, account.PasswordIterations));
        Assert.False(_hasher!.VerifyPassword(
            "wrong-password-123", account.PasswordSalt, account.PasswordHash, account.PasswordIterations));
    }

    [Fact]
    public async Task SaveMessage_PersistsAndReturnsSavedMessage()
    {
        SkipIfNoDatabase();

        Assert.True(await _accounts!.RegisterAsync(_username, _password, _hasher!));

        var saved = await _messages!.SaveAsync(_username, "integration hello");
        Assert.NotNull(saved);
        Assert.Equal("integration hello", saved!.Text);
        Assert.Equal(_username, saved.Sender);
        Assert.True(saved.Id > 0);
    }

    [Fact]
    public async Task SaveMessage_UnknownSender_ReturnsNull()
    {
        SkipIfNoDatabase();

        var saved = await _messages!.SaveAsync($"ghost_{Guid.NewGuid():N}"[..20], "no sender");
        Assert.Null(saved);
    }

    [Fact]
    public async Task GetHistory_ReturnsMessagesOrderedOldestFirst()
    {
        SkipIfNoDatabase();

        Assert.True(await _accounts!.RegisterAsync(_username, _password, _hasher!));
        await _messages!.SaveAsync(_username, "msg-1");
        await _messages!.SaveAsync(_username, "msg-2");
        await _messages!.SaveAsync(_username, "msg-3");

        var history = (await _messages!.GetHistoryAsync(null, 10)).Page;
        var mine = history.Where(m => m.Sender == _username).ToList();

        Assert.Equal(3, mine.Count);
        Assert.Equal(new[] { "msg-1", "msg-2", "msg-3" }, mine.Select(m => m.Text));
    }

    [Fact]
    public async Task GetHistory_KeysetPagination_Works()
    {
        SkipIfNoDatabase();

        Assert.True(await _accounts!.RegisterAsync(_username, _password, _hasher!));
        var m1 = await _messages!.SaveAsync(_username, "page-1");
        var m2 = await _messages!.SaveAsync(_username, "page-2");
        var m3 = await _messages!.SaveAsync(_username, "page-3");

        var page2 = (await _messages!.GetHistoryAsync(m3!.Id, 10)).Page;
        Assert.Contains(page2, m => m.Text == "page-2");
        Assert.Contains(page2, m => m.Text == "page-1");
        Assert.DoesNotContain(page2, m => m.Text == "page-3");

        var page1 = (await _messages!.GetHistoryAsync(page2.First(m => m.Text == "page-2").Id, 10)).Page;
        Assert.DoesNotContain(page1, m => m.Text == "page-2");
    }

    [Fact]
    public async Task GetHistory_LimitIsClamped()
    {
        SkipIfNoDatabase();

        Assert.True(await _accounts!.RegisterAsync(_username, _password, _hasher!));
        for (int i = 0; i < 3; i++)
            await _messages!.SaveAsync(_username, $"clamp-{i}");

        var history = (await _messages!.GetHistoryAsync(null, 2)).Page;
        Assert.True(history.Count <= 2);
    }

    // ------------------------------------------------------------------
    // M4-T5.2: global history pagination correctness (limit+1 probe)
    // ------------------------------------------------------------------

    /// <summary>
    /// The shared test database contains global rows from earlier runs,
    /// so the pagination tests are written baseline-relative: they read
    /// the ordered list of global ids and exercise exact keyset windows
    /// (oldest rows for final-page assertions, newest rows for
    /// hasMore=true assertions) instead of assuming an empty table.
    /// </summary>
    private async Task<List<long>> GetGlobalIdsAsync()
    {
        await using var context = await _factory!.CreateDbContextAsync();
        return await context.Messages
            .Where(m => m.ConversationId == null)
            .OrderBy(m => m.Id)
            .Select(m => m.Id)
            .ToListAsync();
    }

    [Fact]
    public async Task GetGlobalHistory_EmptyWindow_HasMoreFalse()
    {
        // GH-T01: an empty page (keyset boundary below the oldest row)
        // must report 0 rows and hasMore=false.
        SkipIfNoDatabase();

        List<long> ids = await GetGlobalIdsAsync();
        long? beforeId = ids.Count > 0 ? ids[0] : null;

        var page = await _messages!.GetHistoryAsync(beforeId, 10);

        Assert.Empty(page.Page);
        Assert.False(page.HasMore);
    }

    [Fact]
    public async Task GetGlobalHistory_PartialFinalPage_HasMoreFalse()
    {
        // GH-T02: a final page holding fewer rows than the limit
        // (3 oldest rows, limit 5) reports hasMore=false.
        SkipIfNoDatabase();

        List<long> ids = await GetGlobalIdsAsync();
        Assert.True(ids.Count >= 4, "Test requires at least 4 global rows.");

        // Keyset window: rows with Id < ids[3] → exactly the 3 oldest.
        var page = await _messages!.GetHistoryAsync(ids[3], 5);

        Assert.Equal(3, page.Page.Count);
        Assert.False(page.HasMore);
        Assert.Equal(ids.Take(3), page.Page.Select(m => m.Id));
    }

    [Fact]
    public async Task GetGlobalHistory_ExactlyFullFinalPage_HasMoreFalse()
    {
        // GH-T03: an exactly-full final page (4 oldest rows, limit 4)
        // reports hasMore=false — the limit+1 probe finds no extra row.
        SkipIfNoDatabase();

        List<long> ids = await GetGlobalIdsAsync();
        Assert.True(ids.Count >= 5, "Test requires at least 5 global rows.");

        // Keyset window: rows with Id < ids[4] → exactly the 4 oldest.
        var page = await _messages!.GetHistoryAsync(ids[4], 4);

        Assert.Equal(4, page.Page.Count);
        Assert.False(page.HasMore);
        Assert.Equal(ids.Take(4), page.Page.Select(m => m.Id));
    }

    [Fact]
    public async Task GetGlobalHistory_NonFinalPage_HasMoreTrue()
    {
        // GH-T04: 7 new messages, limit 3 → the first page holds the 3
        // newest rows (exactly full) and hasMore=true because older
        // rows exist below.
        SkipIfNoDatabase();

        Assert.True(await _accounts!.RegisterAsync(_username, _password, _hasher!));
        for (int i = 1; i <= 7; i++)
            await _messages!.SaveAsync(_username, $"page-{i}");

        var page = await _messages!.GetHistoryAsync(null, 3);

        Assert.Equal(3, page.Page.Count);
        Assert.True(page.HasMore);
        Assert.Equal(
            new[] { "page-5", "page-6", "page-7" },
            page.Page.Select(m => m.Text));
    }

    [Fact]
    public async Task GetGlobalHistory_MultiplePages_NoMissingOrDuplicate()
    {
        // GH-T05: 7 new messages, limit 3 → walking pages from the
        // newest row to the end of the table yields each of the 7 new
        // messages exactly once, in ascending id order, and the walk
        // terminates with hasMore=false.
        SkipIfNoDatabase();

        Assert.True(await _accounts!.RegisterAsync(_username, _password, _hasher!));
        for (int i = 1; i <= 7; i++)
            await _messages!.SaveAsync(_username, $"walk-{i}");

        var all = new List<SavedMessage>();
        long? beforeId = null;

        while (true)
        {
            var page = await _messages!.GetHistoryAsync(beforeId, 3);
            all.AddRange(page.Page);

            if (!page.HasMore)
                break;

            // Keyset: continue from the OLDEST id of the page just read
            // (pages are ordered oldest → newest).
            beforeId = page.Page[0].Id;
        }

        // No duplicates anywhere in the walk.
        Assert.Equal(all.Count, all.Select(m => m.Id).Distinct().Count());

        // All 7 new messages collected exactly once, in order.
        var mine = all.Where(m => m.Text.StartsWith("walk-")).ToList();
        Assert.Equal(7, mine.Count);
        Assert.Equal(
            Enumerable.Range(1, 7).Select(i => $"walk-{i}"),
            mine.OrderBy(m => m.Id).Select(m => m.Text));
    }

    [Fact]
    public async Task GetGlobalHistory_BeforeIdBoundary_OnlyOlderRows()
    {
        // GH-T06: beforeId returns only rows with Id < beforeId.
        SkipIfNoDatabase();

        Assert.True(await _accounts!.RegisterAsync(_username, _password, _hasher!));
        var saved = new List<SavedMessage>();
        for (int i = 1; i <= 5; i++)
            saved.Add((await _messages!.SaveAsync(_username, $"boundary-{i}"))!);

        long boundary = saved[3].Id; // 4th message

        var page = await _messages!.GetHistoryAsync(boundary, 50);

        // Only the 3 messages saved BEFORE the boundary by this test
        // (older pre-existing rows may also match Id < boundary, so
        // assert the invariant rather than an exact count).
        Assert.All(page.Page, m => Assert.True(m.Id < boundary));
        Assert.Contains(page.Page, m => m.Text == "boundary-1");
        Assert.Contains(page.Page, m => m.Text == "boundary-2");
        Assert.Contains(page.Page, m => m.Text == "boundary-3");
        Assert.DoesNotContain(page.Page, m => m.Text == "boundary-4");
        Assert.DoesNotContain(page.Page, m => m.Text == "boundary-5");
    }

    [Fact]
    public async Task GetGlobalHistory_ExcludesPrivateMessages_WithPagination()
    {
        // GH-T07: global/private isolation must hold through the
        // pagination path. The private row is created LAST (highest id
        // of all), so if the ConversationId == null filter were broken
        // it would appear in the newest-4 page.
        SkipIfNoDatabase();

        Assert.True(await _accounts!.RegisterAsync(_username, _password, _hasher!));
        for (int i = 1; i <= 4; i++)
            await _messages!.SaveAsync(_username, $"global-only-{i}");

        await using var context = await _factory!.CreateDbContextAsync();
        var account = await context.Accounts.SingleAsync(
            a => a.NormalizedUsername == _username.ToUpperInvariant());

        // PRIVATE conversations require a canonical (low, high) member
        // pair (CK_conversations_canonical_pair); a second account
        // provides the "high" side of the pair.
        var other = new AccountEntity
        {
            Username = $"{_username}_o",
            NormalizedUsername = $"{_username}_o".ToUpperInvariant(),
            PasswordHash = [1, 2, 3],
            PasswordSalt = [4, 5, 6],
            PasswordIterations = 600_000,
            CreatedAt = DateTimeOffset.UtcNow
        };
        context.Accounts.Add(other);
        await context.SaveChangesAsync();

        var conversation = new ConversationEntity
        {
            Type = "PRIVATE",
            CreatedAt = DateTimeOffset.UtcNow
        };
        context.Conversations.Add(conversation);
        context.Entry(conversation).Property("UserLowId").CurrentValue =
            Math.Min(account.Id, other.Id);
        context.Entry(conversation).Property("UserHighId").CurrentValue =
            Math.Max(account.Id, other.Id);
        await context.SaveChangesAsync();

        _isolationConversationId = conversation.Id;
        _isolationOtherUsername = other.Username;

        context.Messages.Add(new MessageEntity
        {
            SenderAccountId = account.Id,
            Content = "secret-private",
            CreatedAt = DateTimeOffset.UtcNow,
            ConversationId = conversation.Id
        });
        await context.SaveChangesAsync();

        var page = await _messages!.GetHistoryAsync(null, 4);

        // The private row (newest of all) must be invisible; the page
        // holds only global rows. Other test classes may insert global
        // rows concurrently, so the exact page membership is asserted
        // with Contains rather than strict equality.
        Assert.Equal(4, page.Page.Count);
        Assert.DoesNotContain(page.Page, m => m.Text == "secret-private");
        Assert.Contains(page.Page, m => m.Text == "global-only-1");
        Assert.Contains(page.Page, m => m.Text == "global-only-2");
        Assert.Contains(page.Page, m => m.Text == "global-only-3");
        Assert.Contains(page.Page, m => m.Text == "global-only-4");
    }

    [Fact]
    public async Task ForeignKey_DeleteAccountWithMessages_IsRestricted()
    {
        SkipIfNoDatabase();

        Assert.True(await _accounts!.RegisterAsync(_username, _password, _hasher!));
        await _messages!.SaveAsync(_username, "fk-test-message");

        await using var context = await _factory!.CreateDbContextAsync();
        var account = await context.Accounts.SingleAsync(
            a => a.NormalizedUsername == _username.ToUpperInvariant());

        await Assert.ThrowsAsync<DbUpdateException>(async () =>
        {
            context.Accounts.Remove(account);
            await context.SaveChangesAsync();
        });
    }

    [Fact]
    public async Task Transaction_RollbackPreventsPartialSave()
    {
        SkipIfNoDatabase();

        Assert.True(await _accounts!.RegisterAsync(_username, _password, _hasher!));

        await using var context = await _factory!.CreateDbContextAsync();
        await using var transaction = await context.Database.BeginTransactionAsync();

        context.Messages.Add(new MessageEntity
        {
            SenderAccountId = (await context.Accounts.SingleAsync(
                a => a.NormalizedUsername == _username.ToUpperInvariant())).Id,
            Content = "should-rollback",
            CreatedAt = DateTimeOffset.UtcNow
        });
        await context.SaveChangesAsync();
        await transaction.RollbackAsync();

        var history = (await _messages!.GetHistoryAsync(null, 50)).Page;
        Assert.DoesNotContain(history, m => m.Text == "should-rollback");
    }
}

/// <summary>xUnit skip helper (SkippableFact without extra package).</summary>
internal static class Skip
{
    public static void If(bool condition, string reason)
    {
        if (condition)
            throw new SkipException(reason);
    }

    public sealed class SkipException : Exception
    {
        public SkipException(string reason) : base(reason) { }
    }
}
