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
    /// Returns one page of a conversation's message history using
    /// keyset pagination (id &lt; <paramref name="beforeId"/>, newest
    /// first, limit clamped to 1..50), ordered oldest → newest within
    /// the page — the same convention as <see cref="GetHistoryAsync"/>.
    /// Soft-deleted rows are excluded. Authorization (active
    /// membership) is the handler's responsibility.
    /// </summary>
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
        CancellationToken cancellationToken = default);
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
/// </summary>
public sealed record PrivateMessageRow(
    long Id,
    long SenderAccountId,
    string SenderUsername,
    string Text,
    DateTimeOffset CreatedAt);

/// <summary>
/// One page of GROUP history plus an accurate has-more indicator
/// (limit+1 probe, M5-T5). Same row shape as private history.
/// </summary>
public sealed record GroupHistoryPage(
    List<PrivateMessageRow> Page,
    bool HasMore);
