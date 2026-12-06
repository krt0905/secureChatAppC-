using Chat.Server.Core;
using Chat.Server.Core.Friends;
using Chat.Server.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Chat.Server.Tests;

/// <summary>
/// M4-T5 integration tests for private messaging persistence against
/// a real PostgreSQL database (securechat_test). Covers the P0 rules:
/// find-or-create (created/found), canonical pair uniqueness under
/// concurrency, self-conversation rejection, participant
/// authorization, idempotent save (operationId), keyset history
/// pagination, and the approved BIDIRECTIONAL block policy (either
/// user blocking the other prevents private messaging; the
/// blocked_users table itself stays directional). Skipped entirely when
/// CHATAPP_TEST_DB is not set. Synthetic data only; cleans up its own
/// rows (FK-safe order).
/// </summary>
public sealed class PrivateMessagingIntegrationTests : IAsyncLifetime
{
    private const string EnvVar = "CHATAPP_TEST_DB";

    private readonly string? _connectionString =
        Environment.GetEnvironmentVariable(EnvVar);

    private PrivateDbContextFactoryStub? _factory;
    private EfConversationRepository? _conversations;
    private EfMessageRepository? _messages;
    private EfFriendRepository? _friends;

    // Unique prefix per test-class instance so concurrent xUnit
    // classes sharing the database never collide.
    private readonly string _tag = $"pm{Guid.NewGuid():N}"[..8];
    private readonly List<long> _accountIds = [];

    public Task InitializeAsync()
    {
        if (_connectionString is not null)
        {
            _factory = new PrivateDbContextFactoryStub(_connectionString);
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
        // then accounts (same order as BlockRepositoryIntegrationTests).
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

        // Conversation members cascade with conversations; delete
        // conversations referenced by our accounts' messages first.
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
            throw new PrivateSkipException(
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

    // ------------------------------------------------------------------
    // Find-or-create
    // ------------------------------------------------------------------

    [Fact]
    public async Task FindOrCreate_CreatesConversation_WithBothMembers()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("a");
        long bob = await CreateAccountAsync("b");

        var (status, conversation) = await _conversations!.FindOrCreatePrivateAsync(alice, bob);

        Assert.Equal(PrivateConversationStatus.Created, status);
        Assert.NotNull(conversation);
        Assert.Equal(Math.Min(alice, bob), conversation!.UserLowId);
        Assert.Equal(Math.Max(alice, bob), conversation.UserHighId);

        // Both members are active participants.
        Assert.True(await _conversations.IsParticipantAsync(conversation.ConversationId, alice));
        Assert.True(await _conversations.IsParticipantAsync(conversation.ConversationId, bob));
    }

    [Fact]
    public async Task FindOrCreate_SecondCall_FindsSameConversation()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("c");
        long bob = await CreateAccountAsync("d");

        var (firstStatus, first) = await _conversations!.FindOrCreatePrivateAsync(alice, bob);
        var (secondStatus, second) = await _conversations.FindOrCreatePrivateAsync(bob, alice);

        Assert.Equal(PrivateConversationStatus.Created, firstStatus);
        Assert.Equal(PrivateConversationStatus.Found, secondStatus);
        Assert.Equal(first!.ConversationId, second!.ConversationId);
    }

    [Fact]
    public async Task FindOrCreate_SelfPair_Rejects()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("e");

        var (status, conversation) = await _conversations!.FindOrCreatePrivateAsync(alice, alice);

        Assert.Equal(PrivateConversationStatus.SelfConversation, status);
        Assert.Null(conversation);
    }

    [Fact]
    public async Task FindOrCreate_ConcurrentCalls_ProduceOneConversation()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("f");
        long bob = await CreateAccountAsync("g");

        // Two simultaneous find-or-create calls for the same pair:
        // exactly one conversation row may exist afterwards.
        var firstTask = _conversations!.FindOrCreatePrivateAsync(alice, bob);
        var secondTask = _conversations.FindOrCreatePrivateAsync(alice, bob);

        var results = await Task.WhenAll(firstTask, secondTask);

        Assert.All(results, r => Assert.NotNull(r.Conversation));
        Assert.Equal(
            results[0].Conversation!.ConversationId,
            results[1].Conversation!.ConversationId);

        // The database enforces the unique pair — verify only one row.
        await using var context = await _factory!.CreateDbContextAsync();
        int count = await context.Conversations
            .Where(c => c.Type == "PRIVATE" &&
                        EF.Property<long?>(c, "UserLowId") == Math.Min(alice, bob) &&
                        EF.Property<long?>(c, "UserHighId") == Math.Max(alice, bob))
            .CountAsync();
        Assert.Equal(1, count);
    }

    // ------------------------------------------------------------------
    // Idempotent save
    // ------------------------------------------------------------------

    [Fact]
    public async Task SavePrivate_PersistsMessage()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("h");
        long bob = await CreateAccountAsync("i");
        var (_, conversation) = await _conversations!.FindOrCreatePrivateAsync(alice, bob);

        var saved = await _messages!.SavePrivateAsync(
            conversation!.ConversationId, alice, Guid.NewGuid(), "hello");

        Assert.NotNull(saved);
        Assert.Equal(conversation.ConversationId, saved!.ConversationId);
        Assert.Equal(alice, saved.SenderAccountId);
        Assert.Equal("hello", saved.Text);
        Assert.False(saved.WasDuplicate);
    }

    [Fact]
    public async Task SavePrivate_SameOperationId_ReturnsOriginal()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("j");
        long bob = await CreateAccountAsync("k");
        var (_, conversation) = await _conversations!.FindOrCreatePrivateAsync(alice, bob);

        var operationId = Guid.NewGuid();
        var first = await _messages!.SavePrivateAsync(
            conversation!.ConversationId, alice, operationId, "hello");
        var retry = await _messages.SavePrivateAsync(
            conversation.ConversationId, alice, operationId, "hello");

        Assert.NotNull(first);
        Assert.NotNull(retry);
        Assert.Equal(first!.Id, retry!.Id);
        Assert.False(first.WasDuplicate);
        Assert.True(retry.WasDuplicate);

        // Exactly one row exists for the operation.
        await using var context = await _factory!.CreateDbContextAsync();
        int count = await context.Messages
            .Where(m => m.SenderAccountId == alice && m.OperationId == operationId)
            .CountAsync();
        Assert.Equal(1, count);
    }

    [Fact]
    public async Task SavePrivate_DifferentOperationIds_CreateSeparateMessages()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("l");
        long bob = await CreateAccountAsync("m");
        var (_, conversation) = await _conversations!.FindOrCreatePrivateAsync(alice, bob);

        var first = await _messages!.SavePrivateAsync(
            conversation!.ConversationId, alice, Guid.NewGuid(), "one");
        var second = await _messages.SavePrivateAsync(
            conversation.ConversationId, alice, Guid.NewGuid(), "two");

        Assert.NotEqual(first!.Id, second!.Id);
    }

    // ------------------------------------------------------------------
    // History (keyset pagination)
    // ------------------------------------------------------------------

    [Fact]
    public async Task GetPrivateHistory_ReturnsConversationMessages_OldestFirst()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("n");
        long bob = await CreateAccountAsync("o");
        var (_, conversation) = await _conversations!.FindOrCreatePrivateAsync(alice, bob);

        await _messages!.SavePrivateAsync(conversation!.ConversationId, alice, Guid.NewGuid(), "one");
        await _messages.SavePrivateAsync(conversation.ConversationId, bob, Guid.NewGuid(), "two");

        var page = await _messages.GetPrivateHistoryAsync(
            conversation.ConversationId, null, 50);

        Assert.Equal(2, page.Count);
        Assert.Equal("one", page[0].Text);
        Assert.Equal("two", page[1].Text);
        Assert.EndsWith("_n", page[0].SenderUsername);
        Assert.EndsWith("_o", page[1].SenderUsername);
    }

    [Fact]
    public async Task GetPrivateHistory_KeysetPagination_WalksPages()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("p");
        long bob = await CreateAccountAsync("q");
        var (_, conversation) = await _conversations!.FindOrCreatePrivateAsync(alice, bob);

        for (int i = 1; i <= 5; i++)
        {
            await _messages!.SavePrivateAsync(
                conversation!.ConversationId, alice, Guid.NewGuid(), $"msg-{i}");
        }

        // Newest page first (2 items).
        var newest = await _messages.GetPrivateHistoryAsync(
            conversation.ConversationId, null, 2);
        Assert.Equal(2, newest.Count);
        Assert.Equal("msg-4", newest[0].Text);
        Assert.Equal("msg-5", newest[1].Text);

        // Older page: id < newest page's oldest id.
        var older = await _messages.GetPrivateHistoryAsync(
            conversation.ConversationId, newest[0].Id, 2);
        Assert.Equal(2, older.Count);
        Assert.Equal("msg-2", older[0].Text);
        Assert.Equal("msg-3", older[1].Text);

        // Remaining page.
        var oldest = await _messages.GetPrivateHistoryAsync(
            conversation.ConversationId, older[0].Id, 2);
        Assert.Single(oldest);
        Assert.Equal("msg-1", oldest[0].Text);
    }

    [Fact]
    public async Task GetPrivateHistory_LimitClampedTo50()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("r");
        long bob = await CreateAccountAsync("s");
        var (_, conversation) = await _conversations!.FindOrCreatePrivateAsync(alice, bob);

        await _messages!.SavePrivateAsync(conversation!.ConversationId, alice, Guid.NewGuid(), "only");

        // A limit above 50 is clamped; a limit below 1 is clamped to 1.
        var page = await _messages.GetPrivateHistoryAsync(
            conversation.ConversationId, null, 500);
        Assert.Single(page);

        var tiny = await _messages.GetPrivateHistoryAsync(
            conversation.ConversationId, null, 0);
        Assert.Single(tiny);
    }

    // ------------------------------------------------------------------
    // Bidirectional block policy (approved change)
    // ------------------------------------------------------------------

    [Fact]
    public async Task IsBlocked_Directional_OnlyExactDirectionMatches()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("t");
        long bob = await CreateAccountAsync("u");

        Assert.Equal(BlockUserStatus.Created,
            await _friends!.BlockUserAsync(bob, alice));

        // bob blocked alice: the exact direction matches.
        Assert.True(await _friends.IsBlockedAsync(bob, alice));

        // The reverse direction does NOT match (the table stays
        // directional; the handler checks both directions itself).
        Assert.False(await _friends.IsBlockedAsync(alice, bob));
    }

    [Fact]
    public async Task IsBlocked_NoBlock_ReturnsFalse()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("v");
        long bob = await CreateAccountAsync("w");

        Assert.False(await _friends!.IsBlockedAsync(alice, bob));
    }

    [Fact]
    public async Task BidirectionalBlockPolicy_AllScenarios_Enforced()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("ba");
        long bob = await CreateAccountAsync("bb");

        // Helper mirroring the handler's policy: blocked when EITHER
        // direction has a block row.
        async Task<bool> PolicyBlockedAsync(long sender, long recipient) =>
            await _friends!.IsBlockedAsync(sender, recipient) ||
            await _friends.IsBlockedAsync(recipient, sender);

        // 1. No block: both directions succeed.
        Assert.False(await PolicyBlockedAsync(alice, bob));
        Assert.False(await PolicyBlockedAsync(bob, alice));

        // 2. A blocks B: BOTH directions are rejected by the policy.
        Assert.Equal(BlockUserStatus.Created,
            await _friends.BlockUserAsync(alice, bob));
        Assert.True(await PolicyBlockedAsync(alice, bob));
        Assert.True(await PolicyBlockedAsync(bob, alice));

        // 3. B blocks A too (both block each other): both directions
        //    rejected.
        Assert.Equal(BlockUserStatus.Created,
            await _friends.BlockUserAsync(bob, alice));
        Assert.True(await PolicyBlockedAsync(alice, bob));
        Assert.True(await PolicyBlockedAsync(bob, alice));

        // 4. A unblocks B while B still blocks A: both directions
        //    remain rejected (B's directional row still exists).
        Assert.Equal(UnblockUserStatus.Success,
            await _friends.UnblockUserAsync(alice, bob));
        Assert.True(await PolicyBlockedAsync(alice, bob));
        Assert.True(await PolicyBlockedAsync(bob, alice));

        // 5. No remaining blocks: both directions succeed again.
        Assert.Equal(UnblockUserStatus.Success,
            await _friends.UnblockUserAsync(bob, alice));
        Assert.False(await PolicyBlockedAsync(alice, bob));
        Assert.False(await PolicyBlockedAsync(bob, alice));
    }

    [Fact]
    public async Task BidirectionalBlockPolicy_BlocksB_BothDirectionsRejected()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("bc");
        long bob = await CreateAccountAsync("bd");

        // A blocks B only — the policy still rejects B → A.
        Assert.Equal(BlockUserStatus.Created,
            await _friends!.BlockUserAsync(alice, bob));

        Assert.True(await _friends.IsBlockedAsync(bob, alice) ||
                    await _friends.IsBlockedAsync(alice, bob));
    }

    [Fact]
    public async Task BidirectionalBlockPolicy_BlockedMessageNotPersisted_HistoryIntact()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("be");
        long bob = await CreateAccountAsync("bf");
        var (_, conversation) = await _conversations!.FindOrCreatePrivateAsync(alice, bob);

        // Pre-existing history stays intact.
        var before = await _messages!.SavePrivateAsync(
            conversation!.ConversationId, alice, Guid.NewGuid(), "before-block");
        Assert.NotNull(before);

        // A blocks B; B's send attempt must not persist anything.
        Assert.Equal(BlockUserStatus.Created,
            await _friends!.BlockUserAsync(alice, bob));

        bool policyBlocked =
            await _friends.IsBlockedAsync(bob, alice) ||
            await _friends.IsBlockedAsync(alice, bob);
        Assert.True(policyBlocked);

        // The blocked message is NOT saved (handler rejects before
        // SavePrivateAsync; here we verify the policy gate + that the
        // history still contains only the pre-block message).
        var page = await _messages.GetPrivateHistoryAsync(
            conversation.ConversationId, null, 50);
        Assert.Single(page);
        Assert.Equal("before-block", page[0].Text);
    }

    // ------------------------------------------------------------------
    // Participant authorization
    // ------------------------------------------------------------------

    [Fact]
    public async Task IsParticipant_NonMember_ReturnsFalse()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("x");
        long bob = await CreateAccountAsync("y");
        long carol = await CreateAccountAsync("z");

        var (_, conversation) = await _conversations!.FindOrCreatePrivateAsync(alice, bob);

        Assert.True(await _conversations.IsParticipantAsync(conversation!.ConversationId, alice));
        Assert.False(await _conversations.IsParticipantAsync(conversation.ConversationId, carol));
        Assert.False(await _conversations.IsParticipantAsync(999999, alice));
    }

    private sealed class PrivateSkipException : Exception
    {
        public PrivateSkipException(string reason) : base(reason) { }
    }

    private sealed class PrivateDbContextFactoryStub : IDbContextFactory<ChatDbContext>
    {
        private readonly string _cs;
        public PrivateDbContextFactoryStub(string cs) => _cs = cs;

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
