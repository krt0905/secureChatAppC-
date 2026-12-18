using Chat.Server.Core;
using Chat.Server.Core.Groups;
using Chat.Server.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Chat.Server.Tests;

/// <summary>
/// Integration tests for the approved GROUP HISTORY POLICY C and the
/// GROUP BAN decision, against a real PostgreSQL database
/// (securechat_test). Skipped entirely when CHATAPP_TEST_DB is not
/// set. Synthetic data only; cleans up its own rows (FK-safe order).
///
/// H01-H04 — history policy C (re-added members see the COMPLETE
/// group history, including messages sent while they were not
/// members; while inactive they must NOT access history):
///   H01: re-added member's history_access_from = group.created_at
///        (full history) even when the group does NOT share all
///        history (direct add path).
///   H02: re-added member via invitation approval also gets the full
///        history boundary (group.created_at).
///   H03: first-time member keeps M5-T3-D02 semantics (joined_at
///        boundary when the group does not share all history).
///   H04: while the membership is CLOSED (left_at != NULL) the
///        former member has no active membership — the boundary
///        lookup returns null and the role lookup returns null (no
///        history access); after re-add the full history is visible
///        (GetGroupHistoryAsync returns the pre-leave messages too).
///
/// B01-B20 — group ban (sole ADMIN bans/unbans users):
///   B01: ADMIN bans an active MEMBER — Success; membership ended
///        (left_at set) and an ACTIVE ban row exists, atomically.
///   B02: ban with optional reason persists the trimmed reason.
///   B03: ban with whitespace-only reason persists NULL.
///   B04: ban with a reason longer than 500 chars → InvalidRequest.
///   B05: MEMBER caller → NotAdmin.
///   B06: non-member caller → NotMember.
///   B07: unknown target account → TargetNotFound.
///   B08: self-ban → InvalidRequest.
///   B09: banning another ADMIN → InvalidRequest (single-ADMIN model
///        keeps the group administrable).
///   B10: double ban (already ACTIVE ban) → InvalidRequest.
///   B11: PRIVATE conversation → GroupNotFound.
///   B12: nonexistent conversation → GroupNotFound.
///   B13: banned user cannot be re-added (AddMemberAsync →
///        InvalidRequest) while the ban is active.
///   B14: banned user cannot re-join via invitation approval
///        (ReviewInvitationAsync → InvalidState).
///   B15: banned user cannot send messages (SaveGroupMessageAsync →
///        NotMember — membership ended atomically with the ban).
///   B16: banned user cannot read history
///        (GetActiveMemberHistoryAccessFromAsync → null + role null).
///   B17: banned user cannot download attachments
///        (IsBannedAsync → true drives the authorization rejection).
///   B18: unban by ADMIN → Success; ban row preserved with
///        unbanned_at/unbanned_by set; no ACTIVE ban remains.
///   B19: unban by MEMBER → NotAdmin; unban of a not-banned user →
///        InvalidRequest.
///   B20: after unban the user CAN be re-added (AddMemberAsync →
///        Success) and ListBansAsync returns only ACTIVE bans with
///        public data.
/// </summary>
public sealed class GroupBanAndHistoryPolicyCTests : IAsyncLifetime
{
    private const string EnvVar = "CHATAPP_TEST_DB";

    private readonly string? _connectionString =
        Environment.GetEnvironmentVariable(EnvVar);

    private BanTestDbContextFactoryStub? _factory;
    private EfGroupRepository? _groups;
    private EfMessageRepository? _messages;
    private IGroupInvitationRepository? _invitations;

    // Unique prefix per test-class instance so concurrent xUnit
    // classes sharing the database never collide.
    private readonly string _tag = $"gban{Guid.NewGuid():N}"[..8];
    private readonly List<long> _accountIds = [];
    private readonly List<long> _conversationIds = [];

    public Task InitializeAsync()
    {
        if (_connectionString is not null)
        {
            _factory = new BanTestDbContextFactoryStub(_connectionString);
            _groups = new EfGroupRepository(_factory, new GroupDeliveryCoordinator());
            _messages = new EfMessageRepository(_factory);
            _invitations = _groups;
        }
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        if (_factory is null) return;

        // FK-safe cleanup: bans and join requests first, then
        // messages, then memberships, then conversations, then
        // accounts.
        await using var context = await _factory.CreateDbContextAsync();
        var accountIds = _accountIds.ToList();
        var conversationIds = _conversationIds.ToList();

        await context.GroupBans
            .Where(b => conversationIds.Contains(b.ConversationId) ||
                        accountIds.Contains(b.BannedAccountId))
            .ExecuteDeleteAsync();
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
            throw new BanTestSkipException(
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

    /// <summary>Inserts a TEXT message directly (bypasses the send
    /// authorization — the tests control membership explicitly).</summary>
    private async Task<long> InsertMessageAsync(
        long conversationId, long senderId, string text)
    {
        await using var context = await _factory!.CreateDbContextAsync();
        var message = new MessageEntity
        {
            SenderAccountId = senderId,
            Content = text,
            CreatedAt = DateTimeOffset.UtcNow,
            ConversationId = conversationId,
            OperationId = Guid.NewGuid(),
            MessageType = "TEXT"
        };
        context.Messages.Add(message);
        await context.SaveChangesAsync();
        return message.Id;
    }

    // ------------------------------------------------------------------
    // H01-H04: history policy C
    // ------------------------------------------------------------------

    /// <summary>H01: re-added member (direct add path) gets the FULL
    /// history boundary (group.created_at) even when the group does
    /// NOT share all history.</summary>
    [Fact]
    public async Task H01_ReaddedMemberDirectAdd_GetsFullHistoryBoundary()
    {
        SkipIfNoDatabase();

        long admin = await CreateAccountAsync("h01admin");
        long target = await CreateAccountAsync("h01target");
        long groupId = await CreateGroupAsync(admin, "H01 group");

        // The creator's membership shares all history only when the
        // creator row has history_access_from NULL — CreateGroupAsync
        // writes NULL, so a FIRST-TIME member would get created_at.
        // To prove policy C (not the shared-history default), close
        // the creator's NULL boundary by rewriting it to joined_at:
        // the group then does NOT share all history.
        await using (var context = await _factory!.CreateDbContextAsync())
        {
            await context.ConversationMembers
                .Where(cm => cm.ConversationId == groupId &&
                             cm.AccountId == admin)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(cm => cm.HistoryAccessFrom,
                        (DateTimeOffset?)DateTimeOffset.UtcNow));
        }

        // First membership interval: add, then remove (closed).
        Assert.Equal(GroupManagementOutcome.Success,
            await _groups!.AddMemberAsync(groupId, admin, target));
        Assert.Equal(GroupManagementOutcome.Success,
            await _groups.RemoveMemberAsync(groupId, admin, target));

        // Message sent while the target is NOT a member.
        long midGap = await InsertMessageAsync(groupId, admin, "gap message");

        // Re-add: policy C — full history despite no shared history.
        Assert.Equal(GroupManagementOutcome.Success,
            await _groups.AddMemberAsync(groupId, admin, target));

        DateTimeOffset? boundary = await _groups!
            .GetActiveMemberHistoryAccessFromAsync(groupId, target);

        Assert.NotNull(boundary);

        // The boundary must be at or before the gap message's
        // created_at (full history), NOT the re-add time.
        await using var verify = await _factory!.CreateDbContextAsync();
        DateTimeOffset gapCreatedAt = await verify.Messages
            .Where(m => m.Id == midGap)
            .Select(m => m.CreatedAt)
            .SingleAsync();

        Assert.True(boundary!.Value <= gapCreatedAt,
            "Policy C: a re-added member's boundary must cover messages sent while they were not a member.");
    }

    /// <summary>H02: re-added member via invitation approval also
    /// gets the full history boundary.</summary>
    [Fact]
    public async Task H02_ReaddedMemberInvitationApproval_GetsFullHistoryBoundary()
    {
        SkipIfNoDatabase();

        long admin = await CreateAccountAsync("h02admin");
        long target = await CreateAccountAsync("h02target");
        long groupId = await CreateGroupAsync(admin, "H02 group");

        // Group does NOT share all history (creator boundary closed).
        await using (var context = await _factory!.CreateDbContextAsync())
        {
            await context.ConversationMembers
                .Where(cm => cm.ConversationId == groupId &&
                             cm.AccountId == admin)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(cm => cm.HistoryAccessFrom,
                        (DateTimeOffset?)DateTimeOffset.UtcNow));
        }

        // First interval via invitation: invite → respond → approve
        // (shareAllHistory=false), then remove.
        Assert.Equal(GroupInviteStatus.Created,
            await _invitations!.InviteUserAsync(groupId, admin, target));
        long invitationId = await GetLatestInvitationIdAsync(
            groupId, target);
        Assert.Equal(GroupInvitationRespondStatus.Success,
            await _invitations.RespondToInvitationAsync(
                invitationId, target, true));
        Assert.Equal(GroupApprovalStatus.Success,
            await _invitations.ReviewInvitationAsync(
                invitationId, admin, approve: true,
                shareAllHistory: false));

        Assert.Equal(GroupManagementOutcome.Success,
            await _groups!.RemoveMemberAsync(groupId, admin, target));

        // Message sent while the target is NOT a member.
        long midGap = await InsertMessageAsync(groupId, admin, "gap h02");

        // Re-invite → respond → approve with shareAllHistory=false.
        // Policy C must still grant the FULL history boundary.
        Assert.Equal(GroupInviteStatus.Created,
            await _invitations.InviteUserAsync(groupId, admin, target));
        long invitation2 = await GetLatestInvitationIdAsync(
            groupId, target);
        Assert.Equal(GroupInvitationRespondStatus.Success,
            await _invitations.RespondToInvitationAsync(
                invitation2, target, true));
        Assert.Equal(GroupApprovalStatus.Success,
            await _invitations.ReviewInvitationAsync(
                invitation2, admin, approve: true,
                shareAllHistory: false));

        DateTimeOffset? boundary = await _groups!
            .GetActiveMemberHistoryAccessFromAsync(groupId, target);

        Assert.NotNull(boundary);

        await using var verify = await _factory!.CreateDbContextAsync();
        DateTimeOffset gapCreatedAt = await verify.Messages
            .Where(m => m.Id == midGap)
            .Select(m => m.CreatedAt)
            .SingleAsync();

        Assert.True(boundary!.Value <= gapCreatedAt,
            "Policy C: invitation-approval re-add must also cover the gap messages.");
    }

    /// <summary>H03: first-time member keeps M5-T3-D02 semantics —
    /// joined_at boundary when the group does NOT share all
    /// history.</summary>
    [Fact]
    public async Task H03_FirstTimeMember_KeepsJoinedAtBoundary()
    {
        SkipIfNoDatabase();

        long admin = await CreateAccountAsync("h03admin");
        long target = await CreateAccountAsync("h03target");
        long groupId = await CreateGroupAsync(admin, "H03 group");

        // Group does NOT share all history (creator boundary closed).
        await using (var context = await _factory!.CreateDbContextAsync())
        {
            await context.ConversationMembers
                .Where(cm => cm.ConversationId == groupId &&
                             cm.AccountId == admin)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(cm => cm.HistoryAccessFrom,
                        (DateTimeOffset?)DateTimeOffset.UtcNow));
        }

        Assert.Equal(GroupManagementOutcome.Success,
            await _groups!.AddMemberAsync(groupId, admin, target));

        DateTimeOffset? boundary = await _groups
            .GetActiveMemberHistoryAccessFromAsync(groupId, target);

        // The boundary is the new membership's joined_at — strictly
        // after the group's creation instant (same clock, later call)
        // and NOT the group's created_at.
        await using var verify = await _factory!.CreateDbContextAsync();
        DateTimeOffset groupCreatedAt = await verify.Conversations
            .Where(c => c.Id == groupId)
            .Select(c => c.CreatedAt)
            .SingleAsync();

        Assert.NotNull(boundary);
        Assert.True(boundary!.Value > groupCreatedAt,
            "A first-time member in a non-sharing group must NOT get the full-history boundary.");
    }

    /// <summary>H04: while the membership is CLOSED the former member
    /// has NO history access; after re-add the full history (including
    /// pre-leave messages) is returned by GetGroupHistoryAsync.</summary>
    [Fact]
    public async Task H04_InactiveMember_NoHistoryAccess_ReaddSeesFullHistory()
    {
        SkipIfNoDatabase();

        long admin = await CreateAccountAsync("h04admin");
        long target = await CreateAccountAsync("h04target");
        long groupId = await CreateGroupAsync(admin, "H04 group");

        Assert.Equal(GroupManagementOutcome.Success,
            await _groups!.AddMemberAsync(groupId, admin, target));

        long beforeLeave = await InsertMessageAsync(
            groupId, admin, "before leave");

        Assert.Equal(GroupManagementOutcome.Success,
            await _groups.RemoveMemberAsync(groupId, admin, target));

        // INACTIVE: no active membership — boundary null AND role null.
        Assert.Null(await _groups
            .GetActiveMemberHistoryAccessFromAsync(groupId, target));
        Assert.Null(await _groups.GetActiveMemberRoleAsync(
            groupId, target));

        long duringGap = await InsertMessageAsync(
            groupId, admin, "during gap");

        // Re-add: policy C — full history.
        Assert.Equal(GroupManagementOutcome.Success,
            await _groups.AddMemberAsync(groupId, admin, target));

        var page = await _messages!.GetGroupHistoryAsync(
            groupId,
            beforeId: null,
            limit: 50,
            historyAccessFrom: await _groups
                .GetActiveMemberHistoryAccessFromAsync(groupId, target));

        Assert.Contains(page.Page, m => m.Id == beforeLeave);
        Assert.Contains(page.Page, m => m.Id == duringGap);
    }

    // ------------------------------------------------------------------
    // B01-B20: group ban
    // ------------------------------------------------------------------

    /// <summary>B01: ADMIN bans an active MEMBER — Success; the
    /// membership ends and an ACTIVE ban row exists, atomically.</summary>
    [Fact]
    public async Task B01_AdminBansActiveMember_MembershipEndsAndBanActive()
    {
        SkipIfNoDatabase();

        long admin = await CreateAccountAsync("b01admin");
        long target = await CreateAccountAsync("b01target");
        long groupId = await CreateGroupAsync(admin, "B01 group");

        Assert.Equal(GroupManagementOutcome.Success,
            await _groups!.AddMemberAsync(groupId, admin, target));

        Assert.Equal(GroupManagementOutcome.Success,
            await _groups.BanMemberAsync(groupId, admin, target, null));

        // Membership ended.
        Assert.Null(await _groups.GetActiveMemberRoleAsync(
            groupId, target));

        // ACTIVE ban row exists.
        Assert.True(await _groups.IsBannedAsync(groupId, target));

        await using var verify = await _factory!.CreateDbContextAsync();
        var ban = await verify.GroupBans
            .SingleAsync(b => b.ConversationId == groupId &&
                              b.BannedAccountId == target);
        Assert.Null(ban.UnbannedAt);
        Assert.Equal(admin, ban.BannedByAccountId);
    }

    /// <summary>B02: ban with an optional reason persists the trimmed
    /// reason.</summary>
    [Fact]
    public async Task B02_BanWithReason_PersistsTrimmedReason()
    {
        SkipIfNoDatabase();

        long admin = await CreateAccountAsync("b02admin");
        long target = await CreateAccountAsync("b02target");
        long groupId = await CreateGroupAsync(admin, "B02 group");

        Assert.Equal(GroupManagementOutcome.Success,
            await _groups!.BanMemberAsync(
                groupId, admin, target, "  spam  "));

        await using var verify = await _factory!.CreateDbContextAsync();
        var ban = await verify.GroupBans
            .SingleAsync(b => b.ConversationId == groupId &&
                              b.BannedAccountId == target);
        Assert.Equal("spam", ban.Reason);
    }

    /// <summary>B03: ban with a whitespace-only reason persists
    /// NULL.</summary>
    [Fact]
    public async Task B03_BanWithWhitespaceReason_PersistsNull()
    {
        SkipIfNoDatabase();

        long admin = await CreateAccountAsync("b03admin");
        long target = await CreateAccountAsync("b03target");
        long groupId = await CreateGroupAsync(admin, "B03 group");

        Assert.Equal(GroupManagementOutcome.Success,
            await _groups!.BanMemberAsync(
                groupId, admin, target, "   "));

        await using var verify = await _factory!.CreateDbContextAsync();
        var ban = await verify.GroupBans
            .SingleAsync(b => b.ConversationId == groupId &&
                              b.BannedAccountId == target);
        Assert.Null(ban.Reason);
    }

    /// <summary>B04: ban with a reason longer than 500 chars →
    /// InvalidRequest; nothing persisted.</summary>
    [Fact]
    public async Task B04_BanWithOverlongReason_Rejected()
    {
        SkipIfNoDatabase();

        long admin = await CreateAccountAsync("b04admin");
        long target = await CreateAccountAsync("b04target");
        long groupId = await CreateGroupAsync(admin, "B04 group");

        Assert.Equal(GroupManagementOutcome.InvalidRequest,
            await _groups!.BanMemberAsync(
                groupId, admin, target, new string('x', 501)));

        Assert.False(await _groups.IsBannedAsync(groupId, target));
    }

    /// <summary>B05: MEMBER caller → NotAdmin.</summary>
    [Fact]
    public async Task B05_MemberCallerBan_NotAdmin()
    {
        SkipIfNoDatabase();

        long admin = await CreateAccountAsync("b05admin");
        long member = await CreateAccountAsync("b05member");
        long target = await CreateAccountAsync("b05target");
        long groupId = await CreateGroupAsync(admin, "B05 group");

        Assert.Equal(GroupManagementOutcome.Success,
            await _groups!.AddMemberAsync(groupId, admin, member));

        Assert.Equal(GroupManagementOutcome.NotAdmin,
            await _groups.BanMemberAsync(groupId, member, target, null));
        Assert.False(await _groups.IsBannedAsync(groupId, target));
    }

    /// <summary>B06: non-member caller → NotMember.</summary>
    [Fact]
    public async Task B06_NonMemberCallerBan_NotMember()
    {
        SkipIfNoDatabase();

        long admin = await CreateAccountAsync("b06admin");
        long outsider = await CreateAccountAsync("b06outsider");
        long target = await CreateAccountAsync("b06target");
        long groupId = await CreateGroupAsync(admin, "B06 group");

        Assert.Equal(GroupManagementOutcome.NotMember,
            await _groups!.BanMemberAsync(
                groupId, outsider, target, null));
        Assert.False(await _groups.IsBannedAsync(groupId, target));
    }

    /// <summary>B07: unknown target account → TargetNotFound.</summary>
    [Fact]
    public async Task B07_UnknownTarget_TargetNotFound()
    {
        SkipIfNoDatabase();

        long admin = await CreateAccountAsync("b07admin");
        long groupId = await CreateGroupAsync(admin, "B07 group");

        Assert.Equal(GroupManagementOutcome.TargetNotFound,
            await _groups!.BanMemberAsync(groupId, admin, 999_999_999, null));
    }

    /// <summary>B08: self-ban → InvalidRequest.</summary>
    [Fact]
    public async Task B08_SelfBan_InvalidRequest()
    {
        SkipIfNoDatabase();

        long admin = await CreateAccountAsync("b08admin");
        long groupId = await CreateGroupAsync(admin, "B08 group");

        Assert.Equal(GroupManagementOutcome.InvalidRequest,
            await _groups!.BanMemberAsync(groupId, admin, admin, null));
        Assert.False(await _groups.IsBannedAsync(groupId, admin));
    }

    /// <summary>B09: the sole ADMIN can never be banned — a MEMBER
    /// caller (the former ADMIN after a transfer) gets NotAdmin, and
    /// the ADMIN's own self-ban is InvalidRequest (the single-ADMIN
    /// model keeps the group administrable; there is never a second
    /// ADMIN to target).</summary>
    [Fact]
    public async Task B09_AdminCannotBeBanned()
    {
        SkipIfNoDatabase();

        long admin = await CreateAccountAsync("b09admin");
        long successor = await CreateAccountAsync("b09admin2");
        long groupId = await CreateGroupAsync(admin, "B09 group");

        // Make the second account the ADMIN via the atomic transfer —
        // the ONLY path that creates a new ADMIN under the
        // single-ADMIN ownership model (the DB partial unique index
        // UX_conversation_members_single_admin rejects a direct second
        // ADMIN row).
        Assert.Equal(GroupManagementOutcome.Success,
            await _groups!.AddMemberAsync(groupId, admin, successor));
        Assert.Equal(GroupManagementOutcome.Success,
            await _groups.TransferAdminAsync(
                groupId, admin, successor, leaveAfterTransfer: false));

        // The former ADMIN (now MEMBER) cannot ban the current ADMIN.
        Assert.Equal(GroupManagementOutcome.NotAdmin,
            await _groups.BanMemberAsync(
                groupId, admin, successor, null));
        Assert.False(await _groups.IsBannedAsync(groupId, successor));

        // The current ADMIN cannot ban themselves either (self-ban
        // would orphan the group's administration).
        Assert.Equal(GroupManagementOutcome.InvalidRequest,
            await _groups.BanMemberAsync(
                groupId, successor, successor, null));
        Assert.False(await _groups.IsBannedAsync(groupId, successor));
    }

    /// <summary>B10: double ban (already ACTIVE ban) →
    /// InvalidRequest.</summary>
    [Fact]
    public async Task B10_DoubleBan_InvalidRequest()
    {
        SkipIfNoDatabase();

        long admin = await CreateAccountAsync("b10admin");
        long target = await CreateAccountAsync("b10target");
        long groupId = await CreateGroupAsync(admin, "B10 group");

        Assert.Equal(GroupManagementOutcome.Success,
            await _groups!.BanMemberAsync(groupId, admin, target, null));

        Assert.Equal(GroupManagementOutcome.InvalidRequest,
            await _groups.BanMemberAsync(groupId, admin, target, null));

        await using var verify = await _factory!.CreateDbContextAsync();
        int banCount = await verify.GroupBans
            .CountAsync(b => b.ConversationId == groupId &&
                             b.BannedAccountId == target);
        Assert.Equal(1, banCount);
    }

    /// <summary>B11: PRIVATE conversation → GroupNotFound.</summary>
    [Fact]
    public async Task B11_PrivateConversation_GroupNotFound()
    {
        SkipIfNoDatabase();

        long userA = await CreateAccountAsync("b11a");
        long userB = await CreateAccountAsync("b11b");

        // Create a PRIVATE conversation directly (canonical pair).
        await using (var context = await _factory!.CreateDbContextAsync())
        {
            var conversation = new ConversationEntity
            {
                Type = "PRIVATE",
                CreatedByAccountId = userA,
                CreatedAt = DateTimeOffset.UtcNow
            };
            context.Conversations.Add(conversation);
            context.Entry(conversation).Property("UserLowId").CurrentValue =
                Math.Min(userA, userB);
            context.Entry(conversation).Property("UserHighId").CurrentValue =
                Math.Max(userA, userB);
            await context.SaveChangesAsync();
            _conversationIds.Add(conversation.Id);
        }

        long privateId = _conversationIds[^1];

        Assert.Equal(GroupManagementOutcome.GroupNotFound,
            await _groups!.BanMemberAsync(privateId, userA, userB, null));
    }

    /// <summary>B12: nonexistent conversation → GroupNotFound.</summary>
    [Fact]
    public async Task B12_NonexistentConversation_GroupNotFound()
    {
        SkipIfNoDatabase();

        long admin = await CreateAccountAsync("b12admin");
        long target = await CreateAccountAsync("b12target");

        Assert.Equal(GroupManagementOutcome.GroupNotFound,
            await _groups!.BanMemberAsync(999_999_999, admin, target, null));
    }

    /// <summary>B13: banned user cannot be re-added while the ban is
    /// active (AddMemberAsync → InvalidRequest).</summary>
    [Fact]
    public async Task B13_BannedUserCannotBeReAdded()
    {
        SkipIfNoDatabase();

        long admin = await CreateAccountAsync("b13admin");
        long target = await CreateAccountAsync("b13target");
        long groupId = await CreateGroupAsync(admin, "B13 group");

        Assert.Equal(GroupManagementOutcome.Success,
            await _groups!.AddMemberAsync(groupId, admin, target));
        Assert.Equal(GroupManagementOutcome.Success,
            await _groups.BanMemberAsync(groupId, admin, target, null));

        Assert.Equal(GroupManagementOutcome.InvalidRequest,
            await _groups.AddMemberAsync(groupId, admin, target));
        Assert.Null(await _groups.GetActiveMemberRoleAsync(
            groupId, target));
    }

    /// <summary>B14: banned user cannot re-join via invitation
    /// approval (ReviewInvitationAsync → InvalidState).</summary>
    [Fact]
    public async Task B14_BannedUserCannotRejoinViaInvitation()
    {
        SkipIfNoDatabase();

        long admin = await CreateAccountAsync("b14admin");
        long target = await CreateAccountAsync("b14target");
        long groupId = await CreateGroupAsync(admin, "B14 group");

        Assert.Equal(GroupManagementOutcome.Success,
            await _groups!.AddMemberAsync(groupId, admin, target));
        Assert.Equal(GroupManagementOutcome.Success,
            await _groups.BanMemberAsync(groupId, admin, target, null));

        Assert.Equal(GroupInviteStatus.Created,
            await _invitations!.InviteUserAsync(groupId, admin, target));
        long invitationId = await GetLatestInvitationIdAsync(
            groupId, target);
        Assert.Equal(GroupInvitationRespondStatus.Success,
            await _invitations.RespondToInvitationAsync(
                invitationId, target, true));

        Assert.Equal(GroupApprovalStatus.InvalidState,
            await _invitations.ReviewInvitationAsync(
                invitationId, admin, approve: true,
                shareAllHistory: false));

        Assert.Null(await _groups.GetActiveMemberRoleAsync(
            groupId, target));
    }

    /// <summary>B15: banned user cannot send messages — the
    /// membership ended atomically with the ban (SaveGroupMessageAsync
    /// → NotMember).</summary>
    [Fact]
    public async Task B15_BannedUserCannotSend()
    {
        SkipIfNoDatabase();

        long admin = await CreateAccountAsync("b15admin");
        long target = await CreateAccountAsync("b15target");
        long groupId = await CreateGroupAsync(admin, "B15 group");

        Assert.Equal(GroupManagementOutcome.Success,
            await _groups!.AddMemberAsync(groupId, admin, target));
        Assert.Equal(GroupManagementOutcome.Success,
            await _groups.BanMemberAsync(groupId, admin, target, null));

        var saved = await _messages!.SaveGroupMessageAsync(
            groupId, target, Guid.NewGuid(), "hello from banned");

        Assert.Equal(GroupSendAuthorizationStatus.NotMember,
            saved.Status);
    }

    /// <summary>B16: banned user cannot read history — no active
    /// membership (boundary null, role null).</summary>
    [Fact]
    public async Task B16_BannedUserCannotReadHistory()
    {
        SkipIfNoDatabase();

        long admin = await CreateAccountAsync("b16admin");
        long target = await CreateAccountAsync("b16target");
        long groupId = await CreateGroupAsync(admin, "B16 group");

        Assert.Equal(GroupManagementOutcome.Success,
            await _groups!.AddMemberAsync(groupId, admin, target));
        Assert.Equal(GroupManagementOutcome.Success,
            await _groups.BanMemberAsync(groupId, admin, target, null));

        Assert.Null(await _groups
            .GetActiveMemberHistoryAccessFromAsync(groupId, target));
        Assert.Null(await _groups.GetActiveMemberRoleAsync(
            groupId, target));
    }

    /// <summary>B17: banned user cannot download attachments —
    /// IsBannedAsync returns true (drives the authorization
    /// rejection in AttachmentAuthorizationService).</summary>
    [Fact]
    public async Task B17_BannedUserAttachmentAuthorizationRejected()
    {
        SkipIfNoDatabase();

        long admin = await CreateAccountAsync("b17admin");
        long target = await CreateAccountAsync("b17target");
        long groupId = await CreateGroupAsync(admin, "B17 group");

        Assert.Equal(GroupManagementOutcome.Success,
            await _groups!.AddMemberAsync(groupId, admin, target));
        Assert.Equal(GroupManagementOutcome.Success,
            await _groups.BanMemberAsync(groupId, admin, target, null));

        Assert.True(await _groups.IsBannedAsync(groupId, target));
        Assert.False(await _groups.IsBannedAsync(groupId, admin));
    }

    /// <summary>B18: unban by ADMIN → Success; the ban row is
    /// preserved with unbanned_at/unbanned_by set; no ACTIVE ban
    /// remains.</summary>
    [Fact]
    public async Task B18_UnbanByAdmin_PreservesHistoryRow()
    {
        SkipIfNoDatabase();

        long admin = await CreateAccountAsync("b18admin");
        long target = await CreateAccountAsync("b18target");
        long groupId = await CreateGroupAsync(admin, "B18 group");

        Assert.Equal(GroupManagementOutcome.Success,
            await _groups!.BanMemberAsync(groupId, admin, target, null));

        Assert.Equal(GroupManagementOutcome.Success,
            await _groups.UnbanMemberAsync(groupId, admin, target));

        Assert.False(await _groups.IsBannedAsync(groupId, target));

        await using var verify = await _factory!.CreateDbContextAsync();
        var ban = await verify.GroupBans
            .SingleAsync(b => b.ConversationId == groupId &&
                              b.BannedAccountId == target);
        Assert.NotNull(ban.UnbannedAt);
        Assert.Equal(admin, ban.UnbannedByAccountId);
    }

    /// <summary>B19: unban by MEMBER → NotAdmin; unban of a
    /// not-banned user → InvalidRequest.</summary>
    [Fact]
    public async Task B19_UnbanAuthorizationAndNotBanned()
    {
        SkipIfNoDatabase();

        long admin = await CreateAccountAsync("b19admin");
        long member = await CreateAccountAsync("b19member");
        long target = await CreateAccountAsync("b19target");
        long groupId = await CreateGroupAsync(admin, "B19 group");

        Assert.Equal(GroupManagementOutcome.Success,
            await _groups!.AddMemberAsync(groupId, admin, member));

        // MEMBER caller → NotAdmin.
        Assert.Equal(GroupManagementOutcome.NotAdmin,
            await _groups.UnbanMemberAsync(groupId, member, target));

        // ADMIN unbans a user who was never banned → InvalidRequest.
        Assert.Equal(GroupManagementOutcome.InvalidRequest,
            await _groups.UnbanMemberAsync(groupId, admin, target));
    }

    /// <summary>B20: after unban the user CAN be re-added
    /// (AddMemberAsync → Success) and ListBansAsync returns only
    /// ACTIVE bans with public data.</summary>
    [Fact]
    public async Task B20_AfterUnban_ReaddAllowedAndListBansActiveOnly()
    {
        SkipIfNoDatabase();

        long admin = await CreateAccountAsync("b20admin");
        long target = await CreateAccountAsync("b20target");
        long other = await CreateAccountAsync("b20other");
        long groupId = await CreateGroupAsync(admin, "B20 group");

        // Ban target (with a reason) and keep other as an ACTIVE
        // member (never banned).
        Assert.Equal(GroupManagementOutcome.Success,
            await _groups!.BanMemberAsync(
                groupId, admin, target, "spam"));

        var bans = await _groups.ListBansAsync(groupId, admin);
        Assert.NotNull(bans);
        Assert.Single(bans!);
        Assert.Equal(target, await ResolveAccountIdAsync(
            bans![0].Username));
        Assert.Equal("spam", bans[0].Reason);

        // Unban → re-add succeeds.
        Assert.Equal(GroupManagementOutcome.Success,
            await _groups.UnbanMemberAsync(groupId, admin, target));
        Assert.Equal(GroupManagementOutcome.Success,
            await _groups.AddMemberAsync(groupId, admin, target));

        // ListBansAsync now returns only ACTIVE bans — the lifted
        // ban row is history, not an ACTIVE ban.
        var activeBans = await _groups.ListBansAsync(groupId, admin);
        Assert.NotNull(activeBans);
        Assert.Empty(activeBans!);
    }

    private async Task<long> ResolveAccountIdAsync(string username)
    {
        await using var context = await _factory!.CreateDbContextAsync();
        return await context.Accounts
            .Where(a => a.Username == username)
            .Select(a => a.Id)
            .SingleAsync();
    }

    /// <summary>Reads the newest group_join_requests row id for the
    /// (conversation, target) pair — the invitation just created by
    /// InviteUserAsync.</summary>
    private async Task<long> GetLatestInvitationIdAsync(
        long conversationId, long targetId)
    {
        await using var context = await _factory!.CreateDbContextAsync();
        return await context.GroupJoinRequests
            .Where(g => g.ConversationId == conversationId &&
                        g.TargetUserId == targetId)
            .OrderByDescending(g => g.Id)
            .Select(g => g.Id)
            .FirstAsync();
    }

    private sealed class BanTestSkipException : Exception
    {
        public BanTestSkipException(string reason) : base(reason) { }
    }

    private sealed class BanTestDbContextFactoryStub
        : IDbContextFactory<ChatDbContext>
    {
        private readonly string _cs;
        public BanTestDbContextFactoryStub(string cs) => _cs = cs;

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
