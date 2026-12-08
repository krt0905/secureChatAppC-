using Chat.Server.Core;
using Chat.Server.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Chat.Server.Tests;

/// <summary>
/// M5-T4 integration tests for group messaging persistence against a
/// real PostgreSQL database (securechat_test). Covers the P0 rules at
/// the repository level: ADMIN/MEMBER sends persist into the unified
/// messages table (conversation_id set, no separate table), idempotent
/// save on (sender, operationId) returns the original row, concurrent
/// retries produce exactly one row, operationId reuse for a different
/// message is a conflict, the 4000-char boundary persists, live GROUP
/// resolution (FindGroupByIdAsync) rejects PRIVATE and soft-deleted
/// conversations, active-member listing excludes former members, and
/// PRIVATE + Global Chat regression. Skipped entirely when
/// CHATAPP_TEST_DB is not set. Synthetic data only; cleans up its own
/// rows (FK-safe order).
/// </summary>
public sealed class GroupMessagingIntegrationTests : IAsyncLifetime
{
    private const string EnvVar = "CHATAPP_TEST_DB";

    private readonly string? _connectionString =
        Environment.GetEnvironmentVariable(EnvVar);

    private GroupMessagingDbContextFactoryStub? _factory;
    private EfGroupRepository? _groups;
    private EfMessageRepository? _messages;
    private EfConversationRepository? _conversations;

    // Unique prefix per test-class instance so concurrent xUnit
    // classes sharing the database never collide.
    private readonly string _tag = $"g5t4{Guid.NewGuid():N}"[..8];
    private readonly List<long> _accountIds = [];
    private readonly List<long> _conversationIds = [];

    public Task InitializeAsync()
    {
        if (_connectionString is not null)
        {
            _factory = new GroupMessagingDbContextFactoryStub(_connectionString);
            _groups = new EfGroupRepository(_factory, new GroupDeliveryCoordinator());
            _messages = new EfMessageRepository(_factory);
            _conversations = new EfConversationRepository(_factory);
        }
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        if (_factory is null) return;

        // FK-safe cleanup: join requests first, then messages,
        // then memberships, then conversations, then accounts.
        await using var context = await _factory.CreateDbContextAsync();
        var accountIds = _accountIds.ToList();
        var conversationIds = _conversationIds.ToList();

        await context.GroupJoinRequests
            .Where(g => conversationIds.Contains(g.ConversationId) ||
                        accountIds.Contains(g.TargetUserId))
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
        await context.UserProfiles
            .Where(p => accountIds.Contains(p.UserId))
            .ExecuteDeleteAsync();
        await context.Accounts
            .Where(a => accountIds.Contains(a.Id))
            .ExecuteDeleteAsync();
    }

    private void SkipIfNoDatabase()
    {
        if (_connectionString is null)
            throw new GroupMessagingSkipException(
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

    private async Task<long> CreateGroupAsync(long creatorId, string name)
    {
        var (status, group) = await _groups!.CreateGroupAsync(creatorId, name);
        Assert.Equal(GroupCreationStatus.Created, status);
        _conversationIds.Add(group!.ConversationId);
        return group.ConversationId;
    }

    private async Task AddMemberAsync(
        long conversationId, long accountId, string role)
    {
        await using var context = await _factory!.CreateDbContextAsync();
        context.ConversationMembers.Add(new ConversationMemberEntity
        {
            ConversationId = conversationId,
            AccountId = accountId,
            Role = role,
            JoinedAt = DateTimeOffset.UtcNow
        });
        await context.SaveChangesAsync();
    }

    private async Task EndMembershipAsync(
        long conversationId, long accountId)
    {
        await using var context = await _factory!.CreateDbContextAsync();
        await context.ConversationMembers
            .Where(cm => cm.ConversationId == conversationId &&
                         cm.AccountId == accountId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(cm => cm.LeftAt, DateTimeOffset.UtcNow));
    }

    private async Task SoftDeleteGroupAsync(long conversationId)
    {
        await using var context = await _factory!.CreateDbContextAsync();
        await context.Conversations
            .Where(c => c.Id == conversationId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(c => c.DeletedAt, DateTimeOffset.UtcNow));
    }

    // ------------------------------------------------------------------
    // Persistence: ADMIN/MEMBER sends land in the unified table
    // ------------------------------------------------------------------

    [Fact]
    public async Task Save_AdminSend_PersistsInUnifiedMessagesTable()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("admin");
        long groupId = await CreateGroupAsync(admin, $"{_tag} group");

        Guid operationId = Guid.NewGuid();

        var saved = await _messages!.SavePrivateAsync(
            groupId, admin, operationId, "hello group");

        Assert.NotNull(saved);
        Assert.True(saved!.Id > 0);
        Assert.Equal(groupId, saved.ConversationId);
        Assert.Equal(admin, saved.SenderAccountId);
        Assert.Equal("hello group", saved.Text);
        Assert.False(saved.WasDuplicate);
        Assert.False(saved.IsConflict);

        // The row lives in the SAME messages table used by private
        // messaging (conversation_id set) — no separate group table.
        await using var context = await _factory!.CreateDbContextAsync();
        var row = await context.Messages
            .SingleAsync(m => m.Id == saved.Id);

        Assert.Equal(groupId, row.ConversationId);
        Assert.Equal(admin, row.SenderAccountId);
        Assert.Equal("hello group", row.Content);
        Assert.Equal(operationId, row.OperationId);
        Assert.Equal("TEXT", row.MessageType);
    }

    [Fact]
    public async Task Save_MemberSend_Persists()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("admin2");
        long member = await CreateAccountAsync("member2");
        long groupId = await CreateGroupAsync(admin, $"{_tag} g2");
        await AddMemberAsync(groupId, member, "MEMBER");

        var saved = await _messages!.SavePrivateAsync(
            groupId, member, Guid.NewGuid(), "member here");

        Assert.NotNull(saved);
        Assert.Equal(member, saved!.SenderAccountId);
        Assert.Equal("member here", saved.Text);
    }

    // ------------------------------------------------------------------
    // Idempotency: (sender, operationId)
    // ------------------------------------------------------------------

    [Fact]
    public async Task Save_SameOperationId_ReturnsOriginalRow_NoDuplicate()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("admin3");
        long groupId = await CreateGroupAsync(admin, $"{_tag} g3");

        Guid operationId = Guid.NewGuid();

        var first = await _messages!.SavePrivateAsync(
            groupId, admin, operationId, "original");
        var retry = await _messages.SavePrivateAsync(
            groupId, admin, operationId, "original");

        Assert.NotNull(first);
        Assert.NotNull(retry);
        Assert.Equal(first!.Id, retry!.Id);
        Assert.False(first.WasDuplicate);
        Assert.True(retry.WasDuplicate);
        Assert.False(retry.IsConflict);

        // Exactly one row exists.
        await using var context = await _factory!.CreateDbContextAsync();
        int count = await context.Messages
            .CountAsync(m => m.ConversationId == groupId);
        Assert.Equal(1, count);
    }

    [Fact]
    public async Task Save_ConcurrentRetries_PersistExactlyOneRow()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("admin4");
        long groupId = await CreateGroupAsync(admin, $"{_tag} g4");

        Guid operationId = Guid.NewGuid();

        var tasks = Enumerable.Range(0, 5).Select(_ =>
            _messages!.SavePrivateAsync(groupId, admin, operationId, "raced"))
            .ToArray();

        var results = await Task.WhenAll(tasks);

        // All retries resolve to the SAME persisted message.
        Assert.All(results, r => Assert.NotNull(r));
        Assert.All(results, r => Assert.Equal(results[0]!.Id, r!.Id));

        await using var context = await _factory!.CreateDbContextAsync();
        int count = await context.Messages
            .CountAsync(m => m.ConversationId == groupId);
        Assert.Equal(1, count);
    }

    [Fact]
    public async Task Save_SameOperationIdDifferentText_IsConflict()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("admin5");
        long groupId = await CreateGroupAsync(admin, $"{_tag} g5");

        Guid operationId = Guid.NewGuid();

        var first = await _messages!.SavePrivateAsync(
            groupId, admin, operationId, "original");
        var conflict = await _messages.SavePrivateAsync(
            groupId, admin, operationId, "different");

        Assert.NotNull(first);
        Assert.NotNull(conflict);
        Assert.True(conflict!.IsConflict);
    }

    [Fact]
    public async Task Save_SameOperationIdDifferentConversation_IsConflict()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("admin6");
        long groupA = await CreateGroupAsync(admin, $"{_tag} g6a");
        long groupB = await CreateGroupAsync(admin, $"{_tag} g6b");

        Guid operationId = Guid.NewGuid();

        var first = await _messages!.SavePrivateAsync(
            groupA, admin, operationId, "same text");
        var conflict = await _messages.SavePrivateAsync(
            groupB, admin, operationId, "same text");

        Assert.NotNull(first);
        Assert.NotNull(conflict);
        Assert.True(conflict!.IsConflict);
    }

    [Fact]
    public async Task Save_TextExactly4000_Persists()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("admin7");
        long groupId = await CreateGroupAsync(admin, $"{_tag} g7");

        string text = new('a', 4000);

        var saved = await _messages!.SavePrivateAsync(
            groupId, admin, Guid.NewGuid(), text);

        Assert.NotNull(saved);
        Assert.Equal(4000, saved!.Text.Length);
    }

    // ------------------------------------------------------------------
    // Live GROUP resolution (handler authorization data)
    // ------------------------------------------------------------------

    [Fact]
    public async Task FindGroup_PrivateConversation_ReturnsNull()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("alice8");
        long bob = await CreateAccountAsync("bob8");

        var (_, conversation) = await _conversations!.FindOrCreatePrivateAsync(
            alice, bob);
        _conversationIds.Add(conversation!.ConversationId);

        // A PRIVATE conversation is never a GROUP — the handler maps
        // this to the generic group_not_found (no enumeration).
        var group = await _groups!.FindGroupByIdAsync(
            conversation.ConversationId);

        Assert.Null(group);
    }

    [Fact]
    public async Task FindGroup_SoftDeletedGroup_ReturnsNull()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("admin9");
        long groupId = await CreateGroupAsync(admin, $"{_tag} g9");

        Assert.NotNull(await _groups!.FindGroupByIdAsync(groupId));

        await SoftDeleteGroupAsync(groupId);

        Assert.Null(await _groups.FindGroupByIdAsync(groupId));
    }

    [Fact]
    public async Task ActiveMembers_ExcludesFormerMembers()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("admin10");
        long member = await CreateAccountAsync("member10");
        long former = await CreateAccountAsync("former10");
        long groupId = await CreateGroupAsync(admin, $"{_tag} g10");
        await AddMemberAsync(groupId, member, "MEMBER");
        await AddMemberAsync(groupId, former, "MEMBER");

        await EndMembershipAsync(groupId, former);

        var usernames = await _groups!.GetActiveMemberUsernamesAsync(groupId);

        // Former members (left_at != NULL) are never listed, so they
        // can never receive a live group push.
        Assert.Equal(2, usernames.Count);
        Assert.Contains(usernames, u => u.EndsWith("_admin10"));
        Assert.Contains(usernames, u => u.EndsWith("_member10"));
        Assert.DoesNotContain(usernames, u => u.EndsWith("_former10"));
    }

    // ------------------------------------------------------------------
    // Regression: PRIVATE + Global Chat unaffected
    // ------------------------------------------------------------------

    [Fact]
    public async Task Regression_PrivateMessagingStillWorks_AfterGroupSends()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("alice11");
        long bob = await CreateAccountAsync("bob11");
        long groupId = await CreateGroupAsync(alice, $"{_tag} g11");

        // A group send...
        var groupMsg = await _messages!.SavePrivateAsync(
            groupId, alice, Guid.NewGuid(), "to the group");
        Assert.NotNull(groupMsg);

        // ...does not disturb the private find-or-create path.
        var (status, conversation) = await _conversations!.FindOrCreatePrivateAsync(
            alice, bob);
        Assert.Equal(PrivateConversationStatus.Created, status);
        _conversationIds.Add(conversation!.ConversationId);

        var privateMsg = await _messages.SavePrivateAsync(
            conversation.ConversationId, alice, Guid.NewGuid(), "private hi");

        Assert.NotNull(privateMsg);
        Assert.Equal(conversation.ConversationId, privateMsg!.ConversationId);
        Assert.NotEqual(groupMsg!.Id, privateMsg.Id);
    }

    [Fact]
    public async Task Regression_GlobalChatStillWorks_AfterGroupSends()
    {
        SkipIfNoDatabase();
        long admin = await CreateAccountAsync("admin12");
        long groupId = await CreateGroupAsync(admin, $"{_tag} g12");

        await _messages!.SavePrivateAsync(
            groupId, admin, Guid.NewGuid(), "group text");

        // Global chat (username-addressed, conversation_id NULL) is
        // untouched by group messaging.
        var global = await _messages.SaveAsync(
            $"{_tag}_admin12", "global hello");

        Assert.NotNull(global);
        await using var context = await _factory!.CreateDbContextAsync();
        var row = await context.Messages
            .SingleAsync(m => m.Id == global!.Id);
        Assert.Null(row.ConversationId);
    }

    private sealed class GroupMessagingSkipException : Exception
    {
        public GroupMessagingSkipException(string reason) : base(reason) { }
    }

    private sealed class GroupMessagingDbContextFactoryStub
        : IDbContextFactory<ChatDbContext>
    {
        private readonly string _cs;
        public GroupMessagingDbContextFactoryStub(string cs) => _cs = cs;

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
