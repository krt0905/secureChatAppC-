using Chat.Server.Core;
using Chat.Server.Core.Auth;
using Chat.Server.Core.Files;
using Chat.Server.Core.Friends;
using Chat.Server.Core.Groups;
using Chat.Server.FileTransfer;
using Chat.Server.Infrastructure;
using Chat.Server;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Chat.Server.Tests;

/// <summary>
/// M6-T2d-4 (Phase C) — real PostgreSQL lifecycle tests
/// (securechat_test) for the attachment feature end to end at the
/// persistence/authorization layer:
///
/// - PRIVATE lifecycle: persist → scope resolution → download
///   authorization for the other participant (Allowed + storage
///   name) and for a third party (NotMember).
/// - GROUP lifecycle: creator persists; a member approved with
///   share_all_history=false can download only messages created at
///   or after their membership boundary; share_all_history=true
///   grants the earlier message.
/// - Block revocation: after BlockUserAsync commits, both upload and
///   download authorization return Blocked (fresh-state recheck).
/// - Soft-deleted message: download authorization returns
///   AttachmentNotFound (no storage-name leak).
/// - SHA-256 consistency: the persisted digest round-trips exactly.
/// - Idempotent retry inside the lifecycle: Duplicate returns the
///   SAME message id and the download path still resolves it.
///
/// Skipped when CHATAPP_TEST_DB is not set. Synthetic data only;
/// FK-safe cleanup scoped to this instance's ids. No filesystem
/// storage is touched — storage names are synthetic valid-format
/// names; the transport-level missing-file behavior is covered by
/// AttachmentDownloadLoopbackTests (Phase B).
/// </summary>
public sealed class AttachmentLifecycleTests : IAsyncLifetime
{
    private const string EnvVar = "CHATAPP_TEST_DB";

    private readonly string? _connectionString =
        Environment.GetEnvironmentVariable(EnvVar);

    private AttachmentLifecycleDbContextFactoryStub? _factory;
    private EfMessageRepository? _messages;
    private EfConversationRepository? _conversations;
    private EfGroupRepository? _groups;
    private EfFriendRepository? _friends;
    private EfAccountRepository? _accounts;
    private AttachmentAuthorizationService? _authorization;

    private readonly string _tag = $"m6lc{Guid.NewGuid():N}"[..8];
    private readonly List<long> _accountIds = [];
    private readonly List<long> _conversationIds = [];

    public Task InitializeAsync()
    {
        if (_connectionString is not null)
        {
            _factory = new AttachmentLifecycleDbContextFactoryStub(_connectionString);
            _conversations = new EfConversationRepository(_factory);
            _groups = new EfGroupRepository(_factory, new GroupDeliveryCoordinator());
            _friends = new EfFriendRepository(_factory);
            // M6-T3 Phase C: the message repository gets the block
            // probe so the PRIVATE persist transaction re-checks the
            // bidirectional block state (block-vs-commit closure).
            _messages = new EfMessageRepository(
                _factory, _friends.IsBlockedAsync);
            _accounts = new EfAccountRepository(_factory);
            _authorization = new AttachmentAuthorizationService(
                _conversations,
                _groups,
                _friends,
                _accounts,
                NullLogger<AttachmentAuthorizationService>.Instance);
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
        await context.Accounts
            .Where(a => accountIds.Contains(a.Id))
            .ExecuteDeleteAsync();
    }

    private void SkipIfNoDatabase()
    {
        if (_connectionString is null)
            throw new AttachmentLifecycleSkipException(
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

    /// <summary>
    /// Creates a GROUP with <paramref name="creatorId"/> as ADMIN and,
    /// when requested, invites + approves <paramref name="memberId"/>
    /// as MEMBER with the given history-sharing choice.
    /// </summary>
    private async Task<long> CreateGroupWithMemberAsync(
        long creatorId,
        long memberId,
        bool shareAllHistory)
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

    private static SavedAttachmentMessage Persist(
        AttachmentSendAuthorization result)
    {
        Assert.True(result.IsOk, $"Persist failed: {result.Status}");
        return result.Message!;
    }

    // ------------------------------------------------------------------
    // PRIVATE lifecycle
    // ------------------------------------------------------------------

    [Fact]
    public async Task PrivateLifecycle_PersistScopeAuthorizeDownload()
    {
        SkipIfNoDatabase();
        long sender = await CreateAccountAsync("ps");
        long receiver = await CreateAccountAsync("pr");
        long outsider = await CreateAccountAsync("po");
        long conversation = await CreatePrivateConversationAsync(sender, receiver);

        string storageName = $"{_tag.Replace("-", "")}aaaaaaaaaaaaaaaaaaaa.pdf";
        storageName = new string('a', 32 - _tag.Length) + _tag.Replace("-", "") + ".pdf";
        storageName = storageName.Length > 36
            ? new string('a', 32) + ".pdf"
            : storageName;

        var saved = Persist(await _messages!.SaveAttachmentMessageAsync(
            conversation, sender, Guid.NewGuid(), isGroupConversation: false,
            "report.pdf", storageName, "application/pdf", 4096, TestSha256));

        Assert.False(saved.WasDuplicate);

        // Scope resolution: server-side, includes the storage name and
        // the canonical PRIVATE pair ids.
        AttachmentMessageScope? scope = await _conversations!
            .FindAttachmentMessageScopeAsync(saved.Id);
        Assert.NotNull(scope);
        Assert.Equal(conversation, scope.ConversationId);
        Assert.Equal(ConversationTypes.Private, scope.ConversationType);
        Assert.Equal(storageName, scope.StorageName);
        Assert.Equal(Math.Min(sender, receiver), scope.UserLowId);
        Assert.Equal(Math.Max(sender, receiver), scope.UserHighId);

        // The other participant is authorized and receives the
        // server-side storage name.
        string receiverUsername = (await _accounts!.FindByUsernameAsync(
            $"{_tag}_pr"))!.Username;
        var (receiverStatus, receiverStorage) = await _authorization!
            .AuthorizeDownloadAsync(receiverUsername, saved.Id);
        Assert.Equal(AttachmentAuthorizationStatus.Allowed, receiverStatus);
        Assert.Equal(storageName, receiverStorage);

        // A third party is NOT authorized and receives no storage name.
        string outsiderUsername = (await _accounts.FindByUsernameAsync(
            $"{_tag}_po"))!.Username;
        var (outsiderStatus, outsiderStorage) = await _authorization
            .AuthorizeDownloadAsync(outsiderUsername, saved.Id);
        Assert.Equal(AttachmentAuthorizationStatus.NotMember, outsiderStatus);
        Assert.Null(outsiderStorage);

        // The sender is authorized too (download own attachment).
        string senderUsername = (await _accounts.FindByUsernameAsync(
            $"{_tag}_ps"))!.Username;
        var (senderStatus, _) = await _authorization
            .AuthorizeDownloadAsync(senderUsername, saved.Id);
        Assert.Equal(AttachmentAuthorizationStatus.Allowed, senderStatus);
    }

    [Fact]
    public async Task PrivateLifecycle_IdempotentRetry_SameMessageId_StillDownloadable()
    {
        SkipIfNoDatabase();
        long sender = await CreateAccountAsync("rs");
        long receiver = await CreateAccountAsync("rr");
        long conversation = await CreatePrivateConversationAsync(sender, receiver);

        Guid operationId = Guid.NewGuid();
        string storageName = new string('b', 32) + ".pdf";

        var first = Persist(await _messages!.SaveAttachmentMessageAsync(
            conversation, sender, operationId, isGroupConversation: false,
            "doc.pdf", storageName, "application/pdf", 1024, TestSha256));

        var retry = await _messages.SaveAttachmentMessageAsync(
            conversation, sender, operationId, isGroupConversation: false,
            "doc.pdf", new string('c', 32) + ".pdf",
            "application/pdf", 1024, TestSha256);

        Assert.Equal(AttachmentSendAuthorizationStatus.Duplicate, retry.Status);
        Assert.Equal(first.Id, retry.Message!.Id);

        // The download path resolves the ORIGINAL row's storage name.
        AttachmentMessageScope? scope = await _conversations!
            .FindAttachmentMessageScopeAsync(first.Id);
        Assert.NotNull(scope);
        Assert.Equal(storageName, scope.StorageName);
    }

    [Fact]
    public async Task PrivateLifecycle_Sha256RoundTrips()
    {
        SkipIfNoDatabase();
        long sender = await CreateAccountAsync("hs");
        long receiver = await CreateAccountAsync("hr");
        long conversation = await CreatePrivateConversationAsync(sender, receiver);

        string storageName = new string('d', 32) + ".pdf";

        var saved = Persist(await _messages!.SaveAttachmentMessageAsync(
            conversation, sender, Guid.NewGuid(), isGroupConversation: false,
            "hash.pdf", storageName, "application/pdf", 2048, TestSha256));

        await using var context = await _factory!.CreateDbContextAsync();
        string? persistedSha = await context.Attachments
            .Where(a => a.MessageId == saved.Id)
            .Select(a => a.Sha256)
            .SingleAsync();

        Assert.Equal(TestSha256, persistedSha);
    }

    // ------------------------------------------------------------------
    // GROUP lifecycle + history boundary
    // ------------------------------------------------------------------

    [Fact]
    public async Task GroupLifecycle_MemberBoundary_NoSharedHistory_OldMessageDenied()
    {
        SkipIfNoDatabase();
        long creator = await CreateAccountAsync("gc");
        long member = await CreateAccountAsync("gm");

        // 1. Creator creates the group and persists an attachment
        //    BEFORE the member is approved.
        var (createStatus, group) = await _groups!.CreateGroupAsync(
            creator, $"{_tag}grp");
        Assert.Equal(GroupCreationStatus.Created, createStatus);
        _conversationIds.Add(group!.ConversationId);

        string storageName = new string('e', 32) + ".pdf";
        var saved = Persist(await _messages!.SaveAttachmentMessageAsync(
            group.ConversationId, creator, Guid.NewGuid(),
            isGroupConversation: true,
            "old.pdf", storageName, "application/pdf", 512, TestSha256));

        // 2. NOW invite + approve the member WITHOUT shared history:
        //    their boundary is the approval time, which is AFTER the
        //    message's created_at.
        var inviteStatus = await _groups.InviteUserAsync(
            group.ConversationId, creator, member);
        Assert.Equal(GroupInviteStatus.Created, inviteStatus);

        var incoming = await _groups.ListIncomingInvitationsAsync(member);
        var invitation = Assert.Single(incoming,
            i => i.ConversationId == group.ConversationId);

        Assert.Equal(GroupInvitationRespondStatus.Success,
            await _groups.RespondToInvitationAsync(
                invitation.InvitationId, member, accept: true));

        Assert.Equal(GroupApprovalStatus.Success,
            await _groups.ReviewInvitationAsync(
                invitation.InvitationId, creator,
                approve: true, shareAllHistory: false));

        // 3. The member's boundary is their joined_at (> message time),
        //    so the EARLIER message is not authorized.
        string memberUsername = (await _accounts!.FindByUsernameAsync(
            $"{_tag}_gm"))!.Username;
        var (memberStatus, memberStorage) = await _authorization!
            .AuthorizeDownloadAsync(memberUsername, saved.Id);
        Assert.Equal(AttachmentAuthorizationStatus.NotMember, memberStatus);
        Assert.Null(memberStorage);

        // 4. The creator (full history) is authorized.
        string creatorUsername = (await _accounts.FindByUsernameAsync(
            $"{_tag}_gc"))!.Username;
        var (creatorStatus, creatorStorage) = await _authorization
            .AuthorizeDownloadAsync(creatorUsername, saved.Id);
        Assert.Equal(AttachmentAuthorizationStatus.Allowed, creatorStatus);
        Assert.Equal(storageName, creatorStorage);
    }

    [Fact]
    public async Task GroupLifecycle_SharedHistory_OldMessageAllowed()
    {
        SkipIfNoDatabase();
        long creator = await CreateAccountAsync("sc");
        long member = await CreateAccountAsync("sm");

        long conversation = await CreateGroupWithMemberAsync(
            creator, member, shareAllHistory: true);

        string storageName = new string('f', 32) + ".pdf";
        var saved = Persist(await _messages!.SaveAttachmentMessageAsync(
            conversation, creator, Guid.NewGuid(), isGroupConversation: true,
            "shared.pdf", storageName, "application/pdf", 512, TestSha256));

        string memberUsername = (await _accounts!.FindByUsernameAsync(
            $"{_tag}_sm"))!.Username;
        var (status, resolvedStorage) = await _authorization!
            .AuthorizeDownloadAsync(memberUsername, saved.Id);
        Assert.Equal(AttachmentAuthorizationStatus.Allowed, status);
        Assert.Equal(storageName, resolvedStorage);
    }

    [Fact]
    public async Task GroupLifecycle_NewMessageAfterJoin_MemberAllowed()
    {
        SkipIfNoDatabase();
        long creator = await CreateAccountAsync("nc");
        long member = await CreateAccountAsync("nm");

        long conversation = await CreateGroupWithMemberAsync(
            creator, member, shareAllHistory: false);

        // Message created AFTER the member's approval → at/after the
        // boundary → authorized even without shared history.
        await Task.Delay(20);

        string storageName = new string('9', 32) + ".pdf";
        var saved = Persist(await _messages!.SaveAttachmentMessageAsync(
            conversation, creator, Guid.NewGuid(), isGroupConversation: true,
            "new.pdf", storageName, "application/pdf", 512, TestSha256));

        string memberUsername = (await _accounts!.FindByUsernameAsync(
            $"{_tag}_nm"))!.Username;
        var (status, resolvedStorage) = await _authorization!
            .AuthorizeDownloadAsync(memberUsername, saved.Id);
        Assert.Equal(AttachmentAuthorizationStatus.Allowed, status);
        Assert.Equal(storageName, resolvedStorage);
    }

    // ------------------------------------------------------------------
    // Block revocation (fresh-state recheck)
    // ------------------------------------------------------------------

    [Fact]
    public async Task PrivateLifecycle_BlockCommitted_UploadAndDownloadBlocked()
    {
        SkipIfNoDatabase();
        long sender = await CreateAccountAsync("bs");
        long receiver = await CreateAccountAsync("br");
        long conversation = await CreatePrivateConversationAsync(sender, receiver);

        string storageName = new string('7', 32) + ".pdf";
        var saved = Persist(await _messages!.SaveAttachmentMessageAsync(
            conversation, sender, Guid.NewGuid(), isGroupConversation: false,
            "blocked.pdf", storageName, "application/pdf", 256, TestSha256));

        string senderUsername = (await _accounts!.FindByUsernameAsync(
            $"{_tag}_bs"))!.Username;
        string receiverUsername = (await _accounts.FindByUsernameAsync(
            $"{_tag}_br"))!.Username;

        // Before the block: both directions allowed.
        Assert.Equal(AttachmentAuthorizationStatus.Allowed,
            (await _authorization!.AuthorizeDownloadAsync(
                receiverUsername, saved.Id)).Status);

        // Receiver blocks the sender (directional; the policy check is
        // bidirectional in the authorization service).
        Assert.Equal(BlockUserStatus.Created,
            await _friends!.BlockUserAsync(receiver, sender));

        // Download: fresh state now denies BOTH participants.
        var (receiverStatus, _) = await _authorization
            .AuthorizeDownloadAsync(receiverUsername, saved.Id);
        Assert.Equal(AttachmentAuthorizationStatus.Blocked, receiverStatus);

        var (senderStatus, _) = await _authorization
            .AuthorizeDownloadAsync(senderUsername, saved.Id);
        Assert.Equal(AttachmentAuthorizationStatus.Blocked, senderStatus);

        // Upload: the transfer-start recheck denies too.
        Assert.Equal(AttachmentAuthorizationStatus.Blocked,
            await _authorization.AuthorizeUploadAsync(
                senderUsername, conversation));
    }

    // ------------------------------------------------------------------
    // M6-T3 Phase C: block-vs-commit race closure
    // ------------------------------------------------------------------

    [Fact]
    public async Task BlockCommittedBeforePersist_PrivateAttachment_IsRejected()
    {
        SkipIfNoDatabase();
        long sender = await CreateAccountAsync("rcs");
        long receiver = await CreateAccountAsync("rcr");
        long conversation = await CreatePrivateConversationAsync(sender, receiver);

        // The block commits BEFORE the persist attempt.
        Assert.Equal(BlockUserStatus.Created,
            await _friends!.BlockUserAsync(receiver, sender));

        string storageName = new string('8', 32) + ".pdf";
        var result = await _messages!.SaveAttachmentMessageAsync(
            conversation, sender, Guid.NewGuid(), isGroupConversation: false,
            "raced.pdf", storageName, "application/pdf", 256, TestSha256);

        // The in-transaction block re-check catches the committed
        // block — nothing is written.
        Assert.Equal(AttachmentSendAuthorizationStatus.Blocked, result.Status);
        Assert.Null(result.Message);
    }

    [Fact]
    public async Task BlockCommittedBeforePersist_ReverseDirection_IsRejected()
    {
        SkipIfNoDatabase();
        long sender = await CreateAccountAsync("rds");
        long receiver = await CreateAccountAsync("rdr");
        long conversation = await CreatePrivateConversationAsync(sender, receiver);

        // The SENDER blocks the receiver — the bidirectional policy
        // still prevents the sender from sending.
        Assert.Equal(BlockUserStatus.Created,
            await _friends!.BlockUserAsync(sender, receiver));

        string storageName = new string('9', 32) + ".pdf";
        var result = await _messages!.SaveAttachmentMessageAsync(
            conversation, sender, Guid.NewGuid(), isGroupConversation: false,
            "raced2.pdf", storageName, "application/pdf", 256, TestSha256);

        Assert.Equal(AttachmentSendAuthorizationStatus.Blocked, result.Status);
    }

    [Fact]
    public async Task NoBlock_PrivateAttachment_StillSucceeds()
    {
        SkipIfNoDatabase();
        long sender = await CreateAccountAsync("nbs");
        long receiver = await CreateAccountAsync("nbr");
        long conversation = await CreatePrivateConversationAsync(sender, receiver);

        string storageName = new string('a', 32) + ".pdf";
        var result = await _messages!.SaveAttachmentMessageAsync(
            conversation, sender, Guid.NewGuid(), isGroupConversation: false,
            "clean.pdf", storageName, "application/pdf", 256, TestSha256);

        // No block anywhere — the persist succeeds (no false positive
        // from the new re-check).
        Assert.Equal(AttachmentSendAuthorizationStatus.Saved, result.Status);
        Assert.NotNull(result.Message);
    }

    [Fact]
    public async Task BlockAfterPersistCommit_MessageStays()
    {
        SkipIfNoDatabase();
        long sender = await CreateAccountAsync("abs");
        long receiver = await CreateAccountAsync("abr");
        long conversation = await CreatePrivateConversationAsync(sender, receiver);

        string storageName = new string('b', 32) + ".pdf";
        var saved = Persist(await _messages!.SaveAttachmentMessageAsync(
            conversation, sender, Guid.NewGuid(), isGroupConversation: false,
            "before.pdf", storageName, "application/pdf", 256, TestSha256));

        // The block commits AFTER the persist committed — the persist
        // was authorized at its linearization point; the message row
        // stays (history is not rewritten by a later block).
        Assert.Equal(BlockUserStatus.Created,
            await _friends!.BlockUserAsync(receiver, sender));

        await using var context = await _factory!.CreateDbContextAsync();
        bool stillThere = await context.Messages
            .AnyAsync(m => m.Id == saved.Id && m.DeletedAt == null);
        Assert.True(stillThere);
    }

    [Fact]
    public async Task ConcurrentBlockAndPersist_ExactlyOneLinearization()
    {
        SkipIfNoDatabase();
        long sender = await CreateAccountAsync("ccs");
        long receiver = await CreateAccountAsync("ccr");
        long conversation = await CreatePrivateConversationAsync(sender, receiver);

        string storageName = new string('c', 32) + ".pdf";

        // Fire the persist and the block concurrently. The FOR
        // UPDATE/FOR SHARE lock pair on the conversation row
        // serializes them: either the persist commits first (Saved)
        // or the block commits first (Blocked) — never a persisted
        // message AND a "Blocked" outcome, and never a deadlock.
        Task<AttachmentSendAuthorization> persistTask =
            _messages!.SaveAttachmentMessageAsync(
                conversation, sender, Guid.NewGuid(), isGroupConversation: false,
                "concurrent.pdf", storageName, "application/pdf", 256,
                TestSha256);
        Task<BlockUserStatus> blockTask =
            _friends!.BlockUserAsync(receiver, sender);

        await Task.WhenAll(persistTask, blockTask);

        AttachmentSendAuthorization persist = persistTask.Result;
        Assert.Equal(BlockUserStatus.Created, blockTask.Result);

        if (persist.Status == AttachmentSendAuthorizationStatus.Saved)
        {
            // Persist won the race — the row exists.
            await using var context = await _factory!.CreateDbContextAsync();
            bool exists = await context.Messages
                .AnyAsync(m => m.Id == persist.Message!.Id);
            Assert.True(exists);
        }
        else
        {
            // Block won the race — nothing was written.
            Assert.Equal(AttachmentSendAuthorizationStatus.Blocked,
                persist.Status);
            Assert.Null(persist.Message);
        }
    }

    [Fact]
    public async Task GroupAttachment_UnaffectedByBlockRecheck()
    {
        SkipIfNoDatabase();
        long creator = await CreateAccountAsync("gbc");
        long member = await CreateAccountAsync("gbm");
        long conversation = await CreateGroupWithMemberAsync(
            creator, member, shareAllHistory: false);

        // A block between two GROUP members must NOT affect the
        // group attachment path (the re-check is PRIVATE-only).
        Assert.Equal(BlockUserStatus.Created,
            await _friends!.BlockUserAsync(creator, member));

        string storageName = new string('d', 32) + ".pdf";
        var result = await _messages!.SaveAttachmentMessageAsync(
            conversation, member, Guid.NewGuid(), isGroupConversation: true,
            "group.pdf", storageName, "application/pdf", 256, TestSha256);

        Assert.Equal(AttachmentSendAuthorizationStatus.Saved, result.Status);
    }

    [Fact]
    public async Task RetryAfterBlock_WithSameOperationId_IsConflictNotBlocked()
    {
        SkipIfNoDatabase();
        long sender = await CreateAccountAsync("rbs");
        long receiver = await CreateAccountAsync("rbr");
        long conversation = await CreatePrivateConversationAsync(sender, receiver);

        Guid operationId = Guid.NewGuid();
        string storageName = new string('e', 32) + ".pdf";

        // First persist succeeds (pre-block authorization).
        var first = Persist(await _messages!.SaveAttachmentMessageAsync(
            conversation, sender, operationId, isGroupConversation: false,
            "retry.pdf", storageName, "application/pdf", 256, TestSha256));

        // The block commits.
        Assert.Equal(BlockUserStatus.Created,
            await _friends!.BlockUserAsync(receiver, sender));

        // A retry with the SAME operationId hits the idempotency fast
        // path BEFORE the block re-check — the original authorization
        // wins (Duplicate), never Blocked.
        var retry = await _messages.SaveAttachmentMessageAsync(
            conversation, sender, operationId, isGroupConversation: false,
            "retry.pdf", storageName, "application/pdf", 256, TestSha256);

        Assert.Equal(AttachmentSendAuthorizationStatus.Duplicate, retry.Status);
        Assert.Equal(first.Id, retry.Message!.Id);
    }

    // ------------------------------------------------------------------
    // Soft delete
    // ------------------------------------------------------------------

    [Fact]
    public async Task PrivateLifecycle_SoftDeletedMessage_AttachmentNotFound()
    {
        SkipIfNoDatabase();
        long sender = await CreateAccountAsync("ds");
        long receiver = await CreateAccountAsync("dr");
        long conversation = await CreatePrivateConversationAsync(sender, receiver);

        string storageName = new string('6', 32) + ".pdf";
        var saved = Persist(await _messages!.SaveAttachmentMessageAsync(
            conversation, sender, Guid.NewGuid(), isGroupConversation: false,
            "gone.pdf", storageName, "application/pdf", 256, TestSha256));

        await using (var context = await _factory!.CreateDbContextAsync())
        {
            await context.Messages
                .Where(m => m.Id == saved.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(
                    m => m.DeletedAt, DateTimeOffset.UtcNow));
        }

        string receiverUsername = (await _accounts!.FindByUsernameAsync(
            $"{_tag}_dr"))!.Username;
        var (status, storage) = await _authorization!
            .AuthorizeDownloadAsync(receiverUsername, saved.Id);

        Assert.Equal(AttachmentAuthorizationStatus.AttachmentNotFound, status);
        Assert.Null(storage);
    }

    // ------------------------------------------------------------------
    // Statics + infrastructure
    // ------------------------------------------------------------------

    private const string TestSha256 =
        "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc";

    private sealed class AttachmentLifecycleSkipException : Exception
    {
        public AttachmentLifecycleSkipException(string reason) : base(reason) { }
    }

    private sealed class AttachmentLifecycleDbContextFactoryStub
        : IDbContextFactory<ChatDbContext>
    {
        private readonly string _cs;
        public AttachmentLifecycleDbContextFactoryStub(string cs) => _cs = cs;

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
