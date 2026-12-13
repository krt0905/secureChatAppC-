using Chat.Server.Core;
using Chat.Server.Core.Groups;
using Chat.Server.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Chat.Server.Tests;

/// <summary>
/// M6-T3 (NOTI-04) — real PostgreSQL tests (securechat_test) for the
/// read-cursor / unread-count feature at the persistence layer:
///
/// - Initial unread count (0 for a fresh conversation).
/// - New incoming message increments the count.
/// - Own messages are NEVER counted (SDD-017).
/// - Mark-read advances the cursor and zeroes the count.
/// - Concurrent mark-read: the monotonic UPDATE guarantees the
///   highest message id wins regardless of arrival order (no
///   regression, no lost update).
/// - Cursor never regresses: a stale (lower) mark-read is a no-op.
/// - PRIVATE access control: a non-participant gets NotMember.
/// - GROUP membership/history boundary: a former member gets
///   NotMember; messages predating history_access_from are not
///   counted.
/// - Soft-deleted messages are not counted.
/// - Unauthorized cursor manipulation: marking a conversation the
///   caller does not actively belong to is rejected.
///
/// Skipped when CHATAPP_TEST_DB is not set. Synthetic data only;
/// FK-safe cleanup scoped to this instance's ids.
/// </summary>
public sealed class UnreadCountTests : IAsyncLifetime
{
    private const string EnvVar = "CHATAPP_TEST_DB";

    private readonly string? _connectionString =
        Environment.GetEnvironmentVariable(EnvVar);

    private UnreadCountDbContextFactoryStub? _factory;
    private EfMessageRepository? _messages;
    private EfConversationRepository? _conversations;
    private EfGroupRepository? _groups;

    private readonly string _tag = $"m6ur{Guid.NewGuid():N}"[..8];
    private readonly List<long> _accountIds = [];
    private readonly List<long> _conversationIds = [];

    public Task InitializeAsync()
    {
        if (_connectionString is not null)
        {
            _factory = new UnreadCountDbContextFactoryStub(_connectionString);
            _messages = new EfMessageRepository(_factory);
            _conversations = new EfConversationRepository(_factory);
            _groups = new EfGroupRepository(_factory, new GroupDeliveryCoordinator());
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
        await context.Accounts
            .Where(a => accountIds.Contains(a.Id))
            .ExecuteDeleteAsync();
    }

    private void SkipIfNoDatabase()
    {
        if (_connectionString is null)
            throw new UnreadCountSkipException(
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
        long creatorId, long memberId, bool shareAllHistory)
    {
        var (createStatus, group) = await _groups!.CreateGroupAsync(
            creatorId, $"{_tag}grp");
        Assert.Equal(GroupCreationStatus.Created, createStatus);
        _conversationIds.Add(group!.ConversationId);

        var inviteStatus = await _groups.InviteUserAsync(
            group.ConversationId, creatorId, memberId);
        Assert.Equal(GroupInviteStatus.Created, inviteStatus);

        var incoming = await _groups.ListIncomingInvitationsAsync(memberId);
        var invitation = Assert.Single(incoming,
            i => i.ConversationId == group.ConversationId);

        Assert.Equal(GroupInvitationRespondStatus.Success,
            await _groups.RespondToInvitationAsync(
                invitation.InvitationId, memberId, accept: true));

        Assert.Equal(GroupApprovalStatus.Success,
            await _groups.ReviewInvitationAsync(
                invitation.InvitationId, creatorId,
                approve: true, shareAllHistory));

        return group.ConversationId;
    }

    private async Task<long> SaveTextAsync(
        long conversationId, long senderId, string text)
    {
        var saved = await _messages!.SavePrivateAsync(
            conversationId, senderId, Guid.NewGuid(), text);
        Assert.NotNull(saved);
        return saved.Id;
    }

    // ------------------------------------------------------------------
    // Initial count / incoming / own-message exclusion
    // ------------------------------------------------------------------

    [Fact]
    public async Task InitialUnreadCount_IsZero()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("ia");
        long bob = await CreateAccountAsync("ib");
        long conversation = await CreatePrivateConversationAsync(alice, bob);

        long? unread = await _messages!.GetUnreadCountAsync(conversation, bob);
        Assert.Equal(0, unread);
    }

    [Fact]
    public async Task NewIncomingMessage_IncrementsCount()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("na");
        long bob = await CreateAccountAsync("nb");
        long conversation = await CreatePrivateConversationAsync(alice, bob);

        await SaveTextAsync(conversation, alice, "hello 1");
        await SaveTextAsync(conversation, alice, "hello 2");

        Assert.Equal(2, await _messages!.GetUnreadCountAsync(conversation, bob));
    }

    [Fact]
    public async Task OwnMessages_AreNeverCounted()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("oa");
        long bob = await CreateAccountAsync("ob");
        long conversation = await CreatePrivateConversationAsync(alice, bob);

        await SaveTextAsync(conversation, alice, "from alice");
        await SaveTextAsync(conversation, bob, "from bob");

        // Bob's own message is excluded; only Alice's counts.
        Assert.Equal(1, await _messages!.GetUnreadCountAsync(conversation, bob));
        Assert.Equal(1, await _messages!.GetUnreadCountAsync(conversation, alice));
    }

    // ------------------------------------------------------------------
    // Mark-read
    // ------------------------------------------------------------------

    [Fact]
    public async Task MarkRead_AdvancesCursor_AndZeroesCount()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("ma");
        long bob = await CreateAccountAsync("mb");
        long conversation = await CreatePrivateConversationAsync(alice, bob);

        long first = await SaveTextAsync(conversation, alice, "m1");
        long second = await SaveTextAsync(conversation, alice, "m2");

        Assert.Equal(2, await _messages!.GetUnreadCountAsync(conversation, bob));

        Assert.Equal(MarkReadStatus.Success,
            await _messages.MarkConversationReadAsync(conversation, bob, first));

        // Only the message after the cursor remains unread.
        Assert.Equal(1, await _messages.GetUnreadCountAsync(conversation, bob));

        Assert.Equal(MarkReadStatus.Success,
            await _messages.MarkConversationReadAsync(conversation, bob, second));
        Assert.Equal(0, await _messages.GetUnreadCountAsync(conversation, bob));
    }

    [Fact]
    public async Task MarkRead_NeverRegressesCursor()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("ra");
        long bob = await CreateAccountAsync("rb");
        long conversation = await CreatePrivateConversationAsync(alice, bob);

        long first = await SaveTextAsync(conversation, alice, "r1");
        long second = await SaveTextAsync(conversation, alice, "r2");

        Assert.Equal(MarkReadStatus.Success,
            await _messages!.MarkConversationReadAsync(conversation, bob, second));
        Assert.Equal(0, await _messages.GetUnreadCountAsync(conversation, bob));

        // A stale (lower) mark-read must NOT regress the cursor.
        Assert.Equal(MarkReadStatus.Success,
            await _messages.MarkConversationReadAsync(conversation, bob, first));
        Assert.Equal(0, await _messages.GetUnreadCountAsync(conversation, bob));
    }

    [Fact]
    public async Task ConcurrentMarkRead_HighestIdWins_NoRegression()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("ca");
        long bob = await CreateAccountAsync("cb");
        long conversation = await CreatePrivateConversationAsync(alice, bob);

        long first = await SaveTextAsync(conversation, alice, "c1");
        long second = await SaveTextAsync(conversation, alice, "c2");
        long third = await SaveTextAsync(conversation, alice, "c3");

        // Fire both mark-reads concurrently in reversed order; the
        // monotonic UPDATE guarantees the highest id wins.
        Task<MarkReadStatus> markThird = _messages!.MarkConversationReadAsync(
            conversation, bob, third);
        Task<MarkReadStatus> markFirst = _messages.MarkConversationReadAsync(
            conversation, bob, first);

        Assert.Equal(MarkReadStatus.Success, await markThird);
        Assert.Equal(MarkReadStatus.Success, await markFirst);

        // The cursor must sit at `third` — nothing is unread.
        Assert.Equal(0, await _messages.GetUnreadCountAsync(conversation, bob));
    }

    // ------------------------------------------------------------------
    // Access control
    // ------------------------------------------------------------------

    [Fact]
    public async Task Private_NonParticipant_IsRejected()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("pa");
        long bob = await CreateAccountAsync("pb");
        long outsider = await CreateAccountAsync("pc");
        long conversation = await CreatePrivateConversationAsync(alice, bob);

        await SaveTextAsync(conversation, alice, "secret");

        // The outsider has no membership: mark-read is rejected.
        Assert.Equal(MarkReadStatus.NotMember,
            await _messages!.MarkConversationReadAsync(conversation, outsider, 1));

        // ...and the unread count is "no membership" (null).
        Assert.Null(await _messages.GetUnreadCountAsync(conversation, outsider));

        // A nonexistent conversation is ConversationNotFound.
        Assert.Equal(MarkReadStatus.ConversationNotFound,
            await _messages.MarkConversationReadAsync(999_999_999, bob, 1));
    }

    [Fact]
    public async Task Group_MemberBoundary_And_FormerMember()
    {
        SkipIfNoDatabase();
        long creator = await CreateAccountAsync("gc");
        long member = await CreateAccountAsync("gm");
        long conversation = await CreateGroupWithMemberAsync(
            creator, member, shareAllHistory: false);

        // A message from the creator is unread for the member.
        long before = await SaveTextAsync(conversation, creator, "g1");
        Assert.Equal(1, await _messages!.GetUnreadCountAsync(conversation, member));

        // Mark-read works for GROUP conversations too.
        Assert.Equal(MarkReadStatus.Success,
            await _messages.MarkConversationReadAsync(conversation, member, before));
        Assert.Equal(0, await _messages.GetUnreadCountAsync(conversation, member));

        // After leaving, the former member can neither mark-read nor
        // count unread messages.
        Assert.Equal(GroupManagementOutcome.Success,
            await _groups!.LeaveGroupAsync(conversation, member));

        Assert.Equal(MarkReadStatus.NotMember,
            await _messages.MarkConversationReadAsync(conversation, member, before));
        Assert.Null(await _messages.GetUnreadCountAsync(conversation, member));
    }

    [Fact]
    public async Task Group_HistoryBoundary_MessagesNotCounted()
    {
        SkipIfNoDatabase();
        long creator = await CreateAccountAsync("hc");
        long member = await CreateAccountAsync("hm");
        long conversation = await CreateGroupWithMemberAsync(
            creator, member, shareAllHistory: false);

        // A message created BEFORE the member's boundary (their
        // joined_at) must not be counted — matching the authorized
        // history semantics. Simulate by back-dating the message.
        long old = await SaveTextAsync(conversation, creator, "old");
        await using (var context = await _factory!.CreateDbContextAsync())
        {
            await context.Messages
                .Where(m => m.Id == old)
                .ExecuteUpdateAsync(s => s.SetProperty(
                    m => m.CreatedAt, DateTimeOffset.UtcNow.AddDays(-30)));
        }

        long fresh = await SaveTextAsync(conversation, creator, "fresh");

        // Only the fresh message counts (the back-dated one predates
        // the member's history_access_from boundary).
        Assert.Equal(1, await _messages!.GetUnreadCountAsync(conversation, member));

        // Marking the fresh message read zeroes the count; the
        // back-dated message never appears.
        Assert.Equal(MarkReadStatus.Success,
            await _messages.MarkConversationReadAsync(conversation, member, fresh));
        Assert.Equal(0, await _messages.GetUnreadCountAsync(conversation, member));
    }

    // ------------------------------------------------------------------
    // Soft delete
    // ------------------------------------------------------------------

    [Fact]
    public async Task SoftDeletedMessages_AreNotCounted()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("da");
        long bob = await CreateAccountAsync("db");
        long conversation = await CreatePrivateConversationAsync(alice, bob);

        long doomed = await SaveTextAsync(conversation, alice, "delete me");
        await SaveTextAsync(conversation, alice, "keep me");

        Assert.Equal(2, await _messages!.GetUnreadCountAsync(conversation, bob));

        await using (var context = await _factory!.CreateDbContextAsync())
        {
            await context.Messages
                .Where(m => m.Id == doomed)
                .ExecuteUpdateAsync(s => s.SetProperty(
                    m => m.DeletedAt, DateTimeOffset.UtcNow));
        }

        Assert.Equal(1, await _messages.GetUnreadCountAsync(conversation, bob));
    }

    // ------------------------------------------------------------------
    // Infrastructure
    // ------------------------------------------------------------------

    private sealed class UnreadCountSkipException : Exception
    {
        public UnreadCountSkipException(string reason) : base(reason) { }
    }

    private sealed class UnreadCountDbContextFactoryStub
        : IDbContextFactory<ChatDbContext>
    {
        private readonly string _cs;
        public UnreadCountDbContextFactoryStub(string cs) => _cs = cs;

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
