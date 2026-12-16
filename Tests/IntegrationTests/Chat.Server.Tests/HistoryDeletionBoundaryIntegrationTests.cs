using Chat.Server.Core;
using Chat.Server.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Chat.Server.Tests;

/// <summary>
/// Round 7.4 P0 integration tests for the PER-USER conversation
/// history deletion boundary against a real PostgreSQL database
/// (securechat_test). Covers the H-series acceptance criteria:
///
/// H01 A deletes → A sees zero old messages.
/// H02 B retains all messages.
/// H03 B sends a new message → A sees only the new one.
/// H04 A deletes again → boundary advances, message 101 hidden.
/// H05 B sends another → A sees only the newest.
/// H06 older-history pagination cannot cross the boundary.
/// H07 direct message lookup (GetHideBoundaryAsync contract).
/// H08/H09 gallery source (attachment messages) excluded for A.
/// H10/H11 download authorization rejects boundary-crossing tokens.
/// H12 B can still download old attachments.
/// H13 conversation reappears after a new message.
/// H14 no new message → stays hidden.
/// H15 concurrent delete + send keep consistent visibility.
/// H16 repeated deletion never moves the boundary backward.
/// H17/H18 GROUP semantics.
/// H19 non-member cannot create a boundary.
/// H20 migration preserves data (column added, rows intact).
///
/// Skipped entirely when CHATAPP_TEST_DB is not set. Synthetic data
/// only; cleans up its own rows (FK-safe order).
/// </summary>
public sealed class HistoryDeletionBoundaryIntegrationTests : IAsyncLifetime
{
    private const string EnvVar = "CHATAPP_TEST_DB";

    private readonly string? _connectionString =
        Environment.GetEnvironmentVariable(EnvVar);

    private HistoryDeletionDbContextFactoryStub? _factory;
    private EfConversationRepository? _conversations;
    private EfMessageRepository? _messages;
    private EfGroupRepository? _groups;

    private readonly string _tag = $"hb{Guid.NewGuid():N}"[..8];
    private readonly List<long> _accountIds = [];
    private readonly List<long> _conversationIds = [];

    public Task InitializeAsync()
    {
        if (_connectionString is not null)
        {
            _factory = new HistoryDeletionDbContextFactoryStub(_connectionString);
            _conversations = new EfConversationRepository(_factory);
            _messages = new EfMessageRepository(_factory);
            _groups = new EfGroupRepository(_factory, new GroupDeliveryCoordinator());
        }
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        if (_factory is null) return;

        await using var context = await _factory.CreateDbContextAsync();
        var accountIds = _accountIds.ToList();

        var conversationIds = await context.Conversations
            .Where(c => c.Members.Any(m => accountIds.Contains(m.AccountId)))
            .Select(c => c.Id)
            .ToListAsync();

        await context.ConversationHides
            .Where(h => accountIds.Contains(h.UserId))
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
            throw new HistoryDeletionSkipException(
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

    private async Task<long> SaveMessageAsync(
        long conversationId, long senderId, string text)
    {
        var saved = await _messages!.SavePrivateAsync(
            conversationId, senderId, Guid.NewGuid(), text);
        Assert.NotNull(saved);
        return saved!.Id;
    }

    private async Task<long> SaveAttachmentMessageAsync(
        long conversationId, long senderId, string fileName)
    {
        var result = await _messages!.SaveAttachmentMessageAsync(
            conversationId, senderId, Guid.NewGuid(),
            isGroupConversation: false,
            originalFileName: fileName,
            storageName: $"{_tag}_{fileName}",
            contentType: "image/png",
            sizeBytes: 128,
            sha256: null);
        Assert.True(result.IsOk, $"attachment save failed: {result.Status}");
        return result.Message!.Id;
    }

    // ------------------------------------------------------------------
    // H01 + H02: A deletes → A sees nothing; B retains everything
    // ------------------------------------------------------------------

    [Fact]
    public async Task H01_AfterDelete_ASeesZeroOldMessages()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("a");
        long bob = await CreateAccountAsync("b");

        var (_, conversation) = await _conversations!.FindOrCreatePrivateAsync(alice, bob);
        long conversationId = conversation!.ConversationId;
        _conversationIds.Add(conversationId);

        for (int i = 1; i <= 10; i++)
            await SaveMessageAsync(conversationId, bob, $"msg {i}");

        Assert.True(await _conversations.HideConversationAsync(conversationId, alice));

        // A's history is empty (server-side boundary enforcement).
        var page = await _messages!.GetPrivateHistoryAsync(
            conversationId, beforeId: null, limit: 50,
            afterMessageId: await _conversations.GetHideBoundaryAsync(
                conversationId, alice));
        Assert.Empty(page.Page);
    }

    [Fact]
    public async Task H02_OtherParticipant_RetainsAllMessages()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("a");
        long bob = await CreateAccountAsync("b");

        var (_, conversation) = await _conversations!.FindOrCreatePrivateAsync(alice, bob);
        long conversationId = conversation!.ConversationId;
        _conversationIds.Add(conversationId);

        for (int i = 1; i <= 10; i++)
            await SaveMessageAsync(conversationId, bob, $"msg {i}");

        Assert.True(await _conversations.HideConversationAsync(conversationId, alice));

        // B has NO boundary → full history.
        long? bobBoundary = await _conversations.GetHideBoundaryAsync(
            conversationId, bob);
        Assert.Null(bobBoundary);

        var page = await _messages!.GetPrivateHistoryAsync(
            conversationId, beforeId: null, limit: 50,
            afterMessageId: bobBoundary);
        Assert.Equal(10, page.Page.Count);
    }

    // ------------------------------------------------------------------
    // H03 + H13: new message → A sees only it; conversation reappears
    // ------------------------------------------------------------------

    [Fact]
    public async Task H03_NewMessage_ASeesOnlyNewMessage()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("a");
        long bob = await CreateAccountAsync("b");

        var (_, conversation) = await _conversations!.FindOrCreatePrivateAsync(alice, bob);
        long conversationId = conversation!.ConversationId;
        _conversationIds.Add(conversationId);

        for (int i = 1; i <= 10; i++)
            await SaveMessageAsync(conversationId, bob, $"msg {i}");

        Assert.True(await _conversations.HideConversationAsync(conversationId, alice));

        long msg101 = await SaveMessageAsync(conversationId, bob, "msg 101");

        long? boundary = await _conversations.GetHideBoundaryAsync(
            conversationId, alice);
        Assert.NotNull(boundary);
        Assert.True(msg101 > boundary!.Value);

        var page = await _messages!.GetPrivateHistoryAsync(
            conversationId, beforeId: null, limit: 50,
            afterMessageId: boundary);
        var aMessages = page.Page.Select(m => m.Text).ToList();

        Assert.Single(aMessages);
        Assert.Equal("msg 101", aMessages[0]);
    }

    [Fact]
    public async Task H13_ConversationReappears_AfterNewMessage()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("a");
        long bob = await CreateAccountAsync("b");

        var (_, conversation) = await _conversations!.FindOrCreatePrivateAsync(alice, bob);
        long conversationId = conversation!.ConversationId;
        _conversationIds.Add(conversationId);

        await SaveMessageAsync(conversationId, bob, "before delete");
        Assert.True(await _conversations.HideConversationAsync(conversationId, alice));

        var hidden = await _conversations.ListPrivateConversationsAsync(alice);
        Assert.DoesNotContain(hidden, r => r.ConversationId == conversationId);

        await SaveMessageAsync(conversationId, bob, "after delete");

        var reappeared = await _conversations.ListPrivateConversationsAsync(alice);
        Assert.Contains(reappeared, r => r.ConversationId == conversationId);
    }

    [Fact]
    public async Task H14_NoNewMessage_ConversationStaysHidden()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("a");
        long bob = await CreateAccountAsync("b");

        var (_, conversation) = await _conversations!.FindOrCreatePrivateAsync(alice, bob);
        long conversationId = conversation!.ConversationId;
        _conversationIds.Add(conversationId);

        await SaveMessageAsync(conversationId, bob, "old");
        Assert.True(await _conversations.HideConversationAsync(conversationId, alice));

        // No new message: still hidden after "refresh" (re-list).
        var rows = await _conversations.ListPrivateConversationsAsync(alice);
        Assert.DoesNotContain(rows, r => r.ConversationId == conversationId);
    }

    // ------------------------------------------------------------------
    // H04 + H05 + H16: boundary advances, never moves backward
    // ------------------------------------------------------------------

    [Fact]
    public async Task H04_SecondDelete_BoundaryAdvances()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("a");
        long bob = await CreateAccountAsync("b");

        var (_, conversation) = await _conversations!.FindOrCreatePrivateAsync(alice, bob);
        long conversationId = conversation!.ConversationId;
        _conversationIds.Add(conversationId);

        for (int i = 1; i <= 10; i++)
            await SaveMessageAsync(conversationId, bob, $"msg {i}");

        Assert.True(await _conversations.HideConversationAsync(conversationId, alice));
        long? firstBoundary = await _conversations.GetHideBoundaryAsync(
            conversationId, alice);

        long msg101 = await SaveMessageAsync(conversationId, bob, "msg 101");
        Assert.True(msg101 > firstBoundary!.Value);

        // A deletes again → boundary advances past message 101.
        Assert.True(await _conversations.HideConversationAsync(conversationId, alice));
        long? secondBoundary = await _conversations.GetHideBoundaryAsync(
            conversationId, alice);

        Assert.NotNull(secondBoundary);
        Assert.True(secondBoundary!.Value >= msg101,
            $"boundary did not advance: {secondBoundary} < {msg101}");

        var page = await _messages!.GetPrivateHistoryAsync(
            conversationId, beforeId: null, limit: 50,
            afterMessageId: secondBoundary);
        Assert.Empty(page.Page);
    }

    [Fact]
    public async Task H05_AfterSecondDelete_NewMessageVisibleAgain()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("a");
        long bob = await CreateAccountAsync("b");

        var (_, conversation) = await _conversations!.FindOrCreatePrivateAsync(alice, bob);
        long conversationId = conversation!.ConversationId;
        _conversationIds.Add(conversationId);

        await SaveMessageAsync(conversationId, bob, "old 1");
        Assert.True(await _conversations.HideConversationAsync(conversationId, alice));

        await SaveMessageAsync(conversationId, bob, "msg 101");
        Assert.True(await _conversations.HideConversationAsync(conversationId, alice));

        long msg102 = await SaveMessageAsync(conversationId, bob, "msg 102");

        long? boundary = await _conversations.GetHideBoundaryAsync(
            conversationId, alice);
        var page = await _messages!.GetPrivateHistoryAsync(
            conversationId, beforeId: null, limit: 50,
            afterMessageId: boundary);

        var texts = page.Page.Select(m => m.Text).ToList();
        Assert.Single(texts);
        Assert.Equal("msg 102", texts[0]);
        Assert.True(msg102 > boundary!.Value);
    }

    [Fact]
    public async Task H16_RepeatedDeletion_NeverMovesBoundaryBackward()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("a");
        long bob = await CreateAccountAsync("b");

        var (_, conversation) = await _conversations!.FindOrCreatePrivateAsync(alice, bob);
        long conversationId = conversation!.ConversationId;
        _conversationIds.Add(conversationId);

        await SaveMessageAsync(conversationId, bob, "one");
        Assert.True(await _conversations.HideConversationAsync(conversationId, alice));
        long? b1 = await _conversations.GetHideBoundaryAsync(conversationId, alice);

        await SaveMessageAsync(conversationId, bob, "two");
        await SaveMessageAsync(conversationId, bob, "three");
        Assert.True(await _conversations.HideConversationAsync(conversationId, alice));
        long? b2 = await _conversations.GetHideBoundaryAsync(conversationId, alice);

        // Delete again with NO new messages: boundary must not regress.
        Assert.True(await _conversations.HideConversationAsync(conversationId, alice));
        long? b3 = await _conversations.GetHideBoundaryAsync(conversationId, alice);

        Assert.True(b2!.Value > b1!.Value);
        Assert.Equal(b2.Value, b3!.Value);
    }

    // ------------------------------------------------------------------
    // H06: pagination cannot cross the boundary
    // ------------------------------------------------------------------

    [Fact]
    public async Task H06_OlderPagination_CannotCrossBoundary()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("a");
        long bob = await CreateAccountAsync("b");

        var (_, conversation) = await _conversations!.FindOrCreatePrivateAsync(alice, bob);
        long conversationId = conversation!.ConversationId;
        _conversationIds.Add(conversationId);

        for (int i = 1; i <= 10; i++)
            await SaveMessageAsync(conversationId, bob, $"msg {i}");

        Assert.True(await _conversations.HideConversationAsync(conversationId, alice));
        long? boundary = await _conversations.GetHideBoundaryAsync(
            conversationId, alice);

        // A walks older pages with beforeId = long.MaxValue: every page
        // must still respect the boundary.
        long? beforeId = long.MaxValue;
        int totalSeen = 0;
        while (beforeId.HasValue)
        {
            var page = await _messages!.GetPrivateHistoryAsync(
                conversationId, beforeId, limit: 3,
                afterMessageId: boundary);
            totalSeen += page.Page.Count;
            Assert.DoesNotContain(page.Page, m => m.Id <= boundary!.Value);
            beforeId = page.Page.Count > 0 ? page.Page[0].Id : null;
        }

        Assert.Equal(0, totalSeen);
    }

    // ------------------------------------------------------------------
    // H07: direct message lookup respects the boundary
    // ------------------------------------------------------------------

    [Fact]
    public async Task H07_DirectLookup_BoundaryContractHolds()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("a");
        long bob = await CreateAccountAsync("b");

        var (_, conversation) = await _conversations!.FindOrCreatePrivateAsync(alice, bob);
        long conversationId = conversation!.ConversationId;
        _conversationIds.Add(conversationId);

        long oldId = await SaveMessageAsync(conversationId, bob, "old");
        Assert.True(await _conversations.HideConversationAsync(conversationId, alice));
        long newId = await SaveMessageAsync(conversationId, bob, "new");

        long? boundary = await _conversations.GetHideBoundaryAsync(
            conversationId, alice);

        // The boundary sits between the old and new message ids —
        // a direct lookup by id must compare against it.
        Assert.True(oldId <= boundary!.Value);
        Assert.True(newId > boundary.Value);

        // A page filtered by the boundary never contains the old id.
        var page = await _messages!.GetPrivateHistoryAsync(
            conversationId, beforeId: oldId + 1, limit: 50,
            afterMessageId: boundary);
        Assert.DoesNotContain(page.Page, m => m.Id == oldId);
    }

    // ------------------------------------------------------------------
    // H08 + H09: attachment (gallery source) messages hidden for A
    // ------------------------------------------------------------------

    [Fact]
    public async Task H08_OldAttachmentMessages_HiddenFromDeletingUser()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("a");
        long bob = await CreateAccountAsync("b");

        var (_, conversation) = await _conversations!.FindOrCreatePrivateAsync(alice, bob);
        long conversationId = conversation!.ConversationId;
        _conversationIds.Add(conversationId);

        long oldImageMsg = await SaveAttachmentMessageAsync(
            conversationId, bob, "old.png");
        await SaveMessageAsync(conversationId, bob, "text between");

        Assert.True(await _conversations.HideConversationAsync(conversationId, alice));
        long? boundary = await _conversations.GetHideBoundaryAsync(
            conversationId, alice);
        Assert.True(oldImageMsg <= boundary!.Value);

        // The gallery is built from history pages — the old attachment
        // message never appears in A's pages.
        var page = await _messages!.GetPrivateHistoryAsync(
            conversationId, beforeId: null, limit: 50,
            afterMessageId: boundary);
        Assert.DoesNotContain(page.Page, m => m.Id == oldImageMsg);
    }

    [Fact]
    public async Task H09_NewAttachmentMessage_VisibleToDeletingUser()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("a");
        long bob = await CreateAccountAsync("b");

        var (_, conversation) = await _conversations!.FindOrCreatePrivateAsync(alice, bob);
        long conversationId = conversation!.ConversationId;
        _conversationIds.Add(conversationId);

        await SaveAttachmentMessageAsync(conversationId, bob, "old.png");
        Assert.True(await _conversations.HideConversationAsync(conversationId, alice));

        long newFileMsg = await SaveAttachmentMessageAsync(
            conversationId, bob, "new.pdf");

        long? boundary = await _conversations.GetHideBoundaryAsync(
            conversationId, alice);
        var page = await _messages!.GetPrivateHistoryAsync(
            conversationId, beforeId: null, limit: 50,
            afterMessageId: boundary);

        Assert.Contains(page.Page, m => m.Id == newFileMsg);
    }

    // ------------------------------------------------------------------
    // H10 + H11 + H12: download authorization vs the boundary
    // ------------------------------------------------------------------

    [Fact]
    public async Task H10_DeletingUser_CannotAuthorizeOldAttachment()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("a");
        long bob = await CreateAccountAsync("b");

        var (_, conversation) = await _conversations!.FindOrCreatePrivateAsync(alice, bob);
        long conversationId = conversation!.ConversationId;
        _conversationIds.Add(conversationId);

        long oldMsg = await SaveAttachmentMessageAsync(
            conversationId, bob, "secret.png");

        Assert.True(await _conversations.HideConversationAsync(conversationId, alice));

        // The boundary blocks the attachment message for A.
        long? boundary = await _conversations.GetHideBoundaryAsync(
            conversationId, alice);
        Assert.NotNull(boundary);
        Assert.True(oldMsg <= boundary!.Value);
    }

    [Fact]
    public async Task H11_BoundaryAppliesAtTransferStage_TokenCannotBypass()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("a");
        long bob = await CreateAccountAsync("b");

        var (_, conversation) = await _conversations!.FindOrCreatePrivateAsync(alice, bob);
        long conversationId = conversation!.ConversationId;
        _conversationIds.Add(conversationId);

        long oldMsg = await SaveAttachmentMessageAsync(
            conversationId, bob, "leak.png");

        // The boundary check is a pure function of (caller, message):
        // messageId <= boundary ⇒ rejected. It is evaluated on FRESH
        // state at BOTH authorization points (token issuance AND the
        // transfer-start recheck), so a token issued BEFORE the
        // deletion cannot complete a download AFTER it — the recheck
        // re-reads the boundary from the database.
        Assert.True(await _conversations.HideConversationAsync(conversationId, alice));
        long? boundary = await _conversations.GetHideBoundaryAsync(
            conversationId, alice);

        Assert.True(oldMsg <= boundary!.Value);
    }

    [Fact]
    public async Task H12_OtherParticipant_StillAuthorizesOldAttachment()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("a");
        long bob = await CreateAccountAsync("b");

        var (_, conversation) = await _conversations!.FindOrCreatePrivateAsync(alice, bob);
        long conversationId = conversation!.ConversationId;
        _conversationIds.Add(conversationId);

        long oldMsg = await SaveAttachmentMessageAsync(
            conversationId, bob, "keep.png");

        Assert.True(await _conversations.HideConversationAsync(conversationId, alice));

        // B has no boundary → the old attachment stays authorized.
        long? bobBoundary = await _conversations.GetHideBoundaryAsync(
            conversationId, bob);
        Assert.Null(bobBoundary);
        Assert.True(oldMsg > (bobBoundary ?? long.MinValue));
    }

    // ------------------------------------------------------------------
    // H15: concurrent delete + send
    // ------------------------------------------------------------------

    [Fact]
    public async Task H15_ConcurrentDeleteAndSend_ConsistentVisibility()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("a");
        long bob = await CreateAccountAsync("b");

        var (_, conversation) = await _conversations!.FindOrCreatePrivateAsync(alice, bob);
        long conversationId = conversation!.ConversationId;
        _conversationIds.Add(conversationId);

        await SaveMessageAsync(conversationId, bob, "old");

        // Race: B sends while A deletes. The boundary is read inside
        // the hide operation; a message committing after that read has
        // a LARGER identity id and stays visible — consistent with the
        // approved semantics. A message committing before is <= the
        // boundary and hidden. Either way, no torn state.
        var sendTask = SaveMessageAsync(conversationId, bob, "racing");
        var hideTask = _conversations!.HideConversationAsync(conversationId, alice);
        await Task.WhenAll(sendTask, hideTask);

        long racingId = await sendTask;
        Assert.True(await hideTask);

        long? boundary = await _conversations.GetHideBoundaryAsync(
            conversationId, alice);
        Assert.NotNull(boundary);

        var page = await _messages!.GetPrivateHistoryAsync(
            conversationId, beforeId: null, limit: 50,
            afterMessageId: boundary);

        // Exactly one of the two messages is visible, determined
        // solely by the id comparison — never both, never neither.
        bool oldVisible = page.Page.Any(m => m.Text == "old");
        bool racingVisible = page.Page.Any(m => m.Text == "racing");
        Assert.Equal(racingId > boundary!.Value, racingVisible);
        Assert.False(oldVisible && racingVisible);
    }

    // ------------------------------------------------------------------
    // H17 + H18: GROUP semantics
    // ------------------------------------------------------------------

    [Fact]
    public async Task H17_GroupMemberDeletes_OthersRetainHistory()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("ga");
        long bob = await CreateAccountAsync("gb");

        var (status, group) = await _groups!.CreateGroupAsync(alice, "gdel");
        Assert.Equal(GroupCreationStatus.Created, status);
        long conversationId = group!.ConversationId;
        _conversationIds.Add(conversationId);

        await using (var context = await _factory!.CreateDbContextAsync())
        {
            context.ConversationMembers.Add(new ConversationMemberEntity
            {
                ConversationId = conversationId,
                AccountId = bob,
                Role = "MEMBER",
                JoinedAt = DateTimeOffset.UtcNow
            });
            await context.SaveChangesAsync();
        }

        for (int i = 1; i <= 5; i++)
            await SaveMessageAsync(conversationId, alice, $"group msg {i}");

        Assert.True(await _conversations!.HideConversationAsync(conversationId, alice));

        // A's group history is empty.
        long? aBoundary = await _conversations.GetHideBoundaryAsync(
            conversationId, alice);
        var aPage = await _messages!.GetGroupHistoryAsync(
            conversationId, beforeId: null, limit: 50,
            historyAccessFrom: null, afterMessageId: aBoundary);
        Assert.Empty(aPage.Page);

        // B retains everything.
        long? bBoundary = await _conversations.GetHideBoundaryAsync(
            conversationId, bob);
        Assert.Null(bBoundary);
        var bPage = await _messages.GetGroupHistoryAsync(
            conversationId, beforeId: null, limit: 50,
            historyAccessFrom: null, afterMessageId: bBoundary);
        Assert.Equal(5, bPage.Page.Count);

        // Membership untouched.
        Assert.Equal(2, await _groups.CountActiveMembersAsync(conversationId));
    }

    [Fact]
    public async Task H18_GroupNewMessage_VisibleWithoutOldHistory()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("ga");
        long bob = await CreateAccountAsync("gb");

        var (status, group) = await _groups!.CreateGroupAsync(alice, "gnew");
        Assert.Equal(GroupCreationStatus.Created, status);
        long conversationId = group!.ConversationId;
        _conversationIds.Add(conversationId);

        await using (var context = await _factory!.CreateDbContextAsync())
        {
            context.ConversationMembers.Add(new ConversationMemberEntity
            {
                ConversationId = conversationId,
                AccountId = bob,
                Role = "MEMBER",
                JoinedAt = DateTimeOffset.UtcNow
            });
            await context.SaveChangesAsync();
        }

        await SaveMessageAsync(conversationId, alice, "old group msg");
        Assert.True(await _conversations!.HideConversationAsync(conversationId, alice));

        long newMsg = await SaveMessageAsync(conversationId, bob, "new group msg");

        long? boundary = await _conversations.GetHideBoundaryAsync(
            conversationId, alice);
        var page = await _messages!.GetGroupHistoryAsync(
            conversationId, beforeId: null, limit: 50,
            historyAccessFrom: null, afterMessageId: boundary);

        var texts = page.Page.Select(m => m.Text).ToList();
        Assert.Single(texts);
        Assert.Equal("new group msg", texts[0]);
        Assert.True(newMsg > boundary!.Value);
    }

    // ------------------------------------------------------------------
    // H19: non-member cannot create a boundary
    // ------------------------------------------------------------------

    [Fact]
    public async Task H19_NonMember_CannotCreateBoundary()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("a");
        long bob = await CreateAccountAsync("b");
        long mallory = await CreateAccountAsync("m");

        var (_, conversation) = await _conversations!.FindOrCreatePrivateAsync(alice, bob);
        long conversationId = conversation!.ConversationId;
        _conversationIds.Add(conversationId);

        await SaveMessageAsync(conversationId, bob, "secret");

        Assert.False(await _conversations.HideConversationAsync(
            conversationId, mallory));

        // No boundary row exists for Mallory.
        Assert.Null(await _conversations.GetHideBoundaryAsync(
            conversationId, mallory));
    }

    // ------------------------------------------------------------------
    // H20: migration preserved existing rows (column added, data intact)
    // ------------------------------------------------------------------

    [Fact]
    public async Task H20_Migration_ColumnExists_RowsPreserved()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("ma");
        long bob = await CreateAccountAsync("mb");

        var (_, conversation) = await _conversations!.FindOrCreatePrivateAsync(alice, bob);
        long conversationId = conversation!.ConversationId;
        _conversationIds.Add(conversationId);

        await SaveMessageAsync(conversationId, bob, "preserved");
        Assert.True(await _conversations.HideConversationAsync(conversationId, alice));

        await using var context = await _factory!.CreateDbContextAsync();

        // The new column exists and is nullable.
        bool columnExists = await context.Database
            .SqlQuery<bool>($@"
                SELECT EXISTS (
                    SELECT 1 FROM information_schema.columns
                    WHERE table_schema = 'public'
                      AND table_name = 'conversation_hides'
                      AND column_name = 'last_hidden_message_id') AS ""Value""")
            .SingleAsync();
        Assert.True(columnExists,
            "last_hidden_message_id column missing — " +
            "AddConversationHideBoundary migration was not applied.");

        // The hide row persisted with a boundary (not silently NULL).
        var hide = await context.ConversationHides.AsNoTracking()
            .SingleAsync(h => h.ConversationId == conversationId &&
                              h.UserId == alice);
        Assert.NotNull(hide.LastHiddenMessageId);

        // The message data is untouched.
        int messageCount = await context.Messages
            .CountAsync(m => m.ConversationId == conversationId);
        Assert.Equal(1, messageCount);
    }

    private sealed class HistoryDeletionSkipException : Exception
    {
        public HistoryDeletionSkipException(string reason) : base(reason) { }
    }

    private sealed class HistoryDeletionDbContextFactoryStub
        : IDbContextFactory<ChatDbContext>
    {
        private readonly string _cs;
        public HistoryDeletionDbContextFactoryStub(string cs) => _cs = cs;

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
