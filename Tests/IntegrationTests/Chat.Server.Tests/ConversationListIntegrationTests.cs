using Chat.Server.Core;
using Chat.Server.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Chat.Server.Tests;

/// <summary>
/// M4-T6 integration tests for the PRIVATE conversation list against
/// a real PostgreSQL database (securechat_test). Covers the P0 rules:
/// empty list, conversation without messages, conversation with
/// messages (correct preview + timestamp), ordering by recent
/// activity, active-participant filtering, non-participant isolation,
/// blocked conversation remains listed, and existing-conversation
/// reuse (find-or-create never duplicates). Skipped entirely when
/// CHATAPP_TEST_DB is not set. Synthetic data only; cleans up its own
/// rows (FK-safe order).
/// </summary>
public sealed class ConversationListIntegrationTests : IAsyncLifetime
{
    private const string EnvVar = "CHATAPP_TEST_DB";

    private readonly string? _connectionString =
        Environment.GetEnvironmentVariable(EnvVar);

    private ConversationListDbContextFactoryStub? _factory;
    private EfConversationRepository? _conversations;
    private EfMessageRepository? _messages;
    private EfFriendRepository? _friends;

    // Unique prefix per test-class instance so concurrent xUnit
    // classes sharing the database never collide.
    private readonly string _tag = $"cl{Guid.NewGuid():N}"[..8];
    private readonly List<long> _accountIds = [];

    public Task InitializeAsync()
    {
        if (_connectionString is not null)
        {
            _factory = new ConversationListDbContextFactoryStub(_connectionString);
            _conversations = new EfConversationRepository(_factory);
            _messages = new EfMessageRepository(_factory);
            _friends = new EfFriendRepository(_factory);
        }
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        if (_factory is null) return;

        // FK-safe cleanup: social tables first, then messages,
        // then accounts (same order as PrivateMessagingIntegrationTests).
        await using var context = await _factory.CreateDbContextAsync();
        var accountIds = _accountIds.ToList();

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

        var conversationIds = await context.Conversations
            .Where(c => c.Members.Any(m => accountIds.Contains(m.AccountId)))
            .Select(c => c.Id)
            .ToListAsync();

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

        await context.Accounts
            .Where(a => accountIds.Contains(a.Id))
            .ExecuteDeleteAsync();
    }

    private void SkipIfNoDatabase()
    {
        if (_connectionString is null)
            throw new ConversationListSkipException(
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

    private async Task SaveMessageAsync(
        long conversationId, long senderId, string text)
    {
        var saved = await _messages!.SavePrivateAsync(
            conversationId, senderId, Guid.NewGuid(), text);
        Assert.NotNull(saved);
    }

    // ------------------------------------------------------------------
    // List content
    // ------------------------------------------------------------------

    [Fact]
    public async Task List_NoConversations_ReturnsEmpty()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("a");

        var rows = await _conversations!.ListPrivateConversationsAsync(alice);

        Assert.Empty(rows);
    }

    [Fact]
    public async Task List_ConversationWithoutMessages_AppearsWithNullPreview()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("a");
        long bob = await CreateAccountAsync("b");

        var (_, conversation) = await _conversations!.FindOrCreatePrivateAsync(alice, bob);

        var rows = await _conversations.ListPrivateConversationsAsync(alice);

        Assert.Single(rows);
        var row = rows[0];
        Assert.Equal(conversation!.ConversationId, row.ConversationId);
        Assert.Equal(bob, row.OtherAccountId);
        Assert.Equal($"{_tag}_b", row.OtherUsername);
        Assert.Null(row.LastMessagePreview);
        Assert.Null(row.LastMessageAtUtc);
    }

    [Fact]
    public async Task List_ConversationWithMessages_ReturnsCorrectPreviewAndTimestamp()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("a");
        long bob = await CreateAccountAsync("b");

        var (_, conversation) = await _conversations!.FindOrCreatePrivateAsync(alice, bob);
        await SaveMessageAsync(conversation!.ConversationId, alice, "first message");
        await SaveMessageAsync(conversation.ConversationId, bob, "last message");

        var rows = await _conversations.ListPrivateConversationsAsync(alice);

        Assert.Single(rows);
        var row = rows[0];
        Assert.Equal(conversation.ConversationId, row.ConversationId);
        Assert.Equal("last message", row.LastMessagePreview);
        Assert.NotNull(row.LastMessageAtUtc);
    }

    [Fact]
    public async Task List_OrderedByMostRecentActivity()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("a");
        long bob = await CreateAccountAsync("b");
        long carol = await CreateAccountAsync("c");

        var (_, convBob) = await _conversations!.FindOrCreatePrivateAsync(alice, bob);
        var (_, convCarol) = await _conversations.FindOrCreatePrivateAsync(alice, carol);

        // bob conversation gets the OLDER message, carol the newer one.
        await SaveMessageAsync(convBob!.ConversationId, alice, "older");
        await Task.Delay(20);
        await SaveMessageAsync(convCarol!.ConversationId, alice, "newer");

        var rows = await _conversations.ListPrivateConversationsAsync(alice);

        Assert.Equal(2, rows.Count);
        Assert.Equal(convCarol.ConversationId, rows[0].ConversationId);
        Assert.Equal(convBob.ConversationId, rows[1].ConversationId);
    }

    [Fact]
    public async Task List_ConversationWithoutMessages_SortsByCreation_NewestFirst()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("a");
        long bob = await CreateAccountAsync("b");
        long carol = await CreateAccountAsync("c");

        var (_, convBob) = await _conversations!.FindOrCreatePrivateAsync(alice, bob);
        await Task.Delay(20);
        var (_, convCarol) = await _conversations.FindOrCreatePrivateAsync(alice, carol);

        var rows = await _conversations.ListPrivateConversationsAsync(alice);

        Assert.Equal(2, rows.Count);
        // No messages anywhere: newest-created conversation first.
        Assert.Equal(convCarol!.ConversationId, rows[0].ConversationId);
        Assert.Equal(convBob!.ConversationId, rows[1].ConversationId);
    }

    // ------------------------------------------------------------------
    // Authorization & isolation
    // ------------------------------------------------------------------

    [Fact]
    public async Task List_NonParticipant_SeesNothing()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("a");
        long bob = await CreateAccountAsync("b");
        long mallory = await CreateAccountAsync("m");

        var (_, conversation) = await _conversations!.FindOrCreatePrivateAsync(alice, bob);
        await SaveMessageAsync(conversation!.ConversationId, alice, "secret");

        var rows = await _conversations.ListPrivateConversationsAsync(mallory);

        Assert.Empty(rows);
    }

    [Fact]
    public async Task List_EachParticipant_SeesOwnRow_WithOtherAsPeer()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("a");
        long bob = await CreateAccountAsync("b");

        var (_, conversation) = await _conversations!.FindOrCreatePrivateAsync(alice, bob);
        await SaveMessageAsync(conversation!.ConversationId, alice, "hi bob");

        var aliceRows = await _conversations.ListPrivateConversationsAsync(alice);
        var bobRows = await _conversations.ListPrivateConversationsAsync(bob);

        Assert.Single(aliceRows);
        Assert.Single(bobRows);
        Assert.Equal(bob, aliceRows[0].OtherAccountId);
        Assert.Equal($"{_tag}_b", aliceRows[0].OtherUsername);
        Assert.Equal(alice, bobRows[0].OtherAccountId);
        Assert.Equal($"{_tag}_a", bobRows[0].OtherUsername);
        // Both participants see the same last message.
        Assert.Equal("hi bob", aliceRows[0].LastMessagePreview);
        Assert.Equal("hi bob", bobRows[0].LastMessagePreview);
    }

    // ------------------------------------------------------------------
    // Blocking & reuse
    // ------------------------------------------------------------------

    [Fact]
    public async Task List_BlockedConversation_RemainsListed()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("a");
        long bob = await CreateAccountAsync("b");

        var (_, conversation) = await _conversations!.FindOrCreatePrivateAsync(alice, bob);
        await SaveMessageAsync(conversation!.ConversationId, alice, "before block");

        // Bob blocks Alice (directional row; the bidirectional send
        // policy reads it in both directions, but the LIST must not
        // filter on it — M4-T6 rule 9).
        await _friends!.BlockUserAsync(bob, alice);

        var aliceRows = await _conversations.ListPrivateConversationsAsync(alice);
        var bobRows = await _conversations.ListPrivateConversationsAsync(bob);

        Assert.Single(aliceRows);
        Assert.Single(bobRows);
        Assert.Equal("before block", aliceRows[0].LastMessagePreview);
        Assert.Equal("before block", bobRows[0].LastMessagePreview);
    }

    [Fact]
    public async Task List_ExistingConversationReuse_NoDuplicates()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("a");
        long bob = await CreateAccountAsync("b");

        var (status1, conv1) = await _conversations!.FindOrCreatePrivateAsync(alice, bob);
        var (status2, conv2) = await _conversations.FindOrCreatePrivateAsync(bob, alice);

        Assert.Equal(PrivateConversationStatus.Created, status1);
        Assert.Equal(PrivateConversationStatus.Found, status2);
        Assert.Equal(conv1!.ConversationId, conv2!.ConversationId);

        var rows = await _conversations.ListPrivateConversationsAsync(alice);

        Assert.Single(rows);
    }

    [Fact]
    public async Task List_SoftDeletedConversation_Excluded()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("a");
        long bob = await CreateAccountAsync("b");

        var (_, conversation) = await _conversations!.FindOrCreatePrivateAsync(alice, bob);

        // Soft-delete the conversation directly (no public API yet).
        await using var context = await _factory!.CreateDbContextAsync();
        var entity = await context.Conversations
            .SingleAsync(c => c.Id == conversation!.ConversationId);
        entity.DeletedAt = DateTimeOffset.UtcNow;
        await context.SaveChangesAsync();

        var rows = await _conversations.ListPrivateConversationsAsync(alice);

        Assert.Empty(rows);
    }

    [Fact]
    public async Task List_DeletedMessage_NotUsedAsPreview()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("a");
        long bob = await CreateAccountAsync("b");

        var (_, conversation) = await _conversations!.FindOrCreatePrivateAsync(alice, bob);
        await SaveMessageAsync(conversation!.ConversationId, alice, "to be deleted");
        await SaveMessageAsync(conversation.ConversationId, alice, "kept");

        // Soft-delete the newest message directly.
        await using var context = await _factory!.CreateDbContextAsync();
        var entity = await context.Messages
            .Where(m => m.ConversationId == conversation.ConversationId &&
                        m.Content == "kept")
            .SingleAsync();
        entity.DeletedAt = DateTimeOffset.UtcNow;
        await context.SaveChangesAsync();

        var rows = await _conversations.ListPrivateConversationsAsync(alice);

        Assert.Single(rows);
        Assert.Equal("to be deleted", rows[0].LastMessagePreview);
    }

    private sealed class ConversationListSkipException : Exception
    {
        public ConversationListSkipException(string reason) : base(reason) { }
    }

    private sealed class ConversationListDbContextFactoryStub : IDbContextFactory<ChatDbContext>
    {
        private readonly string _cs;
        public ConversationListDbContextFactoryStub(string cs) => _cs = cs;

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
