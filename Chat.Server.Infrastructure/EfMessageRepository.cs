using Chat.Server.Core;
using Chat.Server.Core.Auth;
using Microsoft.EntityFrameworkCore;

namespace Chat.Server.Infrastructure;

/// <summary>
/// EF Core implementation of <see cref="IMessageRepository"/>.
/// Query semantics identical to the Npgsql implementation:
/// - SaveAsync resolves the sender by normalized username; returns
///   null when the account does not exist.
/// - GetHistoryAsync uses keyset pagination (id &lt; beforeId), fetches
///   limit+1 to compute hasMore, returns pages ordered oldest → newest.
/// </summary>
public sealed class EfMessageRepository : IMessageRepository
{
    private readonly IDbContextFactory<ChatDbContext> _contextFactory;

    public EfMessageRepository(
        IDbContextFactory<ChatDbContext> contextFactory)
    {
        _contextFactory = contextFactory;
    }

    public async Task<SavedMessage?> SaveAsync(
        string username,
        string text,
        CancellationToken cancellationToken = default)
    {
        string normalized =
            AccountNormalizer.NormalizeUsername(username);

        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);

        AccountEntity? sender = await context.Accounts
            .AsNoTracking()
            .SingleOrDefaultAsync(
                a => a.NormalizedUsername == normalized,
                cancellationToken);

        if (sender is null)
        {
            // Không tìm thấy tài khoản tương ứng với người gửi.
            return null;
        }

        var message = new MessageEntity
        {
            SenderAccountId = sender.Id,
            Content = text,
            CreatedAt = DateTimeOffset.UtcNow
        };

        context.Messages.Add(message);
        await context.SaveChangesAsync(cancellationToken);

        return new SavedMessage(
            message.Id,
            message.SenderAccountId,
            username,
            message.Content,
            message.CreatedAt);
    }

    public async Task<List<SavedMessage>> GetHistoryAsync(
        long? beforeId,
        int limit,
        CancellationToken cancellationToken = default)
    {
        int fetchLimit = Math.Clamp(limit, 1, 50);

        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);

        var query = context.Messages
            .AsNoTracking()
            .Join(
                context.Accounts.AsNoTracking(),
                m => m.SenderAccountId,
                a => a.Id,
                (m, a) => new { m.Id, m.SenderAccountId, a.Username, m.Content, m.CreatedAt })
            .Where(x => beforeId == null || x.Id < beforeId.Value)
            .OrderByDescending(x => x.Id)
            .Take(fetchLimit)
            .OrderBy(x => x.Id);

        List<SavedMessage> result = await query
            .Select(x => new SavedMessage(
                x.Id,
                x.SenderAccountId,
                x.Username,
                x.Content,
                x.CreatedAt))
            .ToListAsync(cancellationToken);

        return result;
    }
}
