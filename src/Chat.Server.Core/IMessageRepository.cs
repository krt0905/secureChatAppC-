namespace Chat.Server.Core;

/// <summary>
/// Message persistence contract used by the chat and history handlers.
/// Implemented by the Npgsql <c>MessageRepository</c> (Chat.Server) today;
/// the EF Core implementation (M2, Chat.Server.Infrastructure) replaces it
/// without touching callers.
/// </summary>
public interface IMessageRepository
{
    Task<SavedMessage?> SaveAsync(
        string username,
        string text,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns one page of GLOBAL chat history (conversation_id IS NULL)
    /// using keyset pagination (id &lt; <paramref name="beforeId"/>, newest
    /// first, limit clamped to 1..50), ordered oldest → newest within
    /// the page. Private (conversation-scoped) rows are NEVER returned
    /// by this method.
    /// </summary>
    /// <remarks>
    /// <see cref="GlobalHistoryPage.HasMore"/> is computed with the
    /// limit+1 probe (M4-T5.2): the repository fetches limit+1 rows and
    /// reports HasMore=true only when an extra row exists, so an
    /// exactly-full final page is NOT misreported as having more
    /// history — the same convention as
    /// <see cref="GetPrivateHistoryAsync"/>.
    /// </remarks>
    Task<GlobalHistoryPage> GetHistoryAsync(
        long? beforeId,
        int limit,
        CancellationToken cancellationToken = default);

    // ------------------------------------------------------------------
    // M4-T5: conversation-scoped (private) messaging
    // ------------------------------------------------------------------

    /// <summary>
    /// Persists a TEXT message inside an existing conversation
    /// (M4-T5, P0 MSG-01). Idempotent on
    /// (<paramref name="senderAccountId"/>, <paramref name="operationId"/>):
    /// when a row with the same pair already exists (unique index
    /// UX_messages_sender_operation) the ORIGINAL row is returned with
    /// <see cref="SavedPrivateMessage.WasDuplicate"/> = true and nothing
    /// is written — a client retry never duplicates a message.
    /// Returns null when the sender account does not exist.
    /// </summary>
    Task<SavedPrivateMessage?> SavePrivateAsync(
        long conversationId,
        long senderAccountId,
        Guid operationId,
        string text,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Persists a PRIVATE TEXT message with block/commit authorization
    /// consistency (M6 final security correction): the FOR SHARE lock
    /// on the live PRIVATE conversation row, the idempotency probe and
    /// the bidirectional block re-check happen in ONE transaction.
    /// COMMIT is the authorization linearization point — a concurrent
    /// block (FOR UPDATE on the same row in
    /// <c>EfFriendRepository.BlockUserAsync</c>) blocks until the send
    /// commits, and a block that committed first makes the in-transaction
    /// block re-check fail.
    ///
    /// Idempotency is preserved: a retry with the same
    /// (<paramref name="senderAccountId"/>, <paramref name="operationId"/>)
    /// returns the ORIGINAL row with
    /// <see cref="SavedPrivateMessage.WasDuplicate"/> = true and the
    /// block re-check is SKIPPED on that path — a pre-block authorized
    /// message stays ACKable after a block (idempotency of the original
    /// authorization wins). Reusing the operationId for a DIFFERENT
    /// message still yields
    /// <see cref="SavedPrivateMessage.IsConflict"/> = true.
    /// </summary>
    Task<PrivateSendAuthorization> SavePrivateTextAsync(
        long conversationId,
        long senderAccountId,
        Guid operationId,
        string text,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns one page of a conversation's message history using
    /// keyset pagination (id &lt; <paramref name="beforeId"/>, newest
    /// first, limit clamped to 1..50), ordered oldest → newest within
    /// the page — the same convention as <see cref="GetHistoryAsync"/>.
    /// Soft-deleted rows are excluded. Authorization (active
    /// membership) is the handler's responsibility.
    /// </summary>
    /// <param name="afterMessageId">Round 7.4: the CALLER's per-user
    /// history deletion boundary — only messages with Id &gt; this
    /// value are returned (enforced IN the database query, never by
    /// client-side filtering). Null = no boundary (legacy rows or a
    /// caller who never deleted the history).</param>
    /// <remarks>
    /// <see cref="PrivateHistoryPage.HasMore"/> is computed with the
    /// limit+1 probe: the repository fetches limit+1 rows and reports
    /// HasMore=true only when an extra row exists, so an exactly-full
    /// final page is NOT misreported as having more history.
    /// </remarks>
    Task<PrivateHistoryPage> GetPrivateHistoryAsync(
        long conversationId,
        long? beforeId,
        int limit,
        long? afterMessageId = null,
        long? viewerAccountId = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns one page of a GROUP conversation's message history
    /// (M5-T5) using keyset pagination (id &lt; <paramref name="beforeId"/>,
    /// newest first, limit clamped to 1..50), ordered oldest → newest
    /// within the page. Only messages with created_at &gt;=
    /// <paramref name="historyAccessFrom"/> are returned (the
    /// authorized boundary — enforced IN the database query, never by
    /// client-side filtering); null grants full history. Soft-deleted
    /// rows are excluded. Authorization (active membership) is the
    /// handler's responsibility.
    /// </summary>
    /// <param name="afterMessageId">Round 7.4: the CALLER's per-user
    /// history deletion boundary — only messages with Id &gt; this
    /// value are returned (enforced IN the database query). Null = no
    /// boundary. Applied in addition to (not instead of)
    /// <paramref name="historyAccessFrom"/>.</param>
    /// <remarks>
    /// <see cref="GroupHistoryPage.HasMore"/> is computed with the
    /// limit+1 probe (same convention as
    /// <see cref="GetPrivateHistoryAsync"/>): the repository fetches
    /// limit+1 rows and reports HasMore=true only when an extra row
    /// exists, so an exactly-full final page is NOT misreported as
    /// having more history.
    /// </remarks>
    Task<GroupHistoryPage> GetGroupHistoryAsync(
        long conversationId,
        long? beforeId,
        int limit,
        DateTimeOffset? historyAccessFrom,
        long? afterMessageId = null,
        long? viewerAccountId = null,
        CancellationToken cancellationToken = default);

    // ------------------------------------------------------------------
    // M5-T6: S4 — authorized group message send
    // ------------------------------------------------------------------

    /// <summary>
    /// Persists a GROUP text message with S4 send authorization
    /// (M5-T6, approved decision): the FOR SHARE lock on the
    /// conversation row, the ACTIVE-membership validation and the
    /// idempotent persist happen in ONE transaction. COMMIT is the
    /// authorization linearization point — a concurrent revocation
    /// (FOR UPDATE on the same row) blocks until the send commits,
    /// and a revocation that committed first makes the membership
    /// check fail.
    ///
    /// Idempotency is preserved: a retry with the same
    /// (<paramref name="senderAccountId"/>, <paramref name="operationId"/>)
    /// returns the ORIGINAL row with
    /// <see cref="SavedPrivateMessage.WasDuplicate"/> = true and the
    /// membership check is SKIPPED on that path — a pre-revocation
    /// authorized message stays ACKable after revocation (idempotency
    /// of the original authorization wins). Reusing the operationId
    /// for a DIFFERENT message still yields
    /// <see cref="SavedPrivateMessage.IsConflict"/> = true.
    /// </summary>
    Task<GroupSendAuthorization> SaveGroupMessageAsync(
        long conversationId,
        long senderAccountId,
        Guid operationId,
        string text,
        CancellationToken cancellationToken = default);

    // ------------------------------------------------------------------
    // GROUP SYSTEM NOTIFICATIONS: durable group event records
    // ------------------------------------------------------------------

    /// <summary>
    /// Persists a durable SYSTEM message in a live GROUP conversation
    /// (GROUP SYSTEM NOTIFICATIONS). The row is a server-generated
    /// group event record (member added/removed/left, admin
    /// transferred) that becomes part of the group history — members
    /// see it after reconnecting, unlike the ephemeral groups.event
    /// push.
    ///
    /// Transaction shape mirrors <see cref="SaveGroupMessageAsync"/>:
    /// a FOR SHARE lock on the live GROUP row (type = 'GROUP',
    /// deleted_at IS NULL) serializes against a concurrent
    /// revocation/delete; the row is inserted with
    /// MessageType = "SYSTEM" and committed in ONE transaction.
    ///
    /// NO membership check: the caller (a management handler) has
    /// already committed the membership change and only calls this on
    /// the Success outcome — the actor was an active member at the
    /// commit point. The actor's account id is stored as
    /// sender_account_id (the column is NOT NULL); the formatted
    /// Vietnamese text is stored as content (display names only —
    /// login usernames are never user-visible text, RULE 15).
    ///
    /// Idempotency: the caller derives a deterministic operationId
    /// from the event identity; a retry with the same
    /// (senderAccountId, operationId) returns the ORIGINAL row with
    /// <see cref="SavedPrivateMessage.WasDuplicate"/> = true and
    /// never writes a second row.
    /// </summary>
    Task<GroupSendAuthorization> SaveGroupSystemMessageAsync(
        long conversationId,
        long senderAccountId,
        Guid operationId,
        string text,
        CancellationToken cancellationToken = default);

    // ------------------------------------------------------------------
    // M6-T2d-2: atomic attachment message + metadata persistence
    // ------------------------------------------------------------------

    /// <summary>
    /// Persists an ATTACHMENT message together with its attachment
    /// metadata row in ONE transaction (M6-T2d-2). The file content has
    /// already been streamed to storage and promoted by the caller —
    /// this method only commits the metadata.
    ///
    /// Authorization semantics mirror the S4 group send (approved
    /// decision): for GROUP conversations the FOR SHARE lock on the
    /// conversation row, the ACTIVE-membership validation and the
    /// idempotent persist run in ONE transaction and COMMIT is the
    /// linearization point. For PRIVATE conversations the same
    /// transaction shape verifies the conversation is a live PRIVATE
    /// row and the sender is an active participant (the bidirectional
    /// block check remains the transfer server's final-authorization
    /// responsibility immediately before this call).
    ///
    /// Idempotency on (senderAccountId, operationId) is preserved: a
    /// retry returns the ORIGINAL row with WasDuplicate = true and
    /// skips the membership check. Reusing the operationId for a
    /// DIFFERENT message (different conversation, filename or stored
    /// attachment identity) yields IsConflict = true.
    /// </summary>
    Task<AttachmentSendAuthorization> SaveAttachmentMessageAsync(
        long conversationId,
        long senderAccountId,
        Guid operationId,
        bool isGroupConversation,
        string originalFileName,
        string storageName,
        string contentType,
        long sizeBytes,
        string? sha256,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the storage names of ALL attachment metadata rows
    /// currently committed in the database (M6 review finding 2).
    /// Used by the STARTUP-ONLY orphan reconciliation to distinguish
    /// promoted files that are referenced by committed metadata
    /// (must be PRESERVED) from promoted files without metadata
    /// (compensation failures / crash windows — safe to delete after
    /// a conservative age threshold). The set can be large; callers
    /// should treat it as read-once.
    /// Throws when the database is unavailable — the caller must FAIL
    /// CLOSED (delete nothing).
    /// </summary>
    Task<IReadOnlyList<string>> GetReferencedAttachmentStorageNamesAsync(
        CancellationToken cancellationToken = default);

    // ------------------------------------------------------------------
    // M6-T3 (NOTI-04): read cursors & unread counts
    // ------------------------------------------------------------------

    /// <summary>
    /// Advances the caller's read cursor for one conversation
    /// (M6-T3, NOTI-04, SDD-017). The caller must be an ACTIVE member
    /// (left_at IS NULL) — otherwise nothing is written and
    /// <see cref="MarkReadStatus.NotMember"/> is returned.
    ///
    /// Monotonic guarantee: the cursor NEVER regresses — the update
    /// only applies when the new id is greater than the stored one
    /// (or the stored one is NULL). Concurrent mark-read requests are
    /// safe: the monotonic condition is evaluated atomically in the
    /// UPDATE statement, so the highest id always wins regardless of
    /// arrival order.
    /// </summary>
    Task<MarkReadStatus> MarkConversationReadAsync(
        long conversationId,
        long accountId,
        long messageId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the caller's unread message count for one conversation
    /// (M6-T3, NOTI-04, SDD-017): authorized messages AFTER the
    /// caller's read cursor, EXCLUDING the caller's own messages and
    /// soft-deleted rows. For GROUP conversations the ACTIVE
    /// membership's history_access_from boundary is applied (messages
    /// predating the boundary are never counted). Returns null when
    /// the caller has no ACTIVE membership (non-member/former member
    /// — the handler maps this to a generic error, no enumeration).
    /// </summary>
    Task<long?> GetUnreadCountAsync(
        long conversationId,
        long accountId,
        CancellationToken cancellationToken = default);

    // ------------------------------------------------------------------
    // M7-01: message reactions
    // ------------------------------------------------------------------

    /// <summary>
    /// Sets, replaces or removes the caller's ONE reaction on a message
    /// (M7-01, approved decision: one emoji per user per message).
    /// EXPLICIT desired-state semantics — never a toggle:
    /// - <paramref name="emoji"/> non-empty: insert the reaction, or
    ///   atomically replace the caller's previous emoji (a concurrent
    ///   duplicate insert from two sessions of the same account cannot
    ///   create a second row — the composite PK (message_id, user_id)
    ///   plus the upsert guarantee at most one row);
    /// - <paramref name="emoji"/> null/empty: delete the caller's
    ///   reaction row (a no-op when none exists — idempotent).
    ///
    /// Authorization is enforced INSIDE the transaction: the caller
    /// must be an ACTIVE member of a live conversation, the message
    /// must be live (not soft-deleted), must belong to that
    /// conversation, must not be a SYSTEM row, and must be within the
    /// caller's visible range (per-user hide boundary for PRIVATE and
    /// GROUP; the GROUP membership's history_access_from boundary).
    /// COMMIT is the authorization linearization point.
    /// </summary>
    /// <param name="conversationId">The conversation that owns the
    /// message (the client-supplied pairing is verified — a message id
    /// from another conversation is rejected).</param>
    /// <param name="messageId">The target message.</param>
    /// <param name="accountId">The caller's account id (resolved from
    /// the authenticated identity by the handler).</param>
    /// <param name="emoji">The desired emoji, or null/empty to
    /// remove.</param>
    /// <param name="isGroup">True for GROUP conversations (selects the
    /// history_access_from boundary check), false for PRIVATE.</param>
    Task<ReactionSetStatus> SetReactionAsync(
        long conversationId,
        long messageId,
        long accountId,
        string? emoji,
        bool isGroup,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the reaction summaries for a BATCH of messages (M7-01):
    /// one query for the whole history page — never per message.
    /// <paramref name="viewerAccountId"/> selects which viewer's own
    /// reaction to include per message (the summary counts themselves
    /// are shared and viewer-independent). Only emojis with count &gt; 0
    /// are returned, in the canonical picker order
    /// (👍 ❤️ 😂 😮 😢 😡); messages without reactions are absent from
    /// the result.
    /// </summary>
    Task<Dictionary<long, ReactionSummary>> GetReactionSummariesAsync(
        IReadOnlyList<long> messageIds,
        long viewerAccountId,
        CancellationToken cancellationToken = default);

    // ------------------------------------------------------------------
    // M7-02: message deletion (delete for me / delete for everyone)
    // ------------------------------------------------------------------

    /// <summary>
    /// Applies a BATCH deletion (M7-02) atomically — the whole batch
    /// is validated and written in ONE transaction; any failure rolls
    /// back everything (no partial deletion).
    ///
    /// Mode "for_me": inserts one <c>message_deletions</c> row per
    /// (message, caller) pair — per-user hiding. The shared message,
    /// its reactions and its attachments stay untouched for every
    /// other viewer. Already-hidden targets are a no-op (idempotent
    /// retry).
    ///
    /// Mode "for_everyone": sets <c>recalled_at</c> on every target —
    /// recall. EVERY target must have been sent by
    /// <paramref name="accountId"/> (mixed-owner batches are rejected
    /// with <see cref="MessageDeletionStatus.Forbidden"/> — never
    /// downgraded). Already-recalled targets are a no-op (idempotent
    /// retry, no duplicate events).
    ///
    /// Authorization is enforced INSIDE the transaction for EVERY
    /// target: the caller must be an ACTIVE member of the live
    /// conversation, every message must be live (not soft-deleted),
    /// must belong to that conversation, must not be a SYSTEM row,
    /// and must be within the caller's visible range (per-user hide
    /// boundary + GROUP history_access_from). COMMIT is the
    /// authorization linearization point.
    /// </summary>
    /// <param name="conversationId">The conversation that owns every
    /// target (client-supplied pairing is verified per message).</param>
    /// <param name="messageIds">Target ids; the caller deduplicates
    /// before this call.</param>
    /// <param name="accountId">The caller's account id (resolved from
    /// the authenticated identity by the handler).</param>
    /// <param name="forEveryone">True = recall; false = per-user
    /// hide.</param>
    /// <param name="isGroup">True for GROUP conversations (selects the
    /// history_access_from boundary check), false for PRIVATE.</param>
    /// <returns>The deduplicated ids actually applied (already-applied
    /// targets are included — retries are idempotent).</returns>
    Task<MessageDeletionOutcome> DeleteMessagesAsync(
        long conversationId,
        IReadOnlyList<long> messageIds,
        long accountId,
        bool forEveryone,
        bool isGroup,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the ids from <paramref name="messageIds"/> that the
    /// given viewer must NOT see as live content (M7-02): ids hidden
    /// per-user for <paramref name="viewerAccountId"/> (a
    /// <c>message_deletions</c> row exists) or recalled
    /// (<c>recalled_at</c> set). Used by history handlers to filter
    /// and transform a page in one batched query — never N+1.
    /// </summary>
    Task<HashSet<long>> GetHiddenOrRecalledMessageIdsAsync(
        IReadOnlyList<long> messageIds,
        long viewerAccountId,
        CancellationToken cancellationToken = default);
}

/// <summary>Outcome of a batch message deletion (M7-02). Generic
/// codes only — the handler maps them without disclosing why a
/// target is inaccessible.</summary>
public enum MessageDeletionStatus
{
    /// <summary>The whole batch was applied (or was already applied —
    /// idempotent retry).</summary>
    Success,

    /// <summary>The conversation does not exist, is of the wrong type,
    /// or is soft-deleted. Nothing was written.</summary>
    ConversationNotFound,

    /// <summary>The caller has no ACTIVE membership (or is banned).
    /// Nothing was written.</summary>
    NotMember,

    /// <summary>At least one target does not exist, is soft-deleted,
    /// is a SYSTEM row, belongs to a different conversation, or is
    /// outside the caller's visible range. The WHOLE batch was
    /// rejected — nothing was written (atomicity).</summary>
    MessageNotFound,

    /// <summary>A "for_everyone" batch contains at least one message
    /// NOT sent by the caller. The WHOLE batch was rejected — nothing
    /// was written (no silent downgrade).</summary>
    Forbidden,

    /// <summary>The transaction failed and was rolled back. The
    /// caller may retry.</summary>
    Failed
}

/// <summary>Result of a successful batch deletion (M7-02): the
/// deduplicated ids that are now deleted (hidden for the caller or
/// recalled) — including targets that were ALREADY deleted (an
/// idempotent retry reports them again).</summary>
public sealed record MessageDeletionOutcome(
    MessageDeletionStatus Status,
    IReadOnlyList<long> DeletedIds)
{
    public static MessageDeletionOutcome Failure(MessageDeletionStatus status) =>
        new(status, Array.Empty<long>());
}

/// <summary>Outcome of a reaction set/remove request (M7-01). Generic
/// codes only — the handler maps them without disclosing why a target
/// is inaccessible.</summary>
public enum ReactionSetStatus
{
    /// <summary>The reaction was set, replaced or removed (a remove
    /// with no existing row is still Success — idempotent).</summary>
    Success,

    /// <summary>The conversation does not exist, is of the wrong type,
    /// or is soft-deleted. Nothing was written.</summary>
    ConversationNotFound,

    /// <summary>The caller has no ACTIVE membership (or is banned).
    /// Nothing was written.</summary>
    NotMember,

    /// <summary>The message does not exist, is soft-deleted, is a
    /// SYSTEM row, belongs to a different conversation, or is outside
    /// the caller's visible range. Nothing was written.</summary>
    MessageNotFound,

    /// <summary>The transaction failed and was rolled back. The
    /// caller may retry.</summary>
    Failed
}

/// <summary>Reaction summary of ONE message (M7-01): the shared
/// emoji → count rows (only count &gt; 0, canonical order) plus the
/// requesting viewer's own emoji (null when they have none).</summary>
public sealed record ReactionSummary(
    IReadOnlyList<ReactionCountEntry> Counts,
    string? ViewerEmoji);

/// <summary>One emoji → count row of a reaction summary (M7-01).
/// Core-side twin of the protocol's ReactionCountItem — the
/// infrastructure layer maps between them without coupling Core to
/// the protocol assembly.</summary>
public sealed record ReactionCountEntry(
    string Emoji,
    int Count);

/// <summary>Outcome of a mark-read request (M6-T3, NOTI-04).</summary>
public enum MarkReadStatus
{
    /// <summary>The cursor was advanced (or already satisfied).</summary>
    Success,

    /// <summary>The conversation does not exist, is of the wrong type,
    /// or is soft-deleted. Nothing was written.</summary>
    ConversationNotFound,

    /// <summary>The caller has no ACTIVE membership. Nothing was
    /// written — a client can never advance a cursor into a
    /// conversation it does not actively belong to.</summary>
    NotMember,

    /// <summary>The transaction failed and was rolled back. The
    /// caller may retry.</summary>
    Failed
}

/// <summary>Outcome of the block-consistent PRIVATE TEXT persist
/// (M6 final security correction). The <see cref="SavedPrivateMessage"/>
/// payload is null unless <see cref="Status"/> is
/// <see cref="PrivateSendAuthorizationStatus.Saved"/> or
/// <see cref="PrivateSendAuthorizationStatus.Duplicate"/>.</summary>
public sealed record PrivateSendAuthorization(
    PrivateSendAuthorizationStatus Status,
    SavedPrivateMessage? Message)
{
    /// <summary>Convenience deconstruction for the success paths.</summary>
    public bool IsOk =>
        Status is PrivateSendAuthorizationStatus.Saved
            or PrivateSendAuthorizationStatus.Duplicate;
}

/// <summary>Outcome codes for the block-consistent PRIVATE TEXT
/// persist (M6 final security correction). Semantics mirror
/// <see cref="AttachmentSendAuthorizationStatus"/>.</summary>
public enum PrivateSendAuthorizationStatus
{
    /// <summary>The message was persisted and committed under the
    /// FOR SHARE authorization lock.</summary>
    Saved,

    /// <summary>Idempotent retry: the original row was returned, the
    /// block re-check was skipped (pre-block authorization wins).
    /// Nothing was written.</summary>
    Duplicate,

    /// <summary>The operationId was reused for a DIFFERENT message.
    /// Nothing was written.</summary>
    OperationConflict,

    /// <summary>The conversation does not exist, is not PRIVATE, or
    /// is soft-deleted. Nothing was written.</summary>
    ConversationNotFound,

    /// <summary>A bidirectional block exists between the sender and
    /// the other PRIVATE participant, re-checked INSIDE the persist
    /// transaction after the FOR SHARE lock. Nothing was written — a
    /// block that committed before the persist transaction's
    /// linearization point stops the commit.</summary>
    Blocked,

    /// <summary>The sender account does not exist. Nothing was
    /// written.</summary>
    SenderNotFound,

    /// <summary>The transaction failed and was rolled back — no
    /// partial state exists. The caller may retry.</summary>
    Failed
}

/// <summary>Outcome of the atomic attachment message persist
/// (M6-T2d-2). The <see cref="SavedAttachmentMessage"/> payload is
/// null unless <see cref="Status"/> is <see cref="AttachmentSendAuthorizationStatus.Saved"/>
/// or <see cref="AttachmentSendAuthorizationStatus.Duplicate"/>.</summary>
public sealed record AttachmentSendAuthorization(
    AttachmentSendAuthorizationStatus Status,
    SavedAttachmentMessage? Message)
{
    /// <summary>Convenience deconstruction for the success paths.</summary>
    public bool IsOk =>
        Status is AttachmentSendAuthorizationStatus.Saved
            or AttachmentSendAuthorizationStatus.Duplicate;
}

/// <summary>Outcome codes for the attachment message persist
/// (M6-T2d-2). Semantics mirror <see cref="GroupSendAuthorizationStatus"/>.</summary>
public enum AttachmentSendAuthorizationStatus
{
    /// <summary>The message and its attachment metadata were persisted
    /// and committed.</summary>
    Saved,

    /// <summary>Idempotent retry: the original row was returned, the
    /// membership check was skipped. Nothing was written.</summary>
    Duplicate,

    /// <summary>The operationId was reused for a DIFFERENT message.
    /// Nothing was written.</summary>
    OperationConflict,

    /// <summary>The conversation does not exist, is of the wrong type,
    /// or is soft-deleted. Nothing was written.</summary>
    ConversationNotFound,

    /// <summary>The sender has no ACTIVE membership. Nothing was
    /// written.</summary>
    NotMember,

    /// <summary>A bidirectional block exists between the sender and
    /// the other PRIVATE participant, re-checked INSIDE the persist
    /// transaction after the FOR SHARE lock (M6-T3 Phase C). Nothing
    /// was written — a block that committed before the persist
    /// transaction's linearization point stops the commit.</summary>
    Blocked,

    /// <summary>The sender account does not exist. Nothing was
    /// written.</summary>
    SenderNotFound,

    /// <summary>The transaction failed and was rolled back — no
    /// partial state exists. The caller may retry.</summary>
    Failed
}

/// <summary>
/// A persisted ATTACHMENT message (M6-T2d-2). Shape mirrors
/// <see cref="SavedPrivateMessage"/>; the content of an attachment
/// message is its original filename.
/// </summary>
public sealed record SavedAttachmentMessage(
    long Id,
    long ConversationId,
    long SenderAccountId,
    string FileName,
    DateTimeOffset CreatedAt,
    bool WasDuplicate,
    bool IsConflict = false);

/// <summary>Outcome of the S4-authorized group send (M5-T6). The
/// <see cref="SavedMessage"/> payload is null unless
/// <see cref="Status"/> is <see cref="GroupSendAuthorizationStatus.Saved"/>
/// or <see cref="GroupSendAuthorizationStatus.Duplicate"/>.</summary>
public sealed record GroupSendAuthorization(
    GroupSendAuthorizationStatus Status,
    SavedPrivateMessage? Message)
{
    /// <summary>Convenience deconstruction for the success paths.</summary>
    public bool IsOk =>
        Status is GroupSendAuthorizationStatus.Saved
            or GroupSendAuthorizationStatus.Duplicate;
}

/// <summary>Outcome codes for the S4 group send (M5-T6).</summary>
public enum GroupSendAuthorizationStatus
{
    /// <summary>The message was persisted and committed under the
    /// FOR SHARE authorization lock.</summary>
    Saved,

    /// <summary>Idempotent retry: the original row was returned, the
    /// membership check was skipped (pre-revocation authorization
    /// wins). Nothing was written.</summary>
    Duplicate,

    /// <summary>The operationId was reused for a DIFFERENT message.
    /// Nothing was written.</summary>
    OperationConflict,

    /// <summary>The conversation does not exist, is PRIVATE, or is
    /// soft-deleted. Nothing was written.</summary>
    GroupNotFound,

    /// <summary>The sender has no ACTIVE membership (revoked before
    /// this send's authorization point). Nothing was written.</summary>
    NotMember,

    /// <summary>The sender account does not exist. Nothing was
    /// written.</summary>
    SenderNotFound,

    /// <summary>The transaction failed and was rolled back — no
    /// partial state exists. The caller may retry.</summary>
    Failed
}

/// <summary>
/// One page of GLOBAL chat history plus an accurate has-more
/// indicator (limit+1 probe, M4-T5.2).
/// </summary>
public sealed record GlobalHistoryPage(
    List<SavedMessage> Page,
    bool HasMore);

/// <summary>
/// One page of conversation-scoped history plus an accurate
/// has-more indicator (limit+1 probe, M4-T5.1).
/// </summary>
public sealed record PrivateHistoryPage(
    List<PrivateMessageRow> Page,
    bool HasMore);

/// <summary>
/// Row shape of a persisted conversation-scoped message (M4-T5).
/// <see cref="WasDuplicate"/> is true when the write was skipped
/// because the operationId already existed (idempotent retry).
/// <see cref="IsConflict"/> is true when the retry reused the
/// operationId for a DIFFERENT message (different text or
/// conversation) — the caller must reject it, never ACK success.
/// </summary>
public sealed record SavedPrivateMessage(
    long Id,
    long ConversationId,
    long SenderAccountId,
    string Text,
    DateTimeOffset CreatedAt,
    bool WasDuplicate,
    bool IsConflict = false);

/// <summary>
/// One history row of a conversation-scoped message (M4-T5).
/// SenderUsername is resolved server-side; public data only.
/// MessageType (M6-T3 Phase D): "TEXT" or "ATTACHMENT" — for
/// ATTACHMENT rows Text is the original filename.
/// </summary>
public sealed record PrivateMessageRow(
    long Id,
    long SenderAccountId,
    string SenderUsername,
    string Text,
    DateTimeOffset CreatedAt,
    string MessageType = "TEXT",
    // Username privacy (P0): sender display name resolved from
    // user_profiles (empty when the profile has none). Presentation
    // data only — identity/routing keeps using SenderUsername.
    string SenderDisplayName = "",
    // M7-02: recall marker ("delete for everyone"). When true the
    // repository has ALREADY withheld the original content: Text is
    // empty and no attachment metadata is exposed — the client
    // renders the neutral recalled placeholder.
    bool Recalled = false);

/// <summary>
/// One page of GROUP history plus an accurate has-more indicator
/// (limit+1 probe, M5-T5). Same row shape as private history.
/// </summary>
public sealed record GroupHistoryPage(
    List<PrivateMessageRow> Page,
    bool HasMore);
