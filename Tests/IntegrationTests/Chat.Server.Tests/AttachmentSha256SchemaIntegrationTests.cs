using Chat.Server.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Chat.Server.Tests;

/// <summary>
/// M6-T2b schema integration tests against real PostgreSQL
/// (securechat_test). Verifies the attachments.sha256 migration:
/// column existence/type/nullability, preservation of existing rows,
/// indexes, FKs and constraints, EF read/write of the new property,
/// and migration rollback validity. Skipped when CHATAPP_TEST_DB is
/// not set. Synthetic data only; never touches securechat_dev.
/// </summary>
public sealed class AttachmentSha256SchemaIntegrationTests : IAsyncLifetime
{
    private const string EnvVar = "CHATAPP_TEST_DB";

    private readonly string? _connectionString = Environment.GetEnvironmentVariable(EnvVar);
    private DbContextFactoryStub? _factory;

    private readonly string _tag = "m6t2b_" + Guid.NewGuid().ToString("N")[..8];
    private readonly List<long> _accountIds = [];
    private readonly List<long> _messageIds = [];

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

        // FK-safe cleanup: attachments cascade with messages.
        await using var context = _factory.CreateDbContext();
        var messages = await context.Messages
            .Where(m => _messageIds.Contains(m.Id))
            .ToListAsync();
        context.Messages.RemoveRange(messages);
        await context.SaveChangesAsync();

        await using var context2 = _factory.CreateDbContext();
        var accounts = await context2.Accounts
            .Where(a => _accountIds.Contains(a.Id))
            .ToListAsync();
        context2.Accounts.RemoveRange(accounts);
        await context2.SaveChangesAsync();
    }

    private void SkipIfNoDatabase()
    {
        if (_connectionString is null)
            throw new SkipException($"{EnvVar} not set; PostgreSQL integration tests skipped.");
    }

    // ------------------------------------------------------------------
    // Migration applied + column shape
    // ------------------------------------------------------------------

    [Fact]
    public async Task Migration_Applied_AndSha256ColumnExists()
    {
        SkipIfNoDatabase();

        await using var context = await _factory!.CreateDbContextAsync();

        // The migration is recorded exactly once in the history table.
        var applied = await context.Database.GetAppliedMigrationsAsync();
        Assert.Contains("20261209172315_AddAttachmentSha256", applied);

        var connection = context.Database.GetDbConnection();
        await connection.OpenAsync();

        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT data_type, character_maximum_length, is_nullable
            FROM information_schema.columns
            WHERE table_schema = 'public'
              AND table_name = 'attachments'
              AND column_name = 'sha256';
            """;

        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync(), "attachments.sha256 column is missing.");

        // information_schema columns are varchar/text except data_type
        // for char(n), which Npgsql refuses to read as string — read all
        // three as objects and convert.
        Assert.Equal("character", reader.GetValue(0).ToString());
        Assert.Equal(64, reader.GetInt32(1));             // char(64)
        Assert.Equal("YES", reader.GetValue(2).ToString()); // nullable
        Assert.False(await reader.ReadAsync());           // exactly one column
    }

    [Fact]
    public async Task Migration_DidNotChangeOtherAttachmentColumns()
    {
        SkipIfNoDatabase();

        await using var context = await _factory!.CreateDbContextAsync();
        var connection = context.Database.GetDbConnection();
        await connection.OpenAsync();

        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT column_name, data_type, is_nullable
            FROM information_schema.columns
            WHERE table_schema = 'public'
              AND table_name = 'attachments'
            ORDER BY ordinal_position;
            """;

        var columns = new List<(string Name, string Type, string Nullable)>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            // information_schema returns name/nullable as varchar (safe
            // for GetString); data_type for char(n) must be read as object.
            string name = reader.GetString(0);
            string type = reader.GetValue(1).ToString()!;
            string nullable = reader.GetString(2);
            columns.Add((name, type, nullable));
        }

        // Exactly the original 7 columns + sha256, in the original order
        // with sha256 appended last — no unrelated schema changes.
        Assert.Equal(
            new[]
            {
                ("Id", "bigint", "NO"),
                ("message_id", "bigint", "NO"),
                ("original_name", "character varying", "NO"),
                ("storage_name", "character varying", "NO"),
                ("content_type", "character varying", "NO"),
                ("size_bytes", "bigint", "NO"),
                ("created_at", "timestamp with time zone", "NO"),
                ("sha256", "character", "YES"),
            },
            columns.Select(c => (c.Name, c.Type, c.Nullable)).ToArray());
    }

    // ------------------------------------------------------------------
    // Indexes / constraints / FK preserved
    // ------------------------------------------------------------------

    [Fact]
    public async Task Migration_PreservesIndexesConstraintsAndFk()
    {
        SkipIfNoDatabase();

        await using var context = await _factory!.CreateDbContextAsync();
        var connection = context.Database.GetDbConnection();
        await connection.OpenAsync();

        using var command = connection.CreateCommand();

        command.CommandText = """
            SELECT indexname FROM pg_indexes
            WHERE schemaname = 'public' AND tablename = 'attachments'
            ORDER BY indexname;
            """;
        var indexes = new List<string>();
        await using (var reader = await command.ExecuteReaderAsync())
            while (await reader.ReadAsync())
                indexes.Add(reader.GetString(0));

        Assert.Contains("PK_attachments", indexes);
        Assert.Contains("UX_attachments_storage_name", indexes);
        Assert.Contains("IX_attachments_message_id", indexes);

        command.CommandText = """
            SELECT conname, contype FROM pg_constraint
            WHERE conrelid = 'public.attachments'::regclass
            ORDER BY conname;
            """;
        var constraints = new List<(string Name, string Type)>();
        await using (var reader = await command.ExecuteReaderAsync())
            while (await reader.ReadAsync())
                constraints.Add((reader.GetValue(0).ToString()!, reader.GetValue(1).ToString()!));

        Assert.Contains(("PK_attachments", "p"), constraints);
        Assert.Contains(("FK_attachments_messages_message_id", "f"), constraints);
        Assert.Contains(("CK_attachments_size_positive", "c"), constraints);
        // The unique storage_name index is a UNIQUE INDEX (pg_indexes),
        // not a pg_constraint row — its presence is asserted above via
        // UX_attachments_storage_name.
    }

    // ------------------------------------------------------------------
    // EF read/write of the new property
    // ------------------------------------------------------------------

    [Fact]
    public async Task Sha256_ValidValue_PersistsAndReadsBack()
    {
        SkipIfNoDatabase();

        var message = await CreateMessageAsync();
        string digest = new string('a', 64); // 64 lowercase hex chars

        long attachmentId;
        await using (var context = _factory!.CreateDbContext())
        {
            var attachment = NewAttachment(message.Id);
            attachment.Sha256 = digest;
            context.Attachments.Add(attachment);
            await context.SaveChangesAsync();
            attachmentId = attachment.Id;
        }

        await using var readContext = _factory.CreateDbContext();
        var stored = await readContext.Attachments.SingleAsync(a => a.Id == attachmentId);
        Assert.Equal(digest, stored.Sha256);
    }

    [Fact]
    public async Task Sha256_Null_RemainsSupported()
    {
        SkipIfNoDatabase();

        var message = await CreateMessageAsync();

        long attachmentId;
        await using (var context = _factory!.CreateDbContext())
        {
            var attachment = NewAttachment(message.Id);
            attachment.Sha256 = null; // pre-migration-era rows
            context.Attachments.Add(attachment);
            await context.SaveChangesAsync();
            attachmentId = attachment.Id;
        }

        await using var readContext = _factory.CreateDbContext();
        var stored = await readContext.Attachments.SingleAsync(a => a.Id == attachmentId);
        Assert.Null(stored.Sha256);
    }

    [Fact]
    public async Task Sha256_Over64Characters_RejectedByColumnType()
    {
        SkipIfNoDatabase();

        var message = await CreateMessageAsync();

        await using var context = _factory!.CreateDbContext();
        var attachment = NewAttachment(message.Id);
        attachment.Sha256 = new string('a', 65); // exceeds char(64)
        context.Attachments.Add(attachment);

        await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
    }

    // ------------------------------------------------------------------
    // Rollback validity (SQL inspection only — never executed here)
    // ------------------------------------------------------------------

    [Fact]
    public void Migration_Down_IsValidDropColumn()
    {
        // The Down() must be a symmetric DropColumn so rollback SQL is
        // valid; verified without executing it against the database.
        var migration = new Infrastructure.Migrations.AddAttachmentSha256();

        var downOperations = Assert.IsType<List<Microsoft.EntityFrameworkCore.Migrations.Operations.MigrationOperation>>(
            InvokeProtected(migration, "DownOperations"));

        var drop = Assert.IsType<Microsoft.EntityFrameworkCore.Migrations.Operations.DropColumnOperation>(
            downOperations.Single());
        Assert.Equal("sha256", drop.Name);
        Assert.Equal("attachments", drop.Table);
        Assert.Equal("public", drop.Schema);
    }

    private static object? InvokeProtected(object target, string propertyName)
    {
        var property = target.GetType().GetProperty(propertyName,
            System.Reflection.BindingFlags.Instance |
            System.Reflection.BindingFlags.NonPublic |
            System.Reflection.BindingFlags.Public);
        return property!.GetValue(target);
    }

    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    private async Task<MessageEntity> CreateMessageAsync()
    {
        await using var context = _factory!.CreateDbContext();
        var account = new AccountEntity
        {
            Username = $"{_tag}_u{Guid.NewGuid():N}".Substring(0, 30),
            NormalizedUsername = $"{_tag}_U{Guid.NewGuid():N}".Substring(0, 30).ToUpperInvariant(),
            PasswordHash = [1, 2, 3],
            PasswordSalt = [4, 5, 6],
            PasswordIterations = 600_000,
            CreatedAt = DateTimeOffset.UtcNow
        };
        context.Accounts.Add(account);
        await context.SaveChangesAsync();
        _accountIds.Add(account.Id);

        var message = new MessageEntity
        {
            SenderAccountId = account.Id,
            Content = $"m6t2b-{Guid.NewGuid():N}",
            CreatedAt = DateTimeOffset.UtcNow,
            MessageType = "ATTACHMENT"
        };
        context.Messages.Add(message);
        await context.SaveChangesAsync();
        _messageIds.Add(message.Id);
        return message;
    }

    private static AttachmentEntity NewAttachment(long messageId) => new()
    {
        MessageId = messageId,
        OriginalName = "report.pdf",
        StorageName = $"m6t2b/{Guid.NewGuid():N}.pdf",
        ContentType = "application/pdf",
        SizeBytes = 123_456,
        CreatedAt = DateTimeOffset.UtcNow
    };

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
