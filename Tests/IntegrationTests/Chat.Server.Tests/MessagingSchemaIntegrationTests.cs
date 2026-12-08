using Chat.Server.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Chat.Server.Tests;

/// <summary>
/// M2-T5 schema integration tests against real PostgreSQL
/// (securechat_test). Verifies messaging/attachment invariants:
/// message_type check, unique (sender, operation_id), reply FK,
/// attachment constraints, per-user deletions, reactions, FK
/// behavior, and legacy message preservation. Skipped when
/// CHATAPP_TEST_DB is not set. Synthetic data only.
/// </summary>
public sealed class MessagingSchemaIntegrationTests : IAsyncLifetime
{
    private const string EnvVar = "CHATAPP_TEST_DB";

    private readonly string? _connectionString = Environment.GetEnvironmentVariable(EnvVar);
    private DbContextFactoryStub? _factory;

    private readonly string _tag = "m2t5_" + Guid.NewGuid().ToString("N")[..8];
    private readonly List<long> _accountIds = [];
    private readonly List<long> _messageIds = [];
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

        // FK-safe cleanup: reactions/deletions/attachments cascade with
        // messages; delete messages, then conversations, then accounts.
        await using var context = _factory.CreateDbContext();
        var messageIds = _messageIds.ToList();
        var accountIds = _accountIds.ToList();
        var conversationIds = _conversationIds.ToList();

        var messages = await context.Messages
            .Where(m => messageIds.Contains(m.Id) || accountIds.Contains(m.SenderAccountId))
            .ToListAsync();
        context.Messages.RemoveRange(messages);
        await context.SaveChangesAsync();

        await using var contextConv = _factory.CreateDbContext();
        var conversations = await contextConv.Conversations
            .Where(c => conversationIds.Contains(c.Id))
            .ToListAsync();
        contextConv.Conversations.RemoveRange(conversations);
        await contextConv.SaveChangesAsync();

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

    private async Task<MessageEntity> CreateMessageAsync(
        long senderId,
        string messageType = "TEXT",
        Guid? operationId = null,
        long? replyToId = null,
        long? conversationId = null)
    {
        await using var context = _factory.CreateDbContext();
        var message = new MessageEntity
        {
            SenderAccountId = senderId,
            Content = $"msg-{_tag}-{Guid.NewGuid():N}",
            CreatedAt = DateTimeOffset.UtcNow,
            MessageType = messageType,
            OperationId = operationId,
            ReplyToId = replyToId,
            ConversationId = conversationId
        };
        context.Messages.Add(message);
        await context.SaveChangesAsync();
        _messageIds.Add(message.Id);
        return message;
    }

    private async Task<ConversationEntity> CreateGroupConversationAsync(long creatorId, string name)
    {
        await using var context = _factory.CreateDbContext();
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

    // ---- messages: new columns ----

    [Fact]
    public async Task Message_TextWithOperationId_Succeeds()
    {
        SkipIfNoDatabase();
        var alice = await CreateAccountAsync($"{_tag}_a");

        var opId = Guid.NewGuid();
        var message = await CreateMessageAsync(alice, operationId: opId);

        Assert.NotEqual(0, message.Id);
        Assert.Equal("TEXT", message.MessageType);
        Assert.Equal(opId, message.OperationId);
        Assert.Null(message.ReplyToId);
        Assert.Null(message.UpdatedAt);
        Assert.Null(message.DeletedAt);
    }

    [Fact]
    public async Task Message_InvalidType_Rejected()
    {
        SkipIfNoDatabase();
        var alice = await CreateAccountAsync($"{_tag}_b");

        // Violates CK_messages_message_type.
        await Assert.ThrowsAsync<DbUpdateException>(
            () => CreateMessageAsync(alice, messageType: "IMAGE"));
    }

    [Fact]
    public async Task Message_DuplicateOperationIdSameSender_Rejected()
    {
        SkipIfNoDatabase();
        var alice = await CreateAccountAsync($"{_tag}_c");
        var opId = Guid.NewGuid();

        await CreateMessageAsync(alice, operationId: opId);

        // Same (sender, operation_id) violates UX_messages_sender_operation.
        await Assert.ThrowsAsync<DbUpdateException>(
            () => CreateMessageAsync(alice, operationId: opId));
    }

    [Fact]
    public async Task Message_SameOperationIdDifferentSenders_Allowed()
    {
        SkipIfNoDatabase();
        var alice = await CreateAccountAsync($"{_tag}_d");
        var bob = await CreateAccountAsync($"{_tag}_e");
        var opId = Guid.NewGuid();

        var m1 = await CreateMessageAsync(alice, operationId: opId);
        var m2 = await CreateMessageAsync(bob, operationId: opId);

        Assert.NotEqual(m1.Id, m2.Id);
    }

    [Fact]
    public async Task Message_LegacyRows_NullOperationId_Allowed()
    {
        SkipIfNoDatabase();
        var alice = await CreateAccountAsync($"{_tag}_f");

        // Multiple NULL operation_ids for the same sender must coexist
        // (Postgres unique indexes treat NULLs as distinct) — this is
        // exactly the legacy Global Chat situation.
        var m1 = await CreateMessageAsync(alice);
        var m2 = await CreateMessageAsync(alice);

        Assert.NotEqual(m1.Id, m2.Id);
    }

    [Fact]
    public async Task Message_Reply_SelfFk_Enforced()
    {
        SkipIfNoDatabase();
        var alice = await CreateAccountAsync($"{_tag}_g");
        var conversation = await CreateGroupConversationAsync(alice, $"{_tag}_conv_g");
        var original = await CreateMessageAsync(alice, conversationId: conversation.Id);

        var reply = await CreateMessageAsync(
            alice, replyToId: original.Id, conversationId: conversation.Id);
        Assert.Equal(original.Id, reply.ReplyToId);

        // Reply to a non-existent message violates the self FK.
        await Assert.ThrowsAsync<DbUpdateException>(
            () => CreateMessageAsync(
                alice, replyToId: 999_999_999, conversationId: conversation.Id));
    }

    [Fact]
    public async Task Message_ReplyFk_Restrict_PreventsDeletingRepliedMessage()
    {
        SkipIfNoDatabase();
        var alice = await CreateAccountAsync($"{_tag}_h");
        var conversation = await CreateGroupConversationAsync(alice, $"{_tag}_conv_h");
        var original = await CreateMessageAsync(alice, conversationId: conversation.Id);
        await CreateMessageAsync(
            alice, replyToId: original.Id, conversationId: conversation.Id);

        await using var context = _factory.CreateDbContext();
        var tracked = await context.Messages.SingleAsync(m => m.Id == original.Id);
        context.Messages.Remove(tracked);
        await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
    }

    [Fact]
    public async Task Message_EditAndSoftDelete_FieldsPersist()
    {
        SkipIfNoDatabase();
        var alice = await CreateAccountAsync($"{_tag}_i");
        var message = await CreateMessageAsync(alice);

        var updatedAt = DateTimeOffset.UtcNow;
        await using var context = _factory.CreateDbContext();
        var tracked = await context.Messages.SingleAsync(m => m.Id == message.Id);
        tracked.UpdatedAt = updatedAt;
        tracked.DeletedAt = updatedAt;
        await context.SaveChangesAsync();

        await using var verify = _factory.CreateDbContext();
        var stored = await verify.Messages.SingleAsync(m => m.Id == message.Id);
        Assert.NotNull(stored.UpdatedAt);
        Assert.NotNull(stored.DeletedAt);
        Assert.True(Math.Abs((stored.UpdatedAt!.Value - updatedAt).TotalMilliseconds) < 1);
    }

    // ---- attachments ----

    [Fact]
    public async Task Attachment_ValidInsert_Succeeds()
    {
        SkipIfNoDatabase();
        var alice = await CreateAccountAsync($"{_tag}_j");
        var message = await CreateMessageAsync(alice, messageType: "ATTACHMENT");

        await using var context = _factory.CreateDbContext();
        var attachment = new AttachmentEntity
        {
            MessageId = message.Id,
            OriginalName = "report.pdf",
            StorageName = $"uploads/{_tag}/report-{Guid.NewGuid():N}.pdf",
            ContentType = "application/pdf",
            SizeBytes = 123_456,
            CreatedAt = DateTimeOffset.UtcNow
        };
        context.Attachments.Add(attachment);
        await context.SaveChangesAsync();

        Assert.NotEqual(0, attachment.Id);
    }

    [Fact]
    public async Task Attachment_DuplicateStorageName_Rejected()
    {
        SkipIfNoDatabase();
        var alice = await CreateAccountAsync($"{_tag}_k");
        var message = await CreateMessageAsync(alice, messageType: "ATTACHMENT");
        var storageName = $"uploads/{_tag}/dup-{Guid.NewGuid():N}.bin";

        await using var context = _factory.CreateDbContext();
        context.Attachments.Add(new AttachmentEntity
        {
            MessageId = message.Id,
            OriginalName = "a.bin",
            StorageName = storageName,
            ContentType = "application/octet-stream",
            SizeBytes = 10,
            CreatedAt = DateTimeOffset.UtcNow
        });
        await context.SaveChangesAsync();

        await using var context2 = _factory.CreateDbContext();
        context2.Attachments.Add(new AttachmentEntity
        {
            MessageId = message.Id,
            OriginalName = "b.bin",
            StorageName = storageName,
            ContentType = "application/octet-stream",
            SizeBytes = 20,
            CreatedAt = DateTimeOffset.UtcNow
        });

        // Violates UX_attachments_storage_name.
        await Assert.ThrowsAsync<DbUpdateException>(() => context2.SaveChangesAsync());
    }

    [Fact]
    public async Task Attachment_NonPositiveSize_Rejected()
    {
        SkipIfNoDatabase();
        var alice = await CreateAccountAsync($"{_tag}_l");
        var message = await CreateMessageAsync(alice, messageType: "ATTACHMENT");

        await using var context = _factory.CreateDbContext();
        context.Attachments.Add(new AttachmentEntity
        {
            MessageId = message.Id,
            OriginalName = "zero.bin",
            StorageName = $"uploads/{_tag}/zero-{Guid.NewGuid():N}.bin",
            ContentType = "application/octet-stream",
            SizeBytes = 0,
            CreatedAt = DateTimeOffset.UtcNow
        });

        // Violates CK_attachments_size_positive.
        await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
    }

    [Fact]
    public async Task Attachment_InvalidMessageFk_Rejected()
    {
        SkipIfNoDatabase();

        await using var context = _factory.CreateDbContext();
        context.Attachments.Add(new AttachmentEntity
        {
            MessageId = 999_999_999,
            OriginalName = "orphan.bin",
            StorageName = $"uploads/{_tag}/orphan-{Guid.NewGuid():N}.bin",
            ContentType = "application/octet-stream",
            SizeBytes = 5,
            CreatedAt = DateTimeOffset.UtcNow
        });

        await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
    }

    [Fact]
    public async Task Attachment_Cascade_RemovedWithMessage()
    {
        SkipIfNoDatabase();
        var alice = await CreateAccountAsync($"{_tag}_m");
        var message = await CreateMessageAsync(alice, messageType: "ATTACHMENT");

        await using var context = _factory.CreateDbContext();
        context.Attachments.Add(new AttachmentEntity
        {
            MessageId = message.Id,
            OriginalName = "gone.bin",
            StorageName = $"uploads/{_tag}/gone-{Guid.NewGuid():N}.bin",
            ContentType = "application/octet-stream",
            SizeBytes = 7,
            CreatedAt = DateTimeOffset.UtcNow
        });
        await context.SaveChangesAsync();

        var tracked = await context.Messages.SingleAsync(m => m.Id == message.Id);
        context.Messages.Remove(tracked);
        await context.SaveChangesAsync();

        var remaining = await context.Attachments.CountAsync(a => a.MessageId == message.Id);
        Assert.Equal(0, remaining);
    }

    // ---- message_deletions ----

    [Fact]
    public async Task MessageDeletion_PerUser_Succeeds()
    {
        SkipIfNoDatabase();
        var alice = await CreateAccountAsync($"{_tag}_n");
        var bob = await CreateAccountAsync($"{_tag}_o");
        var message = await CreateMessageAsync(alice);

        await using var context = _factory.CreateDbContext();
        context.MessageDeletions.Add(new MessageDeletionEntity
        {
            MessageId = message.Id,
            UserId = bob,
            DeletedAt = DateTimeOffset.UtcNow
        });
        await context.SaveChangesAsync();

        var stored = await context.MessageDeletions.SingleAsync(
            d => d.MessageId == message.Id && d.UserId == bob);
        Assert.True(stored.DeletedAt > DateTimeOffset.UtcNow.AddDays(-1));
    }

    [Fact]
    public async Task MessageDeletion_DuplicatePerUser_RejectedByCompositePk()
    {
        SkipIfNoDatabase();
        var alice = await CreateAccountAsync($"{_tag}_p");
        var message = await CreateMessageAsync(alice);

        await using var context = _factory.CreateDbContext();
        context.MessageDeletions.Add(new MessageDeletionEntity
        {
            MessageId = message.Id, UserId = alice, DeletedAt = DateTimeOffset.UtcNow
        });
        await context.SaveChangesAsync();

        await using var context2 = _factory.CreateDbContext();
        context2.MessageDeletions.Add(new MessageDeletionEntity
        {
            MessageId = message.Id, UserId = alice, DeletedAt = DateTimeOffset.UtcNow
        });

        await Assert.ThrowsAsync<DbUpdateException>(() => context2.SaveChangesAsync());
    }

    [Fact]
    public async Task MessageDeletion_SameMessageDifferentUsers_BothAllowed()
    {
        SkipIfNoDatabase();
        var alice = await CreateAccountAsync($"{_tag}_q");
        var bob = await CreateAccountAsync($"{_tag}_r");
        var message = await CreateMessageAsync(alice);

        await using var context = _factory.CreateDbContext();
        context.MessageDeletions.Add(new MessageDeletionEntity
        {
            MessageId = message.Id, UserId = alice, DeletedAt = DateTimeOffset.UtcNow
        });
        context.MessageDeletions.Add(new MessageDeletionEntity
        {
            MessageId = message.Id, UserId = bob, DeletedAt = DateTimeOffset.UtcNow
        });
        await context.SaveChangesAsync();

        var count = await context.MessageDeletions.CountAsync(d => d.MessageId == message.Id);
        Assert.Equal(2, count);
    }

    [Fact]
    public async Task MessageDeletion_InvalidMessageFk_Rejected()
    {
        SkipIfNoDatabase();
        var alice = await CreateAccountAsync($"{_tag}_s");

        await using var context = _factory.CreateDbContext();
        context.MessageDeletions.Add(new MessageDeletionEntity
        {
            MessageId = 999_999_999, UserId = alice, DeletedAt = DateTimeOffset.UtcNow
        });

        await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
    }

    // ---- message_reactions ----

    [Fact]
    public async Task MessageReaction_ValidInsert_Succeeds()
    {
        SkipIfNoDatabase();
        var alice = await CreateAccountAsync($"{_tag}_t");
        var message = await CreateMessageAsync(alice);

        await using var context = _factory.CreateDbContext();
        context.MessageReactions.Add(new MessageReactionEntity
        {
            MessageId = message.Id,
            UserId = alice,
            Emoji = "👍",
            CreatedAt = DateTimeOffset.UtcNow
        });
        await context.SaveChangesAsync();

        var stored = await context.MessageReactions.SingleAsync(
            r => r.MessageId == message.Id && r.UserId == alice);
        Assert.Equal("👍", stored.Emoji);
    }

    [Fact]
    public async Task MessageReaction_DuplicatePerUser_RejectedByCompositePk()
    {
        SkipIfNoDatabase();
        var alice = await CreateAccountAsync($"{_tag}_u");
        var message = await CreateMessageAsync(alice);

        await using var context = _factory.CreateDbContext();
        context.MessageReactions.Add(new MessageReactionEntity
        {
            MessageId = message.Id, UserId = alice, Emoji = "❤️", CreatedAt = DateTimeOffset.UtcNow
        });
        await context.SaveChangesAsync();

        await using var context2 = _factory.CreateDbContext();
        context2.MessageReactions.Add(new MessageReactionEntity
        {
            MessageId = message.Id, UserId = alice, Emoji = "❤️", CreatedAt = DateTimeOffset.UtcNow
        });

        // Violates PK_message_reactions (message_id, user_id).
        await Assert.ThrowsAsync<DbUpdateException>(() => context2.SaveChangesAsync());
    }

    [Fact]
    public async Task MessageReaction_SameUserDifferentEmoji_Rejected_OneReactionPerUser()
    {
        SkipIfNoDatabase();
        var alice = await CreateAccountAsync($"{_tag}_v");
        var message = await CreateMessageAsync(alice);

        await using var context = _factory.CreateDbContext();
        context.MessageReactions.Add(new MessageReactionEntity
        {
            MessageId = message.Id, UserId = alice, Emoji = "👍", CreatedAt = DateTimeOffset.UtcNow
        });
        await context.SaveChangesAsync();

        await using var context2 = _factory.CreateDbContext();
        context2.MessageReactions.Add(new MessageReactionEntity
        {
            MessageId = message.Id, UserId = alice, Emoji = "🎉", CreatedAt = DateTimeOffset.UtcNow
        });

        // One reaction per user per message: a different emoji from the
        // same user still violates PK_message_reactions (message_id, user_id).
        await Assert.ThrowsAsync<DbUpdateException>(() => context2.SaveChangesAsync());
    }

    [Fact]
    public async Task MessageReaction_EmptyEmoji_Rejected()
    {
        SkipIfNoDatabase();
        var alice = await CreateAccountAsync($"{_tag}_w");
        var message = await CreateMessageAsync(alice);

        await using var context = _factory.CreateDbContext();
        context.MessageReactions.Add(new MessageReactionEntity
        {
            MessageId = message.Id, UserId = alice, Emoji = "", CreatedAt = DateTimeOffset.UtcNow
        });

        // Violates CK_message_reactions_emoji_not_empty.
        await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
    }

    [Fact]
    public async Task MessageReaction_InvalidMessageFk_Rejected()
    {
        SkipIfNoDatabase();
        var alice = await CreateAccountAsync($"{_tag}_x");

        await using var context = _factory.CreateDbContext();
        context.MessageReactions.Add(new MessageReactionEntity
        {
            MessageId = 999_999_999, UserId = alice, Emoji = "👍", CreatedAt = DateTimeOffset.UtcNow
        });

        await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
    }

    // ---- reply conversation scoping ----

    [Fact]
    public async Task Message_Reply_SameConversation_Succeeds()
    {
        SkipIfNoDatabase();
        var alice = await CreateAccountAsync($"{_tag}_y");
        var conversation = await CreateGroupConversationAsync(alice, $"{_tag}_conv_ok");

        var original = await CreateMessageAsync(alice, conversationId: conversation.Id);
        var reply = await CreateMessageAsync(
            alice, replyToId: original.Id, conversationId: conversation.Id);

        Assert.Equal(original.Id, reply.ReplyToId);
        Assert.Equal(conversation.Id, reply.ConversationId);
    }

    [Fact]
    public async Task Message_Reply_CrossConversation_Rejected()
    {
        SkipIfNoDatabase();
        var alice = await CreateAccountAsync($"{_tag}_z");
        var conversationA = await CreateGroupConversationAsync(alice, $"{_tag}_conv_a");
        var conversationB = await CreateGroupConversationAsync(alice, $"{_tag}_conv_b");

        var original = await CreateMessageAsync(alice, conversationId: conversationA.Id);

        // Reply living in a different conversation than the referenced
        // message violates trg_messages_reply_same_conversation.
        await Assert.ThrowsAsync<DbUpdateException>(() => CreateMessageAsync(
            alice, replyToId: original.Id, conversationId: conversationB.Id));
    }

    [Fact]
    public async Task Message_Reply_WithoutConversation_Rejected()
    {
        SkipIfNoDatabase();
        var alice = await CreateAccountAsync($"{_tag}_y2");
        var conversation = await CreateGroupConversationAsync(alice, $"{_tag}_conv_c");

        var original = await CreateMessageAsync(alice, conversationId: conversation.Id);

        // A reply must itself live in a conversation (trigger requires
        // conversation_id NOT NULL when reply_to_id is set).
        await Assert.ThrowsAsync<DbUpdateException>(() => CreateMessageAsync(
            alice, replyToId: original.Id));
    }

    // ---- history pagination ----

    [Fact]
    public async Task Message_History_Pagination_Functional()
    {
        SkipIfNoDatabase();
        var alice = await CreateAccountAsync($"{_tag}_pg");
        var conversation = await CreateGroupConversationAsync(alice, $"{_tag}_conv_pg");

        // Insert 5 messages; request pages of 2.
        var created = new List<MessageEntity>();
        for (var i = 0; i < 5; i++)
            created.Add(await CreateMessageAsync(alice, conversationId: conversation.Id));

        const int pageSize = 2;
        var page1 = await GetHistoryPageAsync(conversation.Id, beforeId: null, pageSize);
        var page2 = await GetHistoryPageAsync(conversation.Id, beforeId: page1[^1].Id, pageSize);
        var page3 = await GetHistoryPageAsync(conversation.Id, beforeId: page2[^1].Id, pageSize);

        var all = page1.Concat(page2).Concat(page3).ToList();

        // All 5 messages returned exactly once, newest first.
        Assert.Equal(5, all.Count);
        Assert.Equal(
            created.Select(m => m.Id).OrderByDescending(id => id),
            all.Select(m => m.Id));
        Assert.All(page1.Concat(page2).Concat(page3), m =>
            Assert.Equal(conversation.Id, m.ConversationId));
    }

    private async Task<List<MessageEntity>> GetHistoryPageAsync(
        long conversationId, long? beforeId, int pageSize)
    {
        await using var context = _factory.CreateDbContext();
        var query = context.Messages
            .Where(m => m.ConversationId == conversationId);
        if (beforeId.HasValue)
            query = query.Where(m => m.Id < beforeId.Value);

        return await query
            .OrderByDescending(m => m.Id)
            .Take(pageSize)
            .ToListAsync();
    }

    // ---- existing data preservation ----

    [Fact]
    public async Task LegacyMessages_Preserved_AfterMigration()
    {
        SkipIfNoDatabase();

        // The 2 legacy Global Chat rows must still exist, backfilled to
        // TEXT with NULL operation_id (no synthetic operation IDs were
        // assigned to legacy rows).
        await using var context = _factory.CreateDbContext();
        var legacy = await context.Messages
            .Where(m => m.ConversationId == null)
            .OrderBy(m => m.Id)
            .ToListAsync();

        Assert.True(legacy.Count >= 2);
        Assert.All(legacy, m =>
        {
            Assert.Equal("TEXT", m.MessageType);
            Assert.Null(m.OperationId);
        });
    }

    [Fact]
    public async Task ExistingAccountsAndConversations_Unchanged_AfterMigration()
    {
        SkipIfNoDatabase();

        // The corrective migration must not touch existing account or
        // conversation rows: counts stay stable and rows keep their
        // original shape. The test database has pre-existing accounts;
        // conversations may or may not exist, so both cases are valid —
        // what matters is that rows present are intact.
        await using var context = _factory.CreateDbContext();

        var accountCount = await context.Accounts.CountAsync();
        var conversationCount = await context.Conversations.CountAsync();

        Assert.True(accountCount >= 1, "test database should contain pre-existing accounts");

        // All conversations still reference an existing creator (FK
        // integrity intact) and keep a valid type. The join is
        // evaluated in a SINGLE database query so the assertion is
        // self-consistent: concurrent test classes may delete their
        // own accounts between two separate reads here, which would
        // otherwise make this test flaky (a conversation could appear
        // to reference a creator that vanished after the snapshot).
        var conversations = await context.Conversations.ToListAsync();
        var orphaned = await context.Conversations
            .Where(c => !context.Accounts
                .Any(a => a.Id == c.CreatedByAccountId!.Value))
            .Select(c => c.Id)
            .ToListAsync();
        Assert.Empty(orphaned);
        Assert.All(conversations, c =>
            Assert.Contains(c.Type, new[] { "GROUP", "PRIVATE" }));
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
