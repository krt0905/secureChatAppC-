using Chat.Server.Core;
using Chat.Server.Core.Files;
using Chat.Server.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Chat.Server.Tests;

/// <summary>
/// M6 review findings 1 + 2 — real PostgreSQL tests (securechat_test)
/// for the attachment persistence path:
///
/// FINDING 1 (idempotency): the conflict comparison must use the
/// LOGICAL attachment identity (conversation, original filename,
/// content type, size, sha256) — NOT the storage name. An identical
/// retry with a DIFFERENT storage name returns Duplicate; different
/// content returns OperationConflict. Includes a real concurrent
/// duplicate test (two racing SaveAttachmentMessageAsync calls with
/// different storage names, same logical identity).
///
/// FINDING 2 (orphan reconciliation): GetReferencedAttachmentStorageNamesAsync
/// returns exactly the committed metadata rows (including soft-deleted
/// messages' rows) and nothing else.
///
/// Skipped when CHATAPP_TEST_DB is not set. Synthetic data only;
/// FK-safe cleanup scoped to this instance's ids.
/// </summary>
public sealed class AttachmentPersistenceReviewTests : IAsyncLifetime
{
    private const string EnvVar = "CHATAPP_TEST_DB";

    private readonly string? _connectionString =
        Environment.GetEnvironmentVariable(EnvVar);

    private AttachmentDbContextFactoryStub? _factory;
    private EfMessageRepository? _messages;
    private EfConversationRepository? _conversations;

    private readonly string _tag = $"m6rv{Guid.NewGuid():N}"[..8];
    private readonly List<long> _accountIds = [];
    private readonly List<long> _conversationIds = [];

    public Task InitializeAsync()
    {
        if (_connectionString is not null)
        {
            _factory = new AttachmentDbContextFactoryStub(_connectionString);
            _messages = new EfMessageRepository(_factory);
            _conversations = new EfConversationRepository(_factory);
        }
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        if (_factory is null) return;

        await using var context = await _factory.CreateDbContextAsync();
        var accountIds = _accountIds.ToList();
        var conversationIds = _conversationIds.ToList();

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
            throw new AttachmentReviewSkipException(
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

    private async Task<long> CreatePrivateConversationAsync(long a, long b)
    {
        var (status, conversation) = await _conversations!.FindOrCreatePrivateAsync(a, b);
        Assert.Equal(PrivateConversationStatus.Created, status);
        _conversationIds.Add(conversation!.ConversationId);
        return conversation.ConversationId;
    }

    private async Task AddMemberAsync(long conversationId, long accountId)
    {
        await using var context = await _factory!.CreateDbContextAsync();
        context.ConversationMembers.Add(new ConversationMemberEntity
        {
            ConversationId = conversationId,
            AccountId = accountId,
            Role = "MEMBER",
            JoinedAt = DateTimeOffset.UtcNow
        });
        await context.SaveChangesAsync();
    }

    // ------------------------------------------------------------------
    // FINDING 1: logical-identity idempotency
    // ------------------------------------------------------------------

    [Fact]
    public async Task IdenticalRetry_WithDifferentStorageName_ReturnsDuplicate()
    {
        SkipIfNoDatabase();
        long sender = await CreateAccountAsync("s1");
        long other = await CreateAccountAsync("o1");
        long conversation = await CreatePrivateConversationAsync(sender, other);

        var first = await _messages!.SaveAttachmentMessageAsync(
            conversation, sender, TestOperationId, isGroupConversation: false,
            "report.pdf", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa.pdf",
            "application/pdf", 1024, TestSha256);

        Assert.Equal(AttachmentSendAuthorizationStatus.Saved, first.Status);

        // Same logical identity, DIFFERENT physical storage name.
        var retry = await _messages.SaveAttachmentMessageAsync(
            conversation, sender, TestOperationId, isGroupConversation: false,
            "report.pdf", "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb.pdf",
            "application/pdf", 1024, TestSha256);

        Assert.Equal(AttachmentSendAuthorizationStatus.Duplicate, retry.Status);
        Assert.False(retry.Message!.IsConflict);
        Assert.Equal(first.Message!.Id, retry.Message.Id);
    }

    [Fact]
    public async Task Retry_WithDifferentSha256_ReturnsOperationConflict()
    {
        SkipIfNoDatabase();
        long sender = await CreateAccountAsync("s2");
        long other = await CreateAccountAsync("o2");
        long conversation = await CreatePrivateConversationAsync(sender, other);

        await _messages!.SaveAttachmentMessageAsync(
            conversation, sender, TestOperationId, isGroupConversation: false,
            "report.pdf", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa.pdf",
            "application/pdf", 1024, TestSha256);

        var retry = await _messages.SaveAttachmentMessageAsync(
            conversation, sender, TestOperationId, isGroupConversation: false,
            "report.pdf", "cccccccccccccccccccccccccccccccc.pdf",
            "application/pdf", 1024, DifferentSha256);

        Assert.Equal(AttachmentSendAuthorizationStatus.OperationConflict, retry.Status);
        Assert.True(retry.Message!.IsConflict);
    }

    [Fact]
    public async Task Retry_WithDifferentFilename_ReturnsOperationConflict()
    {
        SkipIfNoDatabase();
        long sender = await CreateAccountAsync("s3");
        long other = await CreateAccountAsync("o3");
        long conversation = await CreatePrivateConversationAsync(sender, other);

        await _messages!.SaveAttachmentMessageAsync(
            conversation, sender, TestOperationId, isGroupConversation: false,
            "report.pdf", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa.pdf",
            "application/pdf", 1024, TestSha256);

        var retry = await _messages.SaveAttachmentMessageAsync(
            conversation, sender, TestOperationId, isGroupConversation: false,
            "other.pdf", "dddddddddddddddddddddddddddddddd.pdf",
            "application/pdf", 1024, TestSha256);

        Assert.Equal(AttachmentSendAuthorizationStatus.OperationConflict, retry.Status);
    }

    [Fact]
    public async Task Retry_WithDifferentSize_ReturnsOperationConflict()
    {
        SkipIfNoDatabase();
        long sender = await CreateAccountAsync("s4");
        long other = await CreateAccountAsync("o4");
        long conversation = await CreatePrivateConversationAsync(sender, other);

        await _messages!.SaveAttachmentMessageAsync(
            conversation, sender, TestOperationId, isGroupConversation: false,
            "report.pdf", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa.pdf",
            "application/pdf", 1024, TestSha256);

        var retry = await _messages.SaveAttachmentMessageAsync(
            conversation, sender, TestOperationId, isGroupConversation: false,
            "report.pdf", "eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee.pdf",
            "application/pdf", 2048, TestSha256);

        Assert.Equal(AttachmentSendAuthorizationStatus.OperationConflict, retry.Status);
    }

    [Fact]
    public async Task Retry_WithDifferentContentType_ReturnsOperationConflict()
    {
        SkipIfNoDatabase();
        long sender = await CreateAccountAsync("s5");
        long other = await CreateAccountAsync("o5");
        long conversation = await CreatePrivateConversationAsync(sender, other);

        await _messages!.SaveAttachmentMessageAsync(
            conversation, sender, TestOperationId, isGroupConversation: false,
            "notes.txt", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa.txt",
            "text/plain", 512, TestSha256);

        var retry = await _messages.SaveAttachmentMessageAsync(
            conversation, sender, TestOperationId, isGroupConversation: false,
            "notes.txt", "ffffffffffffffffffffffffffffffff.txt",
            "application/octet-stream", 512, TestSha256);

        Assert.Equal(AttachmentSendAuthorizationStatus.OperationConflict, retry.Status);
    }

    [Fact]
    public async Task ConcurrentIdenticalUploads_WithDifferentStorageNames_OneSavedOneDuplicate()
    {
        SkipIfNoDatabase();
        long sender = await CreateAccountAsync("s6");
        long other = await CreateAccountAsync("o6");
        long conversation = await CreatePrivateConversationAsync(sender, other);

        // Two racing persists with the SAME logical identity but
        // DIFFERENT physical storage names. Exactly one commits as
        // Saved; the loser hits the unique index race and must return
        // Duplicate (never OperationConflict — the logical identity is
        // identical) and never create a second message row.
        Task<AttachmentSendAuthorization> t1 = _messages!.SaveAttachmentMessageAsync(
            conversation, sender, TestOperationId, isGroupConversation: false,
            "race.pdf", "11111111111111111111111111111111.pdf",
            "application/pdf", 4096, TestSha256);

        Task<AttachmentSendAuthorization> t2 = _messages.SaveAttachmentMessageAsync(
            conversation, sender, TestOperationId, isGroupConversation: false,
            "race.pdf", "22222222222222222222222222222222.pdf",
            "application/pdf", 4096, TestSha256);

        AttachmentSendAuthorization[] results =
            await Task.WhenAll(t1, t2);

        Assert.Contains(results, r => r.Status == AttachmentSendAuthorizationStatus.Saved);
        Assert.All(results, r =>
            Assert.True(
                r.Status == AttachmentSendAuthorizationStatus.Saved ||
                r.Status == AttachmentSendAuthorizationStatus.Duplicate,
                $"Unexpected status {r.Status}"));

        long savedCount = results.Count(r => r.Status == AttachmentSendAuthorizationStatus.Saved);
        long duplicateCount = results.Count(r => r.Status == AttachmentSendAuthorizationStatus.Duplicate);
        Assert.Equal(1, savedCount);
        Assert.Equal(1, duplicateCount);

        // Both results reference the SAME committed message row.
        Assert.Equal(results[0].Message!.Id, results[1].Message!.Id);

        // Exactly one message row and one attachment row exist.
        await using var context = await _factory!.CreateDbContextAsync();
        int messageRows = await context.Messages
            .CountAsync(m => m.SenderAccountId == sender &&
                             m.OperationId == TestOperationId);
        int attachmentRows = await context.Attachments
            .Where(a => a.Message.SenderAccountId == sender &&
                        a.Message.OperationId == TestOperationId)
            .CountAsync();
        Assert.Equal(1, messageRows);
        Assert.Equal(1, attachmentRows);
    }

    // ------------------------------------------------------------------
    // FINDING 2: referenced storage names (orphan reconciliation input)
    // ------------------------------------------------------------------

    [Fact]
    public async Task GetReferencedStorageNames_ReturnsCommittedRows_IncludingSoftDeleted()
    {
        SkipIfNoDatabase();
        long sender = await CreateAccountAsync("s7");
        long other = await CreateAccountAsync("o7");
        long conversation = await CreatePrivateConversationAsync(sender, other);

        string storageName = "77777777777777777777777777777777.pdf";

        var saved = await _messages!.SaveAttachmentMessageAsync(
            conversation, sender, TestOperationId, isGroupConversation: false,
            "kept.pdf", storageName, "application/pdf", 256, TestSha256);
        Assert.Equal(AttachmentSendAuthorizationStatus.Saved, saved.Status);

        IReadOnlyList<string> referenced =
            await _messages.GetReferencedAttachmentStorageNamesAsync();

        Assert.Contains(storageName, referenced);

        // Soft-delete the message: the row still references the file —
        // the orphan sweep must NOT treat it as an orphan.
        await using (var context = await _factory!.CreateDbContextAsync())
        {
            await context.Messages
                .Where(m => m.Id == saved.Message!.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(
                    m => m.DeletedAt, DateTimeOffset.UtcNow));
        }

        IReadOnlyList<string> afterSoftDelete =
            await _messages.GetReferencedAttachmentStorageNamesAsync();

        Assert.Contains(storageName, afterSoftDelete);
    }

    [Fact]
    public async Task GetReferencedStorageNames_DoesNotContainUnknownNames()
    {
        SkipIfNoDatabase();
        IReadOnlyList<string> referenced =
            await _messages!.GetReferencedAttachmentStorageNamesAsync();

        Assert.DoesNotContain("zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz.pdf", referenced);
    }

    private static readonly Guid TestOperationId = Guid.NewGuid();
    private const string TestSha256 =
        "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string DifferentSha256 =
        "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    private sealed class AttachmentReviewSkipException : Exception
    {
        public AttachmentReviewSkipException(string reason) : base(reason) { }
    }

    private sealed class AttachmentDbContextFactoryStub
        : IDbContextFactory<ChatDbContext>
    {
        private readonly string _cs;
        public AttachmentDbContextFactoryStub(string cs) => _cs = cs;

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
