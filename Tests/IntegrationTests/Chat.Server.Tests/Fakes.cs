using Chat.Protocol;
using Chat.Server;
using Chat.Server.Core;
using Chat.Server.Core.Auth;
using Chat.Server.Handlers;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Chat.Server.Tests;

/// <summary>
/// In-memory fakes for the repository interfaces. No PostgreSQL, no
/// connection strings, no network I/O — handlers are tested in isolation.
/// </summary>
internal sealed class FakeAccountRepository : IAccountRepository
{
    public Func<string, string, bool>? OnRegister { get; set; }

    public AccountRecord? ExistingAccount { get; set; }

    public int RegisterCallCount { get; private set; }

    public Task<bool> RegisterAsync(
        string username, string password, PasswordHasher hasher,
        CancellationToken cancellationToken = default)
    {
        RegisterCallCount++;
        return Task.FromResult(
            OnRegister?.Invoke(username, password) ?? true);
    }

    public Task<AccountRecord?> FindByUsernameAsync(
        string username, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(ExistingAccount);
    }
}

internal sealed class FakeMessageRepository : IMessageRepository
{
    public SavedMessage? SavedResult { get; set; }

    public List<SavedMessage> HistoryResult { get; set; } = new();

    /// <summary>HasMore returned by GetHistoryAsync (M4-T5.2 contract).</summary>
    public bool HistoryHasMore { get; set; }

    public bool ThrowOnSave { get; set; }

    public bool ThrowOnGetHistory { get; set; }

    public List<(string Username, string Text)> SavedCalls { get; } = new();

    public List<(long? BeforeId, int Limit)> HistoryCalls { get; } = new();

    public Task<SavedMessage?> SaveAsync(
        string username, string text, CancellationToken cancellationToken = default)
    {
        if (ThrowOnSave)
            throw new Npgsql.NpgsqlException();

        SavedCalls.Add((username, text));
        return Task.FromResult(SavedResult);
    }

    public Task<GlobalHistoryPage> GetHistoryAsync(
        long? beforeId, int limit, CancellationToken cancellationToken = default)
    {
        if (ThrowOnGetHistory)
            throw new Npgsql.NpgsqlException();

        HistoryCalls.Add((beforeId, limit));
        return Task.FromResult(new GlobalHistoryPage(HistoryResult, HistoryHasMore));
    }

    // ------------------------------------------------------------------
    // M4-T5: conversation-scoped (private) messaging
    // ------------------------------------------------------------------

    /// <summary>Result returned by the next SavePrivateAsync call.</summary>
    public SavedPrivateMessage? SavedPrivateResult { get; set; }

    /// <summary>Rows returned by GetPrivateHistoryAsync.</summary>
    public List<PrivateMessageRow> PrivateHistoryResult { get; set; } = new();

    /// <summary>HasMore returned by GetPrivateHistoryAsync.</summary>
    public bool PrivateHistoryHasMore { get; set; }

    /// <summary>When true, SavePrivateAsync throws (storage failure).</summary>
    public bool ThrowOnSavePrivate { get; set; }

    /// <summary>When true, GetPrivateHistoryAsync throws (storage failure).</summary>
    public bool ThrowOnGetPrivateHistory { get; set; }

    public List<(long ConversationId, long SenderAccountId, Guid OperationId, string Text)>
        SavedPrivateCalls { get; } = new();

    public List<(long ConversationId, long? BeforeId, int Limit)> PrivateHistoryCalls { get; } = new();

    public Task<SavedPrivateMessage?> SavePrivateAsync(
        long conversationId,
        long senderAccountId,
        Guid operationId,
        string text,
        CancellationToken cancellationToken = default)
    {
        if (ThrowOnSavePrivate)
            throw new Npgsql.NpgsqlException();

        SavedPrivateCalls.Add((conversationId, senderAccountId, operationId, text));
        return Task.FromResult(SavedPrivateResult);
    }

    // ------------------------------------------------------------------
    // M6 final security correction: block-consistent PRIVATE TEXT persist
    // ------------------------------------------------------------------

    /// <summary>Outcome returned by the next SavePrivateTextAsync
    /// call. When null, a default outcome is derived from
    /// SavedPrivateResult (or a ConversationNotFound outcome when that
    /// is also null) so existing M4-T5 handler tests keep their
    /// meaning.</summary>
    public PrivateSendAuthorization? SavedPrivateTextResult { get; set; }

    /// <summary>When true, SavePrivateTextAsync throws (storage
    /// failure).</summary>
    public bool ThrowOnSavePrivateText { get; set; }

    public List<(long ConversationId, long SenderAccountId, Guid OperationId, string Text)>
        SavedPrivateTextCalls { get; } = new();

    public Task<PrivateSendAuthorization> SavePrivateTextAsync(
        long conversationId,
        long senderAccountId,
        Guid operationId,
        string text,
        CancellationToken cancellationToken = default)
    {
        if (ThrowOnSavePrivateText)
            throw new Npgsql.NpgsqlException();

        SavedPrivateTextCalls.Add((conversationId, senderAccountId, operationId, text));

        if (SavedPrivateTextResult is not null)
            return Task.FromResult(SavedPrivateTextResult);

        if (SavedPrivateResult is not null)
        {
            var m = SavedPrivateResult;
            var status = m.IsConflict
                ? PrivateSendAuthorizationStatus.OperationConflict
                : m.WasDuplicate
                    ? PrivateSendAuthorizationStatus.Duplicate
                    : PrivateSendAuthorizationStatus.Saved;
            return Task.FromResult(new PrivateSendAuthorization(status, m));
        }

        return Task.FromResult(new PrivateSendAuthorization(
            PrivateSendAuthorizationStatus.ConversationNotFound, null));
    }

    public Task<PrivateHistoryPage> GetPrivateHistoryAsync(
        long conversationId, long? beforeId, int limit,
        long? afterMessageId = null,
        long? viewerAccountId = null,
        CancellationToken cancellationToken = default)
    {
        if (ThrowOnGetPrivateHistory)
            throw new Npgsql.NpgsqlException();

        PrivateHistoryCalls.Add((conversationId, beforeId, limit));
        return Task.FromResult(new PrivateHistoryPage(PrivateHistoryResult, PrivateHistoryHasMore));
    }

    // ------------------------------------------------------------------
    // M5-T5: group history
    // ------------------------------------------------------------------

    /// <summary>Rows returned by GetGroupHistoryAsync.</summary>
    public List<PrivateMessageRow> GroupHistoryResult { get; set; } = new();

    /// <summary>HasMore returned by GetGroupHistoryAsync.</summary>
    public bool GroupHistoryHasMore { get; set; }

    /// <summary>When true, GetGroupHistoryAsync throws (storage failure).</summary>
    public bool ThrowOnGetGroupHistory { get; set; }

    public List<(long ConversationId, long? BeforeId, int Limit, DateTimeOffset? Boundary)>
        GroupHistoryCalls { get; } = new();

    public Task<GroupHistoryPage> GetGroupHistoryAsync(
        long conversationId, long? beforeId, int limit,
        DateTimeOffset? historyAccessFrom,
        long? afterMessageId = null,
        long? viewerAccountId = null,
        CancellationToken cancellationToken = default)
    {
        if (ThrowOnGetGroupHistory)
            throw new Npgsql.NpgsqlException();

        GroupHistoryCalls.Add((conversationId, beforeId, limit, historyAccessFrom));
        return Task.FromResult(new GroupHistoryPage(GroupHistoryResult, GroupHistoryHasMore));
    }

    // ------------------------------------------------------------------
    // M5-T6: S4 authorized group send
    // ------------------------------------------------------------------

    /// <summary>Result returned by the next SaveGroupMessageAsync
    /// call. When null, a default Saved outcome is built from
    /// SavedPrivateResult (or a NotMember outcome when that is also
    /// null) so existing M5-T4 tests keep their meaning.</summary>
    public GroupSendAuthorization? SavedGroupResult { get; set; }

    /// <summary>When true, SaveGroupMessageAsync throws (storage
    /// failure).</summary>
    public bool ThrowOnSaveGroup { get; set; }

    public List<(long ConversationId, long SenderAccountId, Guid OperationId, string Text)>
        SavedGroupCalls { get; } = new();

    public Task<GroupSendAuthorization> SaveGroupMessageAsync(
        long conversationId,
        long senderAccountId,
        Guid operationId,
        string text,
        CancellationToken cancellationToken = default)
    {
        if (ThrowOnSaveGroup)
            throw new Npgsql.NpgsqlException();

        SavedGroupCalls.Add((conversationId, senderAccountId, operationId, text));

        if (SavedGroupResult is not null)
            return Task.FromResult(SavedGroupResult);

        if (SavedPrivateResult is not null)
        {
            var m = SavedPrivateResult;
            var status = m.IsConflict
                ? GroupSendAuthorizationStatus.OperationConflict
                : m.WasDuplicate
                    ? GroupSendAuthorizationStatus.Duplicate
                    : GroupSendAuthorizationStatus.Saved;
            return Task.FromResult(new GroupSendAuthorization(status, m));
        }

        return Task.FromResult(new GroupSendAuthorization(
            GroupSendAuthorizationStatus.NotMember, null));
    }

    // ------------------------------------------------------------------
    // GROUP SYSTEM NOTIFICATIONS: durable group event records
    // ------------------------------------------------------------------

    /// <summary>Result returned by the next SaveGroupSystemMessageAsync
    /// call. When null, a default Saved outcome is built from
    /// SavedGroupSystemResult (or a Failed outcome when that is also
    /// null) so tests that do not care about persistence keep their
    /// meaning.</summary>
    public GroupSendAuthorization? SavedGroupSystemResult { get; set; }

    /// <summary>When true, SaveGroupSystemMessageAsync throws (storage
    /// failure).</summary>
    public bool ThrowOnSaveGroupSystem { get; set; }

    public List<(long ConversationId, long SenderAccountId, Guid OperationId, string Text)>
        SavedGroupSystemCalls { get; } = new();

    public Task<GroupSendAuthorization> SaveGroupSystemMessageAsync(
        long conversationId,
        long senderAccountId,
        Guid operationId,
        string text,
        CancellationToken cancellationToken = default)
    {
        if (ThrowOnSaveGroupSystem)
            throw new Npgsql.NpgsqlException();

        SavedGroupSystemCalls.Add((conversationId, senderAccountId, operationId, text));

        if (SavedGroupSystemResult is not null)
            return Task.FromResult(SavedGroupSystemResult);

        // Default: a Saved outcome with a synthetic id so the
        // publisher's groups.received push path is exercised.
        return Task.FromResult(new GroupSendAuthorization(
            GroupSendAuthorizationStatus.Saved,
            new SavedPrivateMessage(
                Id: 990001,
                ConversationId: conversationId,
                SenderAccountId: senderAccountId,
                Text: text,
                CreatedAt: DateTimeOffset.UtcNow,
                WasDuplicate: false)));
    }

    // ------------------------------------------------------------------
    // M6-T2d-2: atomic attachment message + metadata persistence
    // ------------------------------------------------------------------

    /// <summary>Result returned by the next SaveAttachmentMessageAsync
    /// call. When null, a default Saved outcome is built from
    /// SavedPrivateResult (or a NotMember outcome when that is also
    /// null) so existing tests keep their meaning.</summary>
    public AttachmentSendAuthorization? SavedAttachmentResult { get; set; }

    /// <summary>When true, SaveAttachmentMessageAsync throws (storage
    /// failure).</summary>
    public bool ThrowOnSaveAttachment { get; set; }

    public List<(long ConversationId, long SenderAccountId, Guid OperationId,
        bool IsGroup, string OriginalFileName, string StorageName)>
        SavedAttachmentCalls { get; } = new();

    public Task<AttachmentSendAuthorization> SaveAttachmentMessageAsync(
        long conversationId,
        long senderAccountId,
        Guid operationId,
        bool isGroupConversation,
        string originalFileName,
        string storageName,
        string contentType,
        long sizeBytes,
        string? sha256,
        CancellationToken cancellationToken = default)
    {
        if (ThrowOnSaveAttachment)
            throw new Npgsql.NpgsqlException();

        SavedAttachmentCalls.Add((conversationId, senderAccountId,
            operationId, isGroupConversation, originalFileName, storageName));

        if (SavedAttachmentResult is not null)
            return Task.FromResult(SavedAttachmentResult);

        if (SavedPrivateResult is not null)
        {
            var m = SavedPrivateResult;
            var status = m.IsConflict
                ? AttachmentSendAuthorizationStatus.OperationConflict
                : m.WasDuplicate
                    ? AttachmentSendAuthorizationStatus.Duplicate
                    : AttachmentSendAuthorizationStatus.Saved;
            return Task.FromResult(new AttachmentSendAuthorization(
                status,
                new SavedAttachmentMessage(
                    m.Id,
                    m.ConversationId,
                    m.SenderAccountId,
                    originalFileName,
                    m.CreatedAt,
                    m.WasDuplicate,
                    m.IsConflict)));
        }

        return Task.FromResult(new AttachmentSendAuthorization(
            AttachmentSendAuthorizationStatus.NotMember, null));
    }

    /// <summary>Storage names returned by
    /// GetReferencedAttachmentStorageNamesAsync.</summary>
    public List<string> ReferencedStorageNames { get; set; } = new();

    /// <summary>When true, GetReferencedAttachmentStorageNamesAsync
    /// throws (database unavailable — fail closed).</summary>
    public bool ThrowOnGetReferencedNames { get; set; }

    public Task<IReadOnlyList<string>> GetReferencedAttachmentStorageNamesAsync(
        CancellationToken cancellationToken = default)
    {
        if (ThrowOnGetReferencedNames)
            throw new Npgsql.NpgsqlException();

        IReadOnlyList<string> result = ReferencedStorageNames;
        return Task.FromResult(result);
    }

    // ------------------------------------------------------------------
    // M6-T3 (NOTI-04): read cursors & unread counts simulation
    // ------------------------------------------------------------------

    /// <summary>Outcome returned by MarkConversationReadAsync.</summary>
    public MarkReadStatus MarkReadOutcome { get; set; } =
        MarkReadStatus.Success;

    /// <summary>Unread counts returned by GetUnreadCountAsync, keyed
    /// by conversation id. A missing key returns 0.</summary>
    public Dictionary<long, long> UnreadCounts { get; } = new();

    /// <summary>When true, GetUnreadCountAsync reports "no active
    /// membership" (null).</summary>
    public bool NoMembershipForUnread { get; set; }

    public Task<MarkReadStatus> MarkConversationReadAsync(
        long conversationId,
        long accountId,
        long messageId,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(MarkReadOutcome);
    }

    public Task<long?> GetUnreadCountAsync(
        long conversationId,
        long accountId,
        CancellationToken cancellationToken = default)
    {
        if (NoMembershipForUnread)
            return Task.FromResult<long?>(null);

        long count = UnreadCounts.TryGetValue(conversationId, out long value)
            ? value
            : 0;

        return Task.FromResult<long?>(count);
    }

    // ------------------------------------------------------------------
    // M7-01: message reactions simulation
    // ------------------------------------------------------------------

    /// <summary>Outcome returned by SetReactionAsync.</summary>
    public ReactionSetStatus ReactionOutcome { get; set; } =
        ReactionSetStatus.Success;

    /// <summary>When true, SetReactionAsync throws (storage failure —
    /// handlers map this to "unavailable").</summary>
    public bool ThrowOnSetReaction { get; set; }

    /// <summary>Recorded SetReactionAsync calls: (conversationId,
    /// messageId, accountId, emoji, isGroup).</summary>
    public List<(long ConversationId, long MessageId, long AccountId,
        string? Emoji, bool IsGroup)> SetReactionCalls { get; } = new();

    /// <summary>Reaction summaries returned by
    /// GetReactionSummariesAsync, keyed by message id. When
    /// ViewerSummaries contains an entry for the requesting viewer,
    /// that per-viewer summary wins (the real repository resolves the
    /// viewer's own emoji per account).</summary>
    public Dictionary<long, ReactionSummary> ReactionSummaries { get; } = new();

    /// <summary>Per-viewer reaction summaries, keyed by
    /// (viewerAccountId, messageId) — mirrors the real repository's
    /// per-viewer own-emoji resolution.</summary>
    public Dictionary<(long ViewerId, long MessageId), ReactionSummary> ViewerSummaries { get; } = new();

    /// <summary>When true, GetReactionSummariesAsync throws (the
    /// history handlers must degrade to no summaries, never fail the
    /// page).</summary>
    public bool ThrowOnGetReactionSummaries { get; set; }

    /// <summary>Message ids passed to GetReactionSummariesAsync (the
    /// batched-per-page assertion).</summary>
    public List<IReadOnlyList<long>> ReactionSummaryCalls { get; } = new();

    public Task<ReactionSetStatus> SetReactionAsync(
        long conversationId,
        long messageId,
        long accountId,
        string? emoji,
        bool isGroup,
        CancellationToken cancellationToken = default)
    {
        if (ThrowOnSetReaction)
            throw new Npgsql.NpgsqlException();

        SetReactionCalls.Add((conversationId, messageId, accountId, emoji, isGroup));
        return Task.FromResult(ReactionOutcome);
    }

    public Task<Dictionary<long, ReactionSummary>> GetReactionSummariesAsync(
        IReadOnlyList<long> messageIds,
        long viewerAccountId,
        CancellationToken cancellationToken = default)
    {
        if (ThrowOnGetReactionSummaries)
            throw new Npgsql.NpgsqlException();

        ReactionSummaryCalls.Add(messageIds);

        var result = new Dictionary<long, ReactionSummary>();

        foreach (long id in messageIds)
        {
            if (ViewerSummaries.TryGetValue((viewerAccountId, id), out var viewerSummary))
                result[id] = viewerSummary;
            else if (ReactionSummaries.TryGetValue(id, out var summary))
                result[id] = summary;
        }

        return Task.FromResult(result);
    }

    // ------------------------------------------------------------------
    // M7-02: message deletion simulation (stubs for interface members)
    // ------------------------------------------------------------------

    /// <summary>Outcome returned by DeleteMessagesAsync.</summary>
    public MessageDeletionOutcome DeletionOutcome { get; set; } =
        new(MessageDeletionStatus.Success, Array.Empty<long>());

    /// <summary>Recorded DeleteMessagesAsync calls: (conversationId,
    /// messageIds, accountId, forEveryone, isGroup).</summary>
    public List<(long ConversationId, IReadOnlyList<long> MessageIds,
        long AccountId, bool ForEveryone, bool IsGroup)> DeleteCalls { get; } = new();

    public Task<MessageDeletionOutcome> DeleteMessagesAsync(
        long conversationId,
        IReadOnlyList<long> messageIds,
        long accountId,
        bool forEveryone,
        bool isGroup,
        CancellationToken cancellationToken = default)
    {
        DeleteCalls.Add((conversationId, messageIds, accountId, forEveryone, isGroup));
        return Task.FromResult(DeletionOutcome);
    }

    /// <summary>Message ids reported as hidden (per-user) or recalled
    /// for the viewer — returned by
    /// GetHiddenOrRecalledMessageIdsAsync.</summary>
    public HashSet<long> HiddenOrRecalledIds { get; } = new();

    public Task<HashSet<long>> GetHiddenOrRecalledMessageIdsAsync(
        IReadOnlyList<long> messageIds,
        long viewerAccountId,
        CancellationToken cancellationToken = default)
    {
        var result = new HashSet<long>();
        foreach (long id in messageIds)
        {
            if (HiddenOrRecalledIds.Contains(id))
                result.Add(id);
        }

        return Task.FromResult(result);
    }
}
