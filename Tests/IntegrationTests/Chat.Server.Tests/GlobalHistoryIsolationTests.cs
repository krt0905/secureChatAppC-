using Chat.Server.Core;
using Chat.Server.Core.Auth;
using Chat.Server.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Chat.Server.Tests;

/// <summary>
/// M4-T5.3: global history regression tests with full database
/// isolation (GH-T01..GH-T07).
///
/// The previous GH tests ran against the shared securechat_test
/// database and depended on pre-existing global rows (GH-T02 required
/// >= 4 rows, GH-T03 required >= 5 rows), which made them unreliable
/// on a fresh database. Each test in this class instead provisions its
/// OWN throwaway PostgreSQL database (unique name per run), applies
/// the full EF Core migration history so the schema matches
/// production exactly, seeds only its own data, and drops the database
/// afterwards — even when an assertion fails (try/finally plus a
/// DisposeAsync safety net).
///
/// Because every test starts from a guaranteed-empty schema, the
/// end-of-history assertions are genuine:
/// - GH-T03 saves exactly 4 global messages and requests limit 4;
///   hasMore=false proves the limit+1 probe found no row below the
///   page — not merely an arbitrary keyset window.
/// - GH-T05's pagination walk covers the entire table, so "no missing
///   or duplicate rows" is exact, not prefix-relative.
///
/// Skipped entirely when CHATAPP_TEST_DB is not set, so the default
/// unit-test run never requires a running database.
/// </summary>
public sealed class GlobalHistoryIsolationTests : IAsyncLifetime
{
    private const string EnvVar = "CHATAPP_TEST_DB";

    private static readonly string? BaseConnectionString =
        Environment.GetEnvironmentVariable(EnvVar);

    private const string Password = "Integration-Test-Passw0rd!";

    /// <summary>Isolated databases created by running tests. Dropped
    /// again in DisposeAsync as a safety net if a test's own finally
    /// block could not run (e.g. the runner aborted the test).</summary>
    private readonly List<string> _createdDatabases = [];
    private readonly object _createdDatabasesLock = new();

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        string[] names;
        lock (_createdDatabasesLock)
            names = [.. _createdDatabases];

        foreach (string name in names)
            await DropDatabaseBestEffortAsync(name);
    }

    // ------------------------------------------------------------------
    // Isolated database plumbing
    // ------------------------------------------------------------------

    private static string NewDatabaseName()
        // "securechat_gh_" (14) + 12 hex chars = 26 chars, well below
        // PostgreSQL's 63-character identifier limit.
        => $"securechat_gh_{Guid.NewGuid():N}"[..26];

    private static string DatabaseConnectionString(string dbName)
        => new Npgsql.NpgsqlConnectionStringBuilder(BaseConnectionString)
        {
            Database = dbName
        }.ConnectionString;

    private static string MaintenanceConnectionString()
        => new Npgsql.NpgsqlConnectionStringBuilder(BaseConnectionString)
        {
            // CREATE/DROP DATABASE must run on a connection to an
            // existing database; "postgres" always exists.
            Database = "postgres"
        }.ConnectionString;

    private static async Task CreateDatabaseAsync(string dbName)
    {
        await using var connection =
            new Npgsql.NpgsqlConnection(MaintenanceConnectionString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 60;
        command.CommandText = $"CREATE DATABASE \"{dbName}\"";
        await command.ExecuteNonQueryAsync();
    }

    private static async Task DropDatabaseBestEffortAsync(string dbName)
    {
        try
        {
            await using var connection =
                new Npgsql.NpgsqlConnection(MaintenanceConnectionString());
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandTimeout = 60;
            // WITH (FORCE) (PG13+) terminates lingering connections so
            // a leaked pool socket cannot block the drop.
            command.CommandText =
                $"DROP DATABASE IF EXISTS \"{dbName}\" WITH (FORCE)";
            await command.ExecuteNonQueryAsync();
        }
        catch
        {
            // Best effort: a teardown error must never mask the actual
            // test result. DisposeAsync retries any remaining names.
        }
    }

    private async Task<IsolatedDatabase> CreateIsolatedDatabaseAsync()
    {
        Skip.If(BaseConnectionString is null,
            $"{EnvVar} not set; PostgreSQL integration tests skipped.");

        string dbName = NewDatabaseName();
        await CreateDatabaseAsync(dbName);
        lock (_createdDatabasesLock)
            _createdDatabases.Add(dbName);

        var factory =
            new IsolatedDbContextFactory(DatabaseConnectionString(dbName));

        // Apply the full migration history (InitialCreate through
        // BackfillUserProfilesAndSettings, including the raw-SQL
        // trigger migration) so the schema matches production exactly.
        await using (var context = await factory.CreateDbContextAsync())
        {
            await context.Database.MigrateAsync();
        }

        return new IsolatedDatabase(
            dbName,
            factory,
            new EfAccountRepository(factory),
            new EfMessageRepository(factory));
    }

    private async Task DropIsolatedDatabaseAsync(IsolatedDatabase db)
    {
        await DropDatabaseBestEffortAsync(db.Name);
        lock (_createdDatabasesLock)
            _createdDatabases.Remove(db.Name);
    }

    private sealed record IsolatedDatabase(
        string Name,
        IDbContextFactory<ChatDbContext> Factory,
        EfAccountRepository Accounts,
        EfMessageRepository Messages);

    private sealed class IsolatedDbContextFactory : IDbContextFactory<ChatDbContext>
    {
        private readonly string _cs;
        public IsolatedDbContextFactory(string cs) => _cs = cs;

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

    // ------------------------------------------------------------------
    // GH-T01: empty database
    // ------------------------------------------------------------------

    [Fact]
    public async Task GH_T01_EmptyDatabase_ReturnsEmptyPage_HasMoreFalse()
    {
        // A query against a genuinely empty global history must return
        // 0 rows and hasMore=false.
        var db = await CreateIsolatedDatabaseAsync();
        try
        {
            var page = await db.Messages.GetHistoryAsync(null, 10);

            Assert.Empty(page.Page);
            Assert.False(page.HasMore);
        }
        finally
        {
            await DropIsolatedDatabaseAsync(db);
        }
    }

    // ------------------------------------------------------------------
    // GH-T02: partial final page
    // ------------------------------------------------------------------

    [Fact]
    public async Task GH_T02_PartialFinalPage_HasMoreFalse()
    {
        // Exactly 3 global rows with limit 5: the single page holds
        // fewer rows than the limit and must report hasMore=false.
        var db = await CreateIsolatedDatabaseAsync();
        try
        {
            string user = $"gha_{Guid.NewGuid():N}"[..20];
            Assert.True(await db.Accounts.RegisterAsync(user, Password, new PasswordHasher()));
            for (int i = 1; i <= 3; i++)
                await db.Messages.SaveAsync(user, $"partial-{i}");

            var page = await db.Messages.GetHistoryAsync(null, 5);

            Assert.Equal(
                new[] { "partial-1", "partial-2", "partial-3" },
                page.Page.Select(m => m.Text));
            Assert.False(page.HasMore);
        }
        finally
        {
            await DropIsolatedDatabaseAsync(db);
        }
    }

    // ------------------------------------------------------------------
    // GH-T03: exactly-full final page (genuine end-of-history proof)
    // ------------------------------------------------------------------

    [Fact]
    public async Task GH_T03_ExactlyFullFinalPage_HasMoreFalse()
    {
        // Exactly 4 global rows with limit 4: the page is exactly full,
        // so only the limit+1 probe can distinguish "final page" from
        // "more rows below". On the guaranteed-empty schema,
        // hasMore=false proves the probe found no row older than the
        // page — a genuine end-of-history condition, not an arbitrary
        // keyset window.
        var db = await CreateIsolatedDatabaseAsync();
        try
        {
            string user = $"gha_{Guid.NewGuid():N}"[..20];
            Assert.True(await db.Accounts.RegisterAsync(user, Password, new PasswordHasher()));
            var saved = new List<SavedMessage>();
            for (int i = 1; i <= 4; i++)
                saved.Add((await db.Messages.SaveAsync(user, $"full-{i}"))!);

            var page = await db.Messages.GetHistoryAsync(null, 4);

            Assert.Equal(4, page.Page.Count);
            Assert.Equal(
                new[] { "full-1", "full-2", "full-3", "full-4" },
                page.Page.Select(m => m.Text));
            Assert.Equal(
                saved.OrderBy(m => m.Id).Select(m => m.Id),
                page.Page.Select(m => m.Id));
            Assert.False(page.HasMore);
        }
        finally
        {
            await DropIsolatedDatabaseAsync(db);
        }
    }

    // ------------------------------------------------------------------
    // GH-T04: non-final page
    // ------------------------------------------------------------------

    [Fact]
    public async Task GH_T04_NonFinalPage_HasMoreTrue()
    {
        // 7 rows with limit 3: the first page holds the 3 newest rows
        // (exactly full) and hasMore=true because older rows exist.
        var db = await CreateIsolatedDatabaseAsync();
        try
        {
            string user = $"gha_{Guid.NewGuid():N}"[..20];
            Assert.True(await db.Accounts.RegisterAsync(user, Password, new PasswordHasher()));
            for (int i = 1; i <= 7; i++)
                await db.Messages.SaveAsync(user, $"page-{i}");

            var page1 = await db.Messages.GetHistoryAsync(null, 3);
            Assert.Equal(
                new[] { "page-5", "page-6", "page-7" },
                page1.Page.Select(m => m.Text));
            Assert.True(page1.HasMore);

            var page2 = await db.Messages.GetHistoryAsync(page1.Page[0].Id, 3);
            Assert.Equal(
                new[] { "page-2", "page-3", "page-4" },
                page2.Page.Select(m => m.Text));
            Assert.True(page2.HasMore);

            var page3 = await db.Messages.GetHistoryAsync(page2.Page[0].Id, 3);
            Assert.Equal(new[] { "page-1" }, page3.Page.Select(m => m.Text));
            Assert.False(page3.HasMore);
        }
        finally
        {
            await DropIsolatedDatabaseAsync(db);
        }
    }

    // ------------------------------------------------------------------
    // GH-T05: full pagination walk — no missing or duplicate rows
    // ------------------------------------------------------------------

    [Fact]
    public async Task GH_T05_FullWalk_NoMissingOrDuplicate()
    {
        // Walking pages from the newest row to the end of the table
        // must yield each of the 7 messages exactly once, in ascending
        // id order, and terminate with hasMore=false. Because the
        // database is dedicated to this test, the walk covers the
        // ENTIRE table — the collected set must equal the seeded set
        // exactly (no pre-existing rows can pad or pollute it).
        var db = await CreateIsolatedDatabaseAsync();
        try
        {
            string user = $"gha_{Guid.NewGuid():N}"[..20];
            Assert.True(await db.Accounts.RegisterAsync(user, Password, new PasswordHasher()));
            for (int i = 1; i <= 7; i++)
                await db.Messages.SaveAsync(user, $"walk-{i}");

            var all = new List<SavedMessage>();
            long? beforeId = null;
            int guard = 0;

            while (true)
            {
                var page = await db.Messages.GetHistoryAsync(beforeId, 3);
                all.AddRange(page.Page);

                if (!page.HasMore)
                    break;

                // Keyset: continue from the OLDEST id of the page just
                // read (pages are ordered oldest → newest).
                beforeId = page.Page[0].Id;

                if (++guard > 100)
                    throw new InvalidOperationException(
                        "Pagination walk did not terminate.");
            }

            // The walk covered the whole table: exactly 7 rows, no
            // duplicates, ascending id order.
            Assert.Equal(7, all.Count);
            Assert.Equal(all.Count, all.Select(m => m.Id).Distinct().Count());
            Assert.Equal(
                Enumerable.Range(1, 7).Select(i => $"walk-{i}"),
                all.OrderBy(m => m.Id).Select(m => m.Text));
        }
        finally
        {
            await DropIsolatedDatabaseAsync(db);
        }
    }

    // ------------------------------------------------------------------
    // GH-T06: beforeId boundary
    // ------------------------------------------------------------------

    [Fact]
    public async Task GH_T06_BeforeIdBoundary_OnlyOlderRows()
    {
        // beforeId must return only rows with Id < beforeId, ordered
        // oldest → newest, with hasMore=false when the window is
        // smaller than the limit.
        var db = await CreateIsolatedDatabaseAsync();
        try
        {
            string user = $"gha_{Guid.NewGuid():N}"[..20];
            Assert.True(await db.Accounts.RegisterAsync(user, Password, new PasswordHasher()));
            var saved = new List<SavedMessage>();
            for (int i = 1; i <= 5; i++)
                saved.Add((await db.Messages.SaveAsync(user, $"boundary-{i}"))!);

            long boundary = saved[3].Id; // 4th message

            var page = await db.Messages.GetHistoryAsync(boundary, 50);

            // Dedicated database: the window below the boundary holds
            // exactly the first 3 messages of this test.
            Assert.Equal(
                new[] { "boundary-1", "boundary-2", "boundary-3" },
                page.Page.Select(m => m.Text));
            Assert.All(page.Page, m => Assert.True(m.Id < boundary));
            Assert.False(page.HasMore);
        }
        finally
        {
            await DropIsolatedDatabaseAsync(db);
        }
    }

    // ------------------------------------------------------------------
    // GH-T07: global/private isolation through the pagination path
    // ------------------------------------------------------------------

    [Fact]
    public async Task GH_T07_ExcludesPrivateMessages_WithPagination()
    {
        // The private row is created LAST (highest id of all rows in
        // the dedicated database). If the ConversationId == null filter
        // were broken, it would appear in the newest-4 page. The page
        // must contain exactly the 4 global messages.
        var db = await CreateIsolatedDatabaseAsync();
        try
        {
            string userA = $"gha_{Guid.NewGuid():N}"[..20];
            string userB = $"ghb_{Guid.NewGuid():N}"[..20];
            Assert.True(await db.Accounts.RegisterAsync(userA, Password, new PasswordHasher()));
            Assert.True(await db.Accounts.RegisterAsync(userB, Password, new PasswordHasher()));
            for (int i = 1; i <= 4; i++)
                await db.Messages.SaveAsync(userA, $"global-only-{i}");

            await using var context = await db.Factory.CreateDbContextAsync();
            var accountA = await context.Accounts.SingleAsync(
                a => a.NormalizedUsername == userA.ToUpperInvariant());
            var accountB = await context.Accounts.SingleAsync(
                a => a.NormalizedUsername == userB.ToUpperInvariant());

            // PRIVATE conversations require a canonical (low, high)
            // member pair (CK_conversations_canonical_pair).
            var conversation = new ConversationEntity
            {
                Type = "PRIVATE",
                CreatedAt = DateTimeOffset.UtcNow
            };
            context.Conversations.Add(conversation);
            context.Entry(conversation).Property("UserLowId").CurrentValue =
                Math.Min(accountA.Id, accountB.Id);
            context.Entry(conversation).Property("UserHighId").CurrentValue =
                Math.Max(accountA.Id, accountB.Id);
            await context.SaveChangesAsync();

            context.Messages.Add(new MessageEntity
            {
                SenderAccountId = accountA.Id,
                Content = "secret-private",
                CreatedAt = DateTimeOffset.UtcNow,
                ConversationId = conversation.Id
            });
            await context.SaveChangesAsync();

            var page = await db.Messages.GetHistoryAsync(null, 4);

            Assert.Equal(
                new[] { "global-only-1", "global-only-2", "global-only-3", "global-only-4" },
                page.Page.Select(m => m.Text));
            Assert.DoesNotContain(page.Page, m => m.Text == "secret-private");
            Assert.False(page.HasMore);
        }
        finally
        {
            await DropIsolatedDatabaseAsync(db);
        }
    }
}
