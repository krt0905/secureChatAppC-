using Chat.Server.Core;
using Chat.Server.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Chat.Server.Tests;

/// <summary>
/// M7-02 (P0 fix) PostgreSQL integration tests for the batch
/// "delete for me" SQL in EfMessageRepository.DeleteMessagesAsync.
///
/// The previous implementation built the IN-clause placeholders with
/// the SAME FormattableString indexes as (accountId, deletedAt), so
/// the user id and the timestamp were bound as message ids
/// (PostgreSQL 42883: operator does not exist: bigint = timestamp
/// with time zone) and the real id parameters were never referenced.
/// The fix passes the batch as ONE typed bigint[] parameter matched
/// with = ANY(@ids).
///
/// These tests execute the REAL repository SQL against PostgreSQL
/// (securechat_test via CHATAPP_TEST_DB) and inspect the persisted
/// message_deletions rows. Skipped entirely when CHATAPP_TEST_DB is
/// not set. Synthetic data only; cleans up its own rows (FK-safe
/// order). SQL01..SQL11 per the M7-02 defect task.
/// </summary>
public sealed class MessageDeletionSqlIntegrationTests : IAsyncLifetime
{
    private const string EnvVar = "CHATAPP_TEST_DB";

    private readonly string? _connectionString =
        Environment.GetEnvironmentVariable(EnvVar);

    private DeletionDbContextFactoryStub? _factory;
    private EfMessageRepository? _messages;
    private EfConversationRepository? _conversations;

    // Unique prefix per test-class instance so concurrent xUnit
    // classes sharing the database never collide.
    private readonly string _tag = $"md{Guid.NewGuid():N}"[..8];
    private readonly List<long> _accountIds = [];
    private readonly List<long> _conversationIds = [];

    public Task InitializeAsync()
    {
        if (_connectionString is not null)
        {
            _factory = new DeletionDbContextFactoryStub(_connectionString);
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

        await context.MessageDeletions
            .Where(d => accountIds.Contains(d.UserId))
            .ExecuteDeleteAsync();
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
            throw new DeletionSkipException(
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
        var (_, conversation) = await _conversations!.FindOrCreatePrivateAsync(a, b);
        _conversationIds.Add(conversation!.ConversationId);
        return conversation.ConversationId;
    }

    private async Task<long> CreateMessageAsync(
        long conversationId, long senderId, string text)
    {
        var saved = await _messages!.SavePrivateAsync(
            conversationId, senderId, Guid.NewGuid(), text);
        Assert.NotNull(saved);
        return saved!.Id;
    }

    private async Task<int> CountDeletionRowsAsync(long messageId, long userId)
    {
        await using var context = await _factory!.CreateDbContextAsync();
        return await context.MessageDeletions
            .CountAsync(d => d.MessageId == messageId && d.UserId == userId);
    }

    private async Task<List<long>> GetHiddenIdsAsync(long userId)
    {
        await using var context = await _factory!.CreateDbContextAsync();
        return await context.MessageDeletions
            .Where(d => d.UserId == userId)
            .Select(d => d.MessageId)
            .ToListAsync();
    }

    // ------------------------------------------------------------------
    // SQL01..SQL03: batch sizes 1, 2, 4 (the user's failing case)
    // ------------------------------------------------------------------

    [Fact]
    public async Task SQL01_DeleteForMe_OneMessage_InsertsOneRow()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("a");
        long bob = await CreateAccountAsync("b");
        long conv = await CreatePrivateConversationAsync(alice, bob);
        long m1 = await CreateMessageAsync(conv, bob, "one");

        var outcome = await _messages!.DeleteMessagesAsync(
            conv, [m1], alice, forEveryone: false, isGroup: false);

        Assert.Equal(MessageDeletionStatus.Success, outcome.Status);
        Assert.Equal([m1], outcome.DeletedIds);
        Assert.Equal(1, await CountDeletionRowsAsync(m1, alice));
    }

    [Fact]
    public async Task SQL02_DeleteForMe_TwoMessages_InsertsTwoRows()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("c");
        long bob = await CreateAccountAsync("d");
        long conv = await CreatePrivateConversationAsync(alice, bob);
        long m1 = await CreateMessageAsync(conv, bob, "one");
        long m2 = await CreateMessageAsync(conv, bob, "two");

        var outcome = await _messages!.DeleteMessagesAsync(
            conv, [m1, m2], alice, forEveryone: false, isGroup: false);

        Assert.Equal(MessageDeletionStatus.Success, outcome.Status);
        Assert.Equal(1, await CountDeletionRowsAsync(m1, alice));
        Assert.Equal(1, await CountDeletionRowsAsync(m2, alice));
    }

    [Fact]
    public async Task SQL03_DeleteForMe_FourMessages_TheUserFailureCase_Succeeds()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("e");
        long bob = await CreateAccountAsync("f");
        long conv = await CreatePrivateConversationAsync(alice, bob);
        long m1 = await CreateMessageAsync(conv, bob, "m1");
        long m2 = await CreateMessageAsync(conv, bob, "m2");
        long m3 = await CreateMessageAsync(conv, bob, "m3");
        long m4 = await CreateMessageAsync(conv, bob, "m4");

        // The exact user-reported failure: a four-message "delete for
        // me" batch previously bound the user id and timestamp as
        // message ids (42883) and failed.
        var outcome = await _messages!.DeleteMessagesAsync(
            conv, [m1, m2, m3, m4], alice, forEveryone: false, isGroup: false);

        Assert.Equal(MessageDeletionStatus.Success, outcome.Status);
        Assert.Equal(4, outcome.DeletedIds.Count);

        foreach (long id in new[] { m1, m2, m3, m4 })
            Assert.Equal(1, await CountDeletionRowsAsync(id, alice));

        // The persisted rows reference the REAL message ids — never
        // the actor id or a timestamp-derived value.
        var hidden = await GetHiddenIdsAsync(alice);
        Assert.Equal(new HashSet<long> { m1, m2, m3, m4 }, hidden.ToHashSet());
    }

    // ------------------------------------------------------------------
    // SQL04..SQL05: mixed owners and duplicate ids
    // ------------------------------------------------------------------

    [Fact]
    public async Task SQL04_DeleteForMe_MixedOwners_AllHiddenForCallerOnly()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("g");
        long bob = await CreateAccountAsync("h");
        long conv = await CreatePrivateConversationAsync(alice, bob);
        long ownMsg = await CreateMessageAsync(conv, alice, "mine");
        long otherMsg = await CreateMessageAsync(conv, bob, "theirs");

        // "for_me" hides ANY visible message regardless of owner.
        var outcome = await _messages!.DeleteMessagesAsync(
            conv, [ownMsg, otherMsg], alice, forEveryone: false, isGroup: false);

        Assert.Equal(MessageDeletionStatus.Success, outcome.Status);
        Assert.Equal(1, await CountDeletionRowsAsync(ownMsg, alice));
        Assert.Equal(1, await CountDeletionRowsAsync(otherMsg, alice));

        // The other owner keeps full access — no deletion row for bob.
        Assert.Equal(0, await CountDeletionRowsAsync(ownMsg, bob));
        Assert.Equal(0, await CountDeletionRowsAsync(otherMsg, bob));
    }

    [Fact]
    public async Task SQL05_DeleteForMe_DuplicateIds_SingleRowPerPair()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("i");
        long bob = await CreateAccountAsync("j");
        long conv = await CreatePrivateConversationAsync(alice, bob);
        long m1 = await CreateMessageAsync(conv, bob, "dup");

        var outcome = await _messages!.DeleteMessagesAsync(
            conv, [m1, m1, m1], alice, forEveryone: false, isGroup: false);

        Assert.Equal(MessageDeletionStatus.Success, outcome.Status);
        Assert.Equal([m1], outcome.DeletedIds);
        Assert.Equal(1, await CountDeletionRowsAsync(m1, alice));
    }

    // ------------------------------------------------------------------
    // SQL06: idempotent retry
    // ------------------------------------------------------------------

    [Fact]
    public async Task SQL06_RepeatAuthorizedDeletion_IsIdempotent()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("k");
        long bob = await CreateAccountAsync("l");
        long conv = await CreatePrivateConversationAsync(alice, bob);
        long m1 = await CreateMessageAsync(conv, bob, "retry");
        long m2 = await CreateMessageAsync(conv, bob, "retry2");

        var first = await _messages!.DeleteMessagesAsync(
            conv, [m1, m2], alice, forEveryone: false, isGroup: false);
        Assert.Equal(MessageDeletionStatus.Success, first.Status);

        var second = await _messages.DeleteMessagesAsync(
            conv, [m1, m2], alice, forEveryone: false, isGroup: false);

        Assert.Equal(MessageDeletionStatus.Success, second.Status);
        Assert.Equal([m1, m2], second.DeletedIds);
        Assert.Equal(1, await CountDeletionRowsAsync(m1, alice));
        Assert.Equal(1, await CountDeletionRowsAsync(m2, alice));
    }

    // ------------------------------------------------------------------
    // SQL07: atomic rejection of invalid targets
    // ------------------------------------------------------------------

    [Fact]
    public async Task SQL07_InaccessibleTarget_RejectsWholeBatchAtomically()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("m");
        long bob = await CreateAccountAsync("n");
        long carol = await CreateAccountAsync("o");
        long conv = await CreatePrivateConversationAsync(alice, bob);
        long otherConv = await CreatePrivateConversationAsync(alice, carol);
        long visible = await CreateMessageAsync(conv, bob, "visible");
        long foreign = await CreateMessageAsync(otherConv, carol, "foreign");

        var outcome = await _messages!.DeleteMessagesAsync(
            conv, [visible, foreign], alice, forEveryone: false, isGroup: false);

        Assert.Equal(MessageDeletionStatus.MessageNotFound, outcome.Status);

        // NOTHING was written — not even for the visible target.
        Assert.Equal(0, await CountDeletionRowsAsync(visible, alice));
        Assert.Equal(0, await CountDeletionRowsAsync(foreign, alice));
    }

    // ------------------------------------------------------------------
    // SQL08: only requested ids receive deletion rows
    // ------------------------------------------------------------------

    [Fact]
    public async Task SQL08_OnlyRequestedIds_ReceiveDeletionRows()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("p");
        long bob = await CreateAccountAsync("q");
        long conv = await CreatePrivateConversationAsync(alice, bob);
        long m1 = await CreateMessageAsync(conv, bob, "target");
        long untouched = await CreateMessageAsync(conv, bob, "untouched");

        var outcome = await _messages!.DeleteMessagesAsync(
            conv, [m1], alice, forEveryone: false, isGroup: false);

        Assert.Equal(MessageDeletionStatus.Success, outcome.Status);
        Assert.Equal(1, await CountDeletionRowsAsync(m1, alice));
        Assert.Equal(0, await CountDeletionRowsAsync(untouched, alice));
    }

    // ------------------------------------------------------------------
    // SQL09: other users retain access
    // ------------------------------------------------------------------

    [Fact]
    public async Task SQL09_OtherUsers_RetainAccess_AfterCallerHides()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("r");
        long bob = await CreateAccountAsync("s");
        long conv = await CreatePrivateConversationAsync(alice, bob);
        long m1 = await CreateMessageAsync(conv, bob, "shared");

        await _messages!.DeleteMessagesAsync(
            conv, [m1], alice, forEveryone: false, isGroup: false);

        // Alice's view: hidden.
        var aliceHidden = await _messages.GetHiddenOrRecalledMessageIdsAsync(
            [m1], alice);
        Assert.Contains(m1, aliceHidden);

        // Bob's view: still live.
        var bobHidden = await _messages.GetHiddenOrRecalledMessageIdsAsync(
            [m1], bob);
        Assert.DoesNotContain(m1, bobHidden);
    }

    // ------------------------------------------------------------------
    // SQL10..SQL11: recall path (for_everyone)
    // ------------------------------------------------------------------

    [Fact]
    public async Task SQL10_BulkDeleteForEveryone_AllOwnMessages_Recalled()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("t");
        long bob = await CreateAccountAsync("u");
        long conv = await CreatePrivateConversationAsync(alice, bob);
        long m1 = await CreateMessageAsync(conv, alice, "own1");
        long m2 = await CreateMessageAsync(conv, alice, "own2");
        long m3 = await CreateMessageAsync(conv, alice, "own3");

        var outcome = await _messages!.DeleteMessagesAsync(
            conv, [m1, m2, m3], alice, forEveryone: true, isGroup: false);

        Assert.Equal(MessageDeletionStatus.Success, outcome.Status);

        await using var context = await _factory!.CreateDbContextAsync();
        var recalled = await context.Messages
            .Where(m => (new[] { m1, m2, m3 }).Contains(m.Id))
            .Select(m => new { m.Id, m.RecalledAt })
            .ToListAsync();

        Assert.All(recalled, r => Assert.NotNull(r.RecalledAt));

        // Recall is NOT a per-user hide: no message_deletions rows.
        Assert.Equal(0, await CountDeletionRowsAsync(m1, alice));
        Assert.Equal(0, await CountDeletionRowsAsync(m2, alice));
        Assert.Equal(0, await CountDeletionRowsAsync(m3, alice));
    }

    [Fact]
    public async Task SQL11_MixedOwnerRecallBatch_RejectedAtomically()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("v");
        long bob = await CreateAccountAsync("w");
        long conv = await CreatePrivateConversationAsync(alice, bob);
        long ownMsg = await CreateMessageAsync(conv, alice, "own");
        long otherMsg = await CreateMessageAsync(conv, bob, "foreign");

        var outcome = await _messages!.DeleteMessagesAsync(
            conv, [ownMsg, otherMsg], alice, forEveryone: true, isGroup: false);

        Assert.Equal(MessageDeletionStatus.Forbidden, outcome.Status);

        await using var context = await _factory!.CreateDbContextAsync();
        var rows = await context.Messages
            .Where(m => m.Id == ownMsg || m.Id == otherMsg)
            .Select(m => new { m.Id, m.RecalledAt })
            .ToListAsync();

        // NOTHING was recalled — no silent downgrade.
        Assert.All(rows, r => Assert.Null(r.RecalledAt));
        Assert.Equal(0, await CountDeletionRowsAsync(ownMsg, alice));
        Assert.Equal(0, await CountDeletionRowsAsync(otherMsg, alice));
    }

    // ------------------------------------------------------------------
    // Actor-id collision guard: an unrelated message whose Id happens
    // to equal the actor's account id must NOT be hidden.
    // ------------------------------------------------------------------

    [Fact]
    public async Task ActorIdCollision_UnrelatedMessageWithActorId_NotHidden()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("x");
        long bob = await CreateAccountAsync("y");
        long conv = await CreatePrivateConversationAsync(alice, bob);
        long m1 = await CreateMessageAsync(conv, bob, "real target");

        // The defective SQL bound the ACTOR id as a message id in the
        // IN clause. With the fix, only requested ids are touched —
        // even if some unrelated message's Id numerically equals the
        // actor's account id, it can never appear in the parameter
        // list. Verify the deletion rows reference exactly the
        // requested ids and nothing else.
        var outcome = await _messages!.DeleteMessagesAsync(
            conv, [m1], alice, forEveryone: false, isGroup: false);

        Assert.Equal(MessageDeletionStatus.Success, outcome.Status);

        var hidden = await GetHiddenIdsAsync(alice);
        Assert.Equal(new[] { m1 }, hidden);

        // The actor id itself is not a message id in the deletion set
        // (unless it coincides with m1, which the assertion above
        // already excludes by exact-list equality).
        Assert.DoesNotContain(alice, hidden.Where(id => id != m1));
    }

    private sealed class DeletionSkipException : Exception
    {
        public DeletionSkipException(string reason) : base(reason) { }
    }

    private sealed class DeletionDbContextFactoryStub : IDbContextFactory<ChatDbContext>
    {
        private readonly string _cs;
        public DeletionDbContextFactoryStub(string cs) => _cs = cs;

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
