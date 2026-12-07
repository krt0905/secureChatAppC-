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

    // M4-T5.3: the shared-database global history pagination tests
    // (GH-T01..GH-T07) were moved to GlobalHistoryIsolationTests, which
    // provisions a dedicated throwaway database per test and no longer
    // depends on pre-existing rows in securechat_test.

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
