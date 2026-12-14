using Chat.Server.Core;
using Chat.Server.Core.Friends;
using Chat.Server.Core.Groups;
using Chat.Server.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Chat.Server.Tests;

/// <summary>
/// M6 final security correction — real PostgreSQL concurrency tests
/// (securechat_test) for the PRIVATE TEXT block/commit race closure.
///
/// The persist path under test is
/// <see cref="EfMessageRepository.SavePrivateTextAsync"/>: FOR SHARE on
/// the live PRIVATE conversation row + idempotency probe + bidirectional
/// block re-check in ONE transaction; COMMIT is the authorization
/// linearization point. <see cref="EfFriendRepository.BlockUserAsync"/>
/// takes FOR UPDATE on the same row — the lock pair serializes a
/// concurrent send and block.
///
/// Covered (task T01–T08):
/// - T01: block commits before send → reject (Blocked, nothing written).
/// - T02: send commits before block → allow (message stays).
/// - T03: concurrent send/block → deterministic serialization via a
///   held FOR UPDATE lock (a barrier, not a sleep): the send blocks on
///   the lock, the block commits, the send's re-check then fails —
///   no unauthorized commit. Plus the free-race variant asserting
///   exactly-one-linearization.
/// - T04: bidirectional block behavior (either direction rejects).
/// - T05: duplicate operationId after block returns the original
///   committed message (idempotency of the original authorization).
/// - T06: no duplicate message row and no double history entry.
/// - T07: no deadlock (concurrent send+block completes; repeated).
/// - T08: GROUP messaging unaffected (SaveGroupMessageAsync path).
///
/// Skipped when CHATAPP_TEST_DB is not set. Synthetic data only;
/// FK-safe cleanup scoped to this instance's ids.
/// </summary>
public sealed class PrivateTextBlockRaceTests : IAsyncLifetime
{
    private const string EnvVar = "CHATAPP_TEST_DB";

    private readonly string? _connectionString =
        Environment.GetEnvironmentVariable(EnvVar);

    private PrivateTextRaceDbContextFactoryStub? _factory;
    private EfMessageRepository? _messages;
    private EfConversationRepository? _conversations;
    private EfFriendRepository? _friends;

    // Unique prefix per test-class instance so concurrent xUnit
    // classes sharing the database never collide.
    private readonly string _tag = $"ptr{Guid.NewGuid():N}"[..8];
    private readonly List<long> _accountIds = [];
    private readonly List<long> _conversationIds = [];

    public Task InitializeAsync()
    {
        if (_connectionString is not null)
        {
            _factory = new PrivateTextRaceDbContextFactoryStub(_connectionString);
            _conversations = new EfConversationRepository(_factory);
            _friends = new EfFriendRepository(_factory);
            // The message repository gets the block probe (same wiring
            // as InfrastructureServiceConfig) so the PRIVATE persist
            // transaction re-checks the bidirectional block state.
            _messages = new EfMessageRepository(_factory, _friends.IsBlockedAsync);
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
        await context.GroupJoinRequests
            .Where(g => conversationIds.Contains(g.ConversationId) ||
                        accountIds.Contains(g.TargetUserId) ||
                        accountIds.Contains(g.RequestedBy))
            .ExecuteDeleteAsync();
        await context.ConversationMembers
            .Where(cm => accountIds.Contains(cm.AccountId) ||
                         conversationIds.Contains(cm.ConversationId))
            .ExecuteDeleteAsync();
        await context.Conversations
            .Where(c => conversationIds.Contains(c.Id))
            .ExecuteDeleteAsync();
        await context.BlockedUsers
            .Where(b => accountIds.Contains(b.BlockerId) ||
                        accountIds.Contains(b.BlockedId))
            .ExecuteDeleteAsync();
        await context.Friendships
            .Where(f => accountIds.Contains(f.UserId1) ||
                        accountIds.Contains(f.UserId2))
            .ExecuteDeleteAsync();
        await context.Accounts
            .Where(a => accountIds.Contains(a.Id))
            .ExecuteDeleteAsync();
    }

    private void SkipIfNoDatabase()
    {
        if (_connectionString is null)
            throw new PrivateTextRaceSkipException(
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

    private async Task<long> CreateGroupWithMemberAsync(
        long creatorId, long memberId)
    {
        var groups = new EfGroupRepository(_factory!, new GroupDeliveryCoordinator());
        var (createStatus, group) = await groups.CreateGroupAsync(
            creatorId, $"{_tag}grp");
        Assert.Equal(GroupCreationStatus.Created, createStatus);
        _conversationIds.Add(group!.ConversationId);

        Assert.Equal(GroupInviteStatus.Created,
            await groups.InviteUserAsync(group.ConversationId, creatorId, memberId));

        var incoming = await groups.ListIncomingInvitationsAsync(memberId);
        var invitation = Assert.Single(incoming,
            i => i.ConversationId == group.ConversationId);

        Assert.Equal(GroupInvitationRespondStatus.Success,
            await groups.RespondToInvitationAsync(
                invitation.InvitationId, memberId, accept: true));

        Assert.Equal(GroupApprovalStatus.Success,
            await groups.ReviewInvitationAsync(
                invitation.InvitationId, creatorId,
                approve: true, shareAllHistory: false));

        return group.ConversationId;
    }

    private static SavedPrivateMessage Persist(PrivateSendAuthorization result)
    {
        Assert.True(result.IsOk, $"Persist failed: {result.Status}");
        return result.Message!;
    }

    // ------------------------------------------------------------------
    // T01: block commits before send → reject
    // ------------------------------------------------------------------

    [Fact]
    public async Task T01_BlockCommittedBeforeSend_IsRejected()
    {
        SkipIfNoDatabase();
        long sender = await CreateAccountAsync("t01s");
        long receiver = await CreateAccountAsync("t01r");
        long conversation = await CreatePrivateConversationAsync(sender, receiver);

        // The block commits BEFORE the send attempt.
        Assert.Equal(BlockUserStatus.Created,
            await _friends!.BlockUserAsync(receiver, sender));

        var result = await _messages!.SavePrivateTextAsync(
            conversation, sender, Guid.NewGuid(), "too late");

        // The in-transaction block re-check catches the committed
        // block — nothing is written.
        Assert.Equal(PrivateSendAuthorizationStatus.Blocked, result.Status);
        Assert.Null(result.Message);

        await using var context = await _factory!.CreateDbContextAsync();
        Assert.False(await context.Messages
            .AnyAsync(m => m.ConversationId == conversation));
    }

    // ------------------------------------------------------------------
    // T02: send commits before block → allow
    // ------------------------------------------------------------------

    [Fact]
    public async Task T02_SendCommittedBeforeBlock_MessageStays()
    {
        SkipIfNoDatabase();
        long sender = await CreateAccountAsync("t02s");
        long receiver = await CreateAccountAsync("t02r");
        long conversation = await CreatePrivateConversationAsync(sender, receiver);

        var saved = Persist(await _messages!.SavePrivateTextAsync(
            conversation, sender, Guid.NewGuid(), "before the block"));

        // The block commits AFTER the send committed — the send was
        // authorized at its linearization point; the message row stays
        // (history is not rewritten by a later block).
        Assert.Equal(BlockUserStatus.Created,
            await _friends!.BlockUserAsync(receiver, sender));

        await using var context = await _factory!.CreateDbContextAsync();
        Assert.True(await context.Messages
            .AnyAsync(m => m.Id == saved.Id && m.DeletedAt == null));
    }

    // ------------------------------------------------------------------
    // T03: concurrent send/block — deterministic serialization
    // ------------------------------------------------------------------

    [Fact]
    public async Task T03_ConcurrentSendAndBlock_BarrierSerialization_NoUnauthorizedCommit()
    {
        SkipIfNoDatabase();
        long sender = await CreateAccountAsync("t03s");
        long receiver = await CreateAccountAsync("t03r");
        long conversation = await CreatePrivateConversationAsync(sender, receiver);

        // DETERMINISTIC BARRIER (no sleeps): the send's in-transaction
        // block re-check is paused INSIDE its persist transaction (via
        // a gated BlockChecker — the same seam the production DI wires
        // to IFriendRepository.IsBlockedAsync) while it HOLDS the
        // FOR SHARE lock. The real block is then started through
        // BlockUserAsync: its FOR UPDATE on the same row CANNOT commit
        // until the send's transaction commits. Releasing the gate
        // lets the send re-read the block state (still uncommitted →
        // not blocked), COMMIT, and only then does the block proceed.
        //
        // This proves the serialization deterministically: a block can
        // never slip between the send's lock acquisition and its
        // commit — the send is authorized at its linearization point.
        // The complementary ordering (block commits first → send
        // rejected) is covered by T01/T04; the free race by T03b.
        TaskCompletionSource sendInsideTransaction =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseSend =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        EfMessageRepository.BlockChecker gatedChecker =
            async (blockerId, blockedId, cancellationToken) =>
            {
                // First probe (sender → other): signal that the send
                // transaction holds the FOR SHARE lock and is inside
                // its re-check, then wait for the release signal.
                sendInsideTransaction.TrySetResult();
                await releaseSend.Task.WaitAsync(cancellationToken);
                return await _friends!.IsBlockedAsync(
                    blockerId, blockedId, cancellationToken);
            };

        var gatedMessages = new EfMessageRepository(
            _factory!, gatedChecker);

        Task<PrivateSendAuthorization> sendTask =
            gatedMessages.SavePrivateTextAsync(
                conversation, sender, Guid.NewGuid(), "raced text");

        // Wait until the send transaction actually holds the lock and
        // is inside its re-check (deterministic, not a sleep).
        await sendInsideTransaction.Task;

        // Start the block while the send transaction is open. Its
        // FOR UPDATE queues behind the send's FOR SHARE.
        Task<BlockUserStatus> blockTask =
            _friends!.BlockUserAsync(receiver, sender);

        // Release the send's re-check. The block state is still
        // UNCOMMITTED (the block transaction is locked out), so the
        // send is authorized at its linearization point and commits.
        releaseSend.TrySetResult();

        await Task.WhenAll(sendTask, blockTask);

        // Send won the race — authorized at its linearization point.
        Assert.Equal(PrivateSendAuthorizationStatus.Saved, sendTask.Result.Status);
        Assert.NotNull(sendTask.Result.Message);

        // The block completed only AFTER the send committed.
        Assert.Equal(BlockUserStatus.Created, blockTask.Result);

        // The message row exists — exactly the committed one.
        await using var context = await _factory!.CreateDbContextAsync();
        Assert.True(await context.Messages
            .AnyAsync(m => m.Id == sendTask.Result.Message!.Id));
    }

    [Fact]
    public async Task T03b_FreeConcurrentSendAndBlock_ExactlyOneLinearization()
    {
        SkipIfNoDatabase();
        long sender = await CreateAccountAsync("t3bs");
        long receiver = await CreateAccountAsync("t3br");
        long conversation = await CreatePrivateConversationAsync(sender, receiver);

        // Free race: fire both concurrently. The FOR UPDATE/FOR SHARE
        // lock pair serializes them — either the send commits first
        // (Saved) or the block commits first (Blocked). Never both a
        // persisted message AND a Blocked outcome, never a deadlock.
        Task<PrivateSendAuthorization> sendTask =
            _messages!.SavePrivateTextAsync(
                conversation, sender, Guid.NewGuid(), "free race");
        Task<BlockUserStatus> blockTask =
            _friends!.BlockUserAsync(receiver, sender);

        await Task.WhenAll(sendTask, blockTask);

        Assert.Equal(BlockUserStatus.Created, blockTask.Result);

        if (sendTask.Result.Status == PrivateSendAuthorizationStatus.Saved)
        {
            // Send won the race — the row exists.
            await using var context = await _factory!.CreateDbContextAsync();
            Assert.True(await context.Messages
                .AnyAsync(m => m.Id == sendTask.Result.Message!.Id));
        }
        else
        {
            // Block won the race — nothing was written.
            Assert.Equal(PrivateSendAuthorizationStatus.Blocked, sendTask.Result.Status);
            Assert.Null(sendTask.Result.Message);
        }
    }

    // ------------------------------------------------------------------
    // T04: bidirectional block behavior
    // ------------------------------------------------------------------

    [Fact]
    public async Task T04_BlockInEitherDirection_IsRejected()
    {
        SkipIfNoDatabase();
        long sender = await CreateAccountAsync("t04s");
        long receiver = await CreateAccountAsync("t04r");
        long conversation = await CreatePrivateConversationAsync(sender, receiver);

        // Direction 1: the SENDER blocked the receiver — the
        // bidirectional policy still prevents the send.
        Assert.Equal(BlockUserStatus.Created,
            await _friends!.BlockUserAsync(sender, receiver));

        var result1 = await _messages!.SavePrivateTextAsync(
            conversation, sender, Guid.NewGuid(), "dir one");
        Assert.Equal(PrivateSendAuthorizationStatus.Blocked, result1.Status);

        // Clean the block and test direction 2: the RECEIVER blocked
        // the sender.
        Assert.Equal(UnblockUserStatus.Success,
            await _friends.UnblockUserAsync(sender, receiver));

        Assert.Equal(BlockUserStatus.Created,
            await _friends.BlockUserAsync(receiver, sender));

        var result2 = await _messages.SavePrivateTextAsync(
            conversation, sender, Guid.NewGuid(), "dir two");
        Assert.Equal(PrivateSendAuthorizationStatus.Blocked, result2.Status);
    }

    // ------------------------------------------------------------------
    // T05: duplicate operationId after block → original message
    // ------------------------------------------------------------------

    [Fact]
    public async Task T05_DuplicateOperationIdAfterBlock_ReturnsOriginalMessage()
    {
        SkipIfNoDatabase();
        long sender = await CreateAccountAsync("t05s");
        long receiver = await CreateAccountAsync("t05r");
        long conversation = await CreatePrivateConversationAsync(sender, receiver);

        Guid operationId = Guid.NewGuid();

        // First send succeeds (pre-block authorization).
        var first = Persist(await _messages!.SavePrivateTextAsync(
            conversation, sender, operationId, "original"));

        // The block commits.
        Assert.Equal(BlockUserStatus.Created,
            await _friends!.BlockUserAsync(receiver, sender));

        // A retry with the SAME operationId hits the idempotency fast
        // path BEFORE the block re-check — the original authorization
        // wins (Duplicate with the original row), never Blocked.
        var retry = await _messages.SavePrivateTextAsync(
            conversation, sender, operationId, "original");

        Assert.Equal(PrivateSendAuthorizationStatus.Duplicate, retry.Status);
        Assert.NotNull(retry.Message);
        Assert.Equal(first.Id, retry.Message!.Id);
        Assert.True(retry.Message.WasDuplicate);
        Assert.False(retry.Message.IsConflict);
    }

    // ------------------------------------------------------------------
    // T06: no duplicate message or forward
    // ------------------------------------------------------------------

    [Fact]
    public async Task T06_ConcurrentIdenticalRetries_PersistExactlyOneMessage()
    {
        SkipIfNoDatabase();
        long sender = await CreateAccountAsync("t06s");
        long receiver = await CreateAccountAsync("t06r");
        long conversation = await CreatePrivateConversationAsync(sender, receiver);

        Guid operationId = Guid.NewGuid();

        // Two concurrent identical sends share the operationId — the
        // unique index UX_messages_sender_operation lets one insert
        // win; both callers observe the SAME row id.
        Task<PrivateSendAuthorization> first =
            _messages!.SavePrivateTextAsync(
                conversation, sender, operationId, "once only");
        Task<PrivateSendAuthorization> second =
            _messages.SavePrivateTextAsync(
                conversation, sender, operationId, "once only");

        await Task.WhenAll(first, second);

        Assert.True(first.Result.IsOk, $"first: {first.Result.Status}");
        Assert.True(second.Result.IsOk, $"second: {second.Result.Status}");
        Assert.Equal(first.Result.Message!.Id, second.Result.Message!.Id);
        Assert.Contains(first.Result.Message.WasDuplicate, new[] { true, false });
        Assert.Contains(second.Result.Message.WasDuplicate, new[] { true, false });

        // Exactly one row persisted; exactly one history entry.
        await using var context = await _factory!.CreateDbContextAsync();
        Assert.Equal(1, await context.Messages
            .CountAsync(m => m.ConversationId == conversation));

        var history = await _messages.GetPrivateHistoryAsync(
            conversation, null, 50);
        Assert.Single(history.Page);
        Assert.Equal("once only", history.Page[0].Text);
    }

    // ------------------------------------------------------------------
    // T07: no deadlock
    // ------------------------------------------------------------------

    [Fact]
    public async Task T07_ConcurrentSendAndBlock_NoDeadlock()
    {
        SkipIfNoDatabase();

        // Repeat the free race several times: the single-lock,
        // consistent-order design (FOR UPDATE vs FOR SHARE on the same
        // row) cannot deadlock; PostgreSQL resolves the contention by
        // ordering, never by aborting with 40P01.
        for (int round = 0; round < 5; round++)
        {
            long sender = await CreateAccountAsync($"t07s{round}");
            long receiver = await CreateAccountAsync($"t07r{round}");
            long conversation =
                await CreatePrivateConversationAsync(sender, receiver);

            Task<PrivateSendAuthorization> sendTask =
                _messages!.SavePrivateTextAsync(
                    conversation, sender, Guid.NewGuid(), $"round {round}");
            Task<BlockUserStatus> blockTask =
                _friends!.BlockUserAsync(receiver, sender);

            // Task.WhenAll throws on fault — a deadlock would hang the
            // test (the xUnit test timeout fails it); a Postgres
            // deadlock (40P01) would surface as a fault here.
            await Task.WhenAll(sendTask, blockTask);

            Assert.Equal(BlockUserStatus.Created, blockTask.Result);
            Assert.True(
                sendTask.Result.Status is PrivateSendAuthorizationStatus.Saved
                    or PrivateSendAuthorizationStatus.Blocked,
                $"unexpected status {sendTask.Result.Status}");
        }
    }

    // ------------------------------------------------------------------
    // T08: GROUP messaging unaffected
    // ------------------------------------------------------------------

    [Fact]
    public async Task T08_GroupMessaging_UnaffectedByBlockRecheck()
    {
        SkipIfNoDatabase();
        long creator = await CreateAccountAsync("t08c");
        long member = await CreateAccountAsync("t08m");
        long group = await CreateGroupWithMemberAsync(creator, member);

        // A block between two GROUP members must NOT affect the group
        // text path (the re-check is PRIVATE-only).
        Assert.Equal(BlockUserStatus.Created,
            await _friends!.BlockUserAsync(creator, member));

        var result = await _messages!.SaveGroupMessageAsync(
            group, member, Guid.NewGuid(), "group text still works");

        Assert.Equal(GroupSendAuthorizationStatus.Saved, result.Status);
        Assert.NotNull(result.Message);
    }

    [Fact]
    public async Task T08b_PrivateTextPath_StillSavesWithoutBlock()
    {
        SkipIfNoDatabase();
        long sender = await CreateAccountAsync("t08s");
        long receiver = await CreateAccountAsync("t08r");
        long conversation = await CreatePrivateConversationAsync(sender, receiver);

        // No block anywhere — the new re-check produces no false
        // positive and the message ordering/shape is unchanged.
        var saved = Persist(await _messages!.SavePrivateTextAsync(
            conversation, sender, Guid.NewGuid(), "plain text"));

        Assert.False(saved.WasDuplicate);
        Assert.Equal(conversation, saved.ConversationId);

        var history = await _messages.GetPrivateHistoryAsync(
            conversation, null, 50);
        Assert.Single(history.Page);
        Assert.Equal("TEXT", history.Page[0].MessageType);
    }

    private sealed class PrivateTextRaceSkipException : Exception
    {
        public PrivateTextRaceSkipException(string reason) : base(reason) { }
    }

    private sealed class PrivateTextRaceDbContextFactoryStub
        : IDbContextFactory<ChatDbContext>
    {
        private readonly string _cs;
        public PrivateTextRaceDbContextFactoryStub(string cs) => _cs = cs;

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
