using Chat.Server.Core;
using Chat.Server.Core.Auth;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Chat.Server.Infrastructure;

/// <summary>
/// EF Core implementation of <see cref="IMessageRepository"/>.
/// Query semantics identical to the Npgsql implementation:
/// - SaveAsync resolves the sender by normalized username; returns
///   null when the account does not exist.
/// - GetHistoryAsync uses keyset pagination (id &lt; beforeId), fetches
///   limit+1 to compute hasMore (M4-T5.2), returns pages ordered
///   oldest → newest.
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

    public async Task<GlobalHistoryPage> GetHistoryAsync(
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
                (m, a) => new { m.Id, m.SenderAccountId, m.ConversationId, a.Username, m.Content, m.CreatedAt })
            // M4-T5.1: Global Chat history must contain ONLY global
            // messages. Private (conversation-scoped) rows are readable
            // exclusively through private.history_get by participants —
            // without this filter they would leak to every user.
            .Where(x => x.ConversationId == null &&
                        (beforeId == null || x.Id < beforeId.Value))
            .OrderByDescending(x => x.Id)
            // M4-T5.2: fetch limit+1 rows — the extra row is the
            // hasMore probe, so an exactly-full final page is NOT
            // misreported as having more history (same convention as
            // GetPrivateHistoryAsync).
            .Take(fetchLimit + 1)
            .OrderBy(x => x.Id);

        List<SavedMessage> rows = await query
            .Select(x => new SavedMessage(
                x.Id,
                x.SenderAccountId,
                x.Username,
                x.Content,
                x.CreatedAt))
            .ToListAsync(cancellationToken);

        bool hasMore = rows.Count > fetchLimit;

        if (hasMore)
        {
            // Drop the probe row (the oldest of the fetched set).
            rows.RemoveAt(0);
        }

        return new GlobalHistoryPage(rows, hasMore);
    }

    // ------------------------------------------------------------------
    // M4-T5: conversation-scoped (private) messaging
    // ------------------------------------------------------------------

    public async Task<SavedPrivateMessage?> SavePrivateAsync(
        long conversationId,
        long senderAccountId,
        Guid operationId,
        string text,
        CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);

        // Idempotency fast path: a retry with the same
        // (sender, operationId) returns the ORIGINAL row without
        // writing (SDD §6: "Same operationId retry returns original
        // message"). The unique index UX_messages_sender_operation is
        // the final consistency boundary for concurrent retries.
        var existing = await context.Messages
            .AsNoTracking()
            .Where(m =>
                m.SenderAccountId == senderAccountId &&
                m.OperationId == operationId)
            .Select(m => new { m.Id, m.ConversationId, m.Content, m.CreatedAt })
            .SingleOrDefaultAsync(cancellationToken);

        if (existing is not null)
        {
            // M4-T5.1: an operationId identifies exactly ONE logical
            // operation. A retry that reuses it for a DIFFERENT message
            // (different text or different conversation) must be
            // rejected — never ACKed with the original row.
            bool conflict =
                existing.Content != text ||
                (existing.ConversationId ?? conversationId) != conversationId;

            return new SavedPrivateMessage(
                existing.Id,
                existing.ConversationId ?? conversationId,
                senderAccountId,
                existing.Content,
                existing.CreatedAt,
                WasDuplicate: true,
                IsConflict: conflict);
        }

        var message = new MessageEntity
        {
            SenderAccountId = senderAccountId,
            Content = text,
            CreatedAt = DateTimeOffset.UtcNow,
            ConversationId = conversationId,
            OperationId = operationId,
            MessageType = "TEXT"
        };

        context.Messages.Add(message);

        try
        {
            await context.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            // Lost a race against a concurrent retry with the same
            // operationId. Re-read the winner's row — the caller gets
            // the original message, never a duplicate.
            var winner = await context.Messages
                .AsNoTracking()
                .Where(m =>
                    m.SenderAccountId == senderAccountId &&
                    m.OperationId == operationId)
                .Select(m => new { m.Id, m.ConversationId, m.Content, m.CreatedAt })
                .SingleOrDefaultAsync(cancellationToken);

            if (winner is null)
                throw;

            // Same conflict rule as the fast path above: the racing
            // retry may have reused the operationId for a different
            // message than the row that won the unique-index race.
            bool winnerConflict =
                winner.Content != text ||
                (winner.ConversationId ?? conversationId) != conversationId;

            return new SavedPrivateMessage(
                winner.Id,
                winner.ConversationId ?? conversationId,
                senderAccountId,
                winner.Content,
                winner.CreatedAt,
                WasDuplicate: true,
                IsConflict: winnerConflict);
        }

        return new SavedPrivateMessage(
            message.Id,
            message.ConversationId!.Value,
            message.SenderAccountId,
            message.Content,
            message.CreatedAt,
            WasDuplicate: false);
    }

    public async Task<PrivateHistoryPage> GetPrivateHistoryAsync(
        long conversationId,
        long? beforeId,
        int limit,
        CancellationToken cancellationToken = default)
    {
        int fetchLimit = Math.Clamp(limit, 1, 50);

        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);

        // Keyset pagination on (conversation_id, id DESC) — the same
        // convention as the global history: fetch limit+1 rows newest
        // first, then re-order the page oldest → newest. Soft-deleted
        // rows are excluded. The extra row is the hasMore probe
        // (M4-T5.1): an exactly-full final page must NOT report
        // hasMore=true.
        var query = context.Messages
            .AsNoTracking()
            .Join(
                context.Accounts.AsNoTracking(),
                m => m.SenderAccountId,
                a => a.Id,
                (m, a) => new { m.Id, m.SenderAccountId, m.ConversationId, a.Username, m.Content, m.CreatedAt, m.DeletedAt })
            .Where(x => x.ConversationId == conversationId &&
                        x.DeletedAt == null &&
                        (beforeId == null || x.Id < beforeId.Value))
            .OrderByDescending(x => x.Id)
            .Take(fetchLimit + 1)
            .OrderBy(x => x.Id);

        List<PrivateMessageRow> rows = await query
            .Select(x => new PrivateMessageRow(
                x.Id,
                x.SenderAccountId,
                x.Username,
                x.Content,
                x.CreatedAt))
            .ToListAsync(cancellationToken);

        bool hasMore = rows.Count > fetchLimit;

        if (hasMore)
        {
            // Drop the probe row (the oldest of the fetched set).
            rows.RemoveAt(0);
        }

        return new PrivateHistoryPage(rows, hasMore);
    }

    // ------------------------------------------------------------------
    // M5-T5: group history (authorized boundary + keyset pagination)
    // ------------------------------------------------------------------

    public async Task<GroupHistoryPage> GetGroupHistoryAsync(
        long conversationId,
        long? beforeId,
        int limit,
        DateTimeOffset? historyAccessFrom,
        CancellationToken cancellationToken = default)
    {
        int fetchLimit = Math.Clamp(limit, 1, 50);

        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);

        // Keyset pagination on (conversation_id, id DESC) — the same
        // convention as the private/global history: fetch limit+1 rows
        // newest first, then re-order the page oldest → newest.
        // Soft-deleted rows are excluded. The extra row is the hasMore
        // probe: an exactly-full final page must NOT report
        // hasMore=true.
        //
        // M5-T5 authorization boundary: history_access_from is applied
        // IN the database query (created_at >= boundary, inclusive per
        // decision M5-T3-D02) — never by client-side filtering. A
        // null boundary (creator membership) grants full history.
        // PostgreSQL timestamptz has microsecond precision and EF Core
        // maps DateTimeOffset to timestamptz losslessly, so the
        // inclusive comparison is exact — no rounding leakage.
        var query = context.Messages
            .AsNoTracking()
            .Join(
                context.Accounts.AsNoTracking(),
                m => m.SenderAccountId,
                a => a.Id,
                (m, a) => new { m.Id, m.SenderAccountId, m.ConversationId, a.Username, m.Content, m.CreatedAt, m.DeletedAt })
            .Where(x => x.ConversationId == conversationId &&
                        x.DeletedAt == null &&
                        (beforeId == null || x.Id < beforeId.Value) &&
                        (historyAccessFrom == null ||
                         x.CreatedAt >= historyAccessFrom.Value))
            .OrderByDescending(x => x.Id)
            .Take(fetchLimit + 1)
            .OrderBy(x => x.Id);

        List<PrivateMessageRow> rows = await query
            .Select(x => new PrivateMessageRow(
                x.Id,
                x.SenderAccountId,
                x.Username,
                x.Content,
                x.CreatedAt))
            .ToListAsync(cancellationToken);

        bool hasMore = rows.Count > fetchLimit;

        if (hasMore)
        {
            // Drop the probe row (the oldest of the fetched set).
            rows.RemoveAt(0);
        }

        return new GroupHistoryPage(rows, hasMore);
    }

    // ------------------------------------------------------------------
    // M5-T6: S4 — authorized group message send
    // ------------------------------------------------------------------

    public async Task<GroupSendAuthorization> SaveGroupMessageAsync(
        long conversationId,
        long senderAccountId,
        Guid operationId,
        string text,
        CancellationToken cancellationToken = default)
    {
        await using var context =
            await _contextFactory.CreateDbContextAsync(cancellationToken);

        // S4 (approved decision): the FOR SHARE lock on the GROUP
        // conversation row, the ACTIVE-membership validation and the
        // idempotent persist run in ONE transaction. COMMIT is the
        // authorization linearization point:
        // - FOR SHARE is compatible with concurrent sends (many
        //   readers) but conflicts with the FOR UPDATE lock a
        //   revocation takes — a revocation waits until in-flight
        //   authorized sends commit, and a committed revocation makes
        //   the membership check below fail. Never FOR UPDATE per
        //   send (would serialize all sends of a group).
        // - The lock is taken on a live GROUP row only (type =
        //   'GROUP', deleted_at IS NULL); no row → GroupNotFound.
        await using IDbContextTransaction transaction =
            await context.Database.BeginTransactionAsync(cancellationToken);

        try
        {
            var lockedIds = await context.Database
                .SqlQuery<long>($@"
                    SELECT ""Id"" AS ""Value""
                    FROM conversations
                    WHERE ""Id"" = {conversationId}
                      AND ""type"" = 'GROUP'
                      AND ""deleted_at"" IS NULL
                    FOR SHARE")
                .ToListAsync(cancellationToken);

            if (lockedIds.Count == 0)
            {
                await transaction.RollbackAsync(CancellationToken.None);
                return new GroupSendAuthorization(
                    GroupSendAuthorizationStatus.GroupNotFound, null);
            }

            // Idempotency fast path FIRST (inside the transaction):
            // a retry with the same (sender, operationId) returns the
            // ORIGINAL row and SKIPS the membership check — a
            // pre-revocation authorized message stays ACKable after
            // revocation (idempotency of the original authorization
            // wins, task §12).
            var existing = await context.Messages
                .AsNoTracking()
                .Where(m =>
                    m.SenderAccountId == senderAccountId &&
                    m.OperationId == operationId)
                .Select(m => new { m.Id, m.ConversationId, m.Content, m.CreatedAt })
                .SingleOrDefaultAsync(cancellationToken);

            if (existing is not null)
            {
                // An operationId identifies exactly ONE logical
                // operation: a retry reusing it for a DIFFERENT
                // message (different text or conversation) is a
                // conflict — never ACKed with the original row.
                bool conflict =
                    existing.Content != text ||
                    (existing.ConversationId ?? conversationId) != conversationId;

                await transaction.CommitAsync(cancellationToken);

                return new GroupSendAuthorization(
                    conflict
                        ? GroupSendAuthorizationStatus.OperationConflict
                        : GroupSendAuthorizationStatus.Duplicate,
                    new SavedPrivateMessage(
                        existing.Id,
                        existing.ConversationId ?? conversationId,
                        senderAccountId,
                        existing.Content,
                        existing.CreatedAt,
                        WasDuplicate: true,
                        IsConflict: conflict));
            }

            // S4 membership validation INSIDE the authorization
            // transaction, AFTER the FOR SHARE lock: the check reads
            // committed state that no concurrent revocation can
            // change until this transaction commits (the revocation
            // needs FOR UPDATE on the locked row).
            bool isActiveMember = await context.ConversationMembers
                .AsNoTracking()
                .AnyAsync(
                    cm => cm.ConversationId == conversationId &&
                          cm.AccountId == senderAccountId &&
                          cm.LeftAt == null,
                    cancellationToken);

            if (!isActiveMember)
            {
                await transaction.RollbackAsync(CancellationToken.None);
                return new GroupSendAuthorization(
                    GroupSendAuthorizationStatus.NotMember, null);
            }

            var message = new MessageEntity
            {
                SenderAccountId = senderAccountId,
                Content = text,
                CreatedAt = DateTimeOffset.UtcNow,
                ConversationId = conversationId,
                OperationId = operationId,
                MessageType = "TEXT"
            };

            context.Messages.Add(message);

            try
            {
                await context.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException ex) when (IsUniqueViolation(ex))
            {
                // Lost a race against a concurrent retry with the
                // same operationId. Re-read the winner's row — the
                // caller gets the original message, never a duplicate.
                var winner = await context.Messages
                    .AsNoTracking()
                    .Where(m =>
                        m.SenderAccountId == senderAccountId &&
                        m.OperationId == operationId)
                    .Select(m => new { m.Id, m.ConversationId, m.Content, m.CreatedAt })
                    .SingleOrDefaultAsync(cancellationToken);

                if (winner is null)
                    throw;

                bool winnerConflict =
                    winner.Content != text ||
                    (winner.ConversationId ?? conversationId) != conversationId;

                await transaction.CommitAsync(cancellationToken);

                return new GroupSendAuthorization(
                    winnerConflict
                        ? GroupSendAuthorizationStatus.OperationConflict
                        : GroupSendAuthorizationStatus.Duplicate,
                    new SavedPrivateMessage(
                        winner.Id,
                        winner.ConversationId ?? conversationId,
                        senderAccountId,
                        winner.Content,
                        winner.CreatedAt,
                        WasDuplicate: true,
                        IsConflict: winnerConflict));
            }

            // COMMIT — the authorization linearization point. The
            // message becomes visible together with the released
            // FOR SHARE lock.
            await transaction.CommitAsync(cancellationToken);

            return new GroupSendAuthorization(
                GroupSendAuthorizationStatus.Saved,
                new SavedPrivateMessage(
                    message.Id,
                    message.ConversationId!.Value,
                    message.SenderAccountId,
                    message.Content,
                    message.CreatedAt,
                    WasDuplicate: false));
        }
        catch
        {
            // Any failure before COMMIT leaves the messages table
            // exactly as it was — no partial state.
            await transaction.RollbackAsync(CancellationToken.None);
            return new GroupSendAuthorization(
                GroupSendAuthorizationStatus.Failed, null);
        }
    }

    /// <summary>
    /// True when the DbUpdateException wraps a PostgreSQL unique
    /// violation (SQLSTATE 23505) — same mapping rule as
    /// <see cref="EfFriendRepository"/>.
    /// </summary>
    private static bool IsUniqueViolation(DbUpdateException ex)
    {
        for (Exception? current = ex; current is not null; current = current.InnerException)
        {
            if (current is Npgsql.PostgresException pg &&
                pg.SqlState == "23505")
            {
                return true;
            }
        }

        return false;
    }
}
