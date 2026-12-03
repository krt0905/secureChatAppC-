namespace Chat.Server;

/// <summary>
/// Message persistence contract used by the chat and history handlers.
/// Implemented by <see cref="MessageRepository"/> (Npgsql) today; a future
/// EF Core implementation (M2) will replace it without touching callers.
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
}
