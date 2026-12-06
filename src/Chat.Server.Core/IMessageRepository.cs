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

    Task<List<SavedMessage>> GetHistoryAsync(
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
    Task<List<PrivateMessageRow>> GetPrivateHistoryAsync(
        long conversationId,
        long? beforeId,
        int limit,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Row shape of a persisted conversation-scoped message (M4-T5).
/// <see cref="WasDuplicate"/> is true when the write was skipped
/// because the operationId already existed (idempotent retry).
/// </summary>
public sealed record SavedPrivateMessage(
    long Id,
    long ConversationId,
    long SenderAccountId,
    string Text,
    DateTimeOffset CreatedAt,
    bool WasDuplicate);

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
