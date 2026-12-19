using Chat.Protocol;
using Chat.Server.Core;
using Chat.Server.Core.Auth;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

// FormattableStringFactory (dynamic SQL parameter lists for the
// bounded, validated deletion batch).
using System.Runtime.CompilerServices;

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

    /// <summary>
    /// M6-T3 Phase C: bidirectional block probe used by the PRIVATE
    /// attachment persist transaction. Backed by the shared
    /// IFriendRepository (same blocked_users aggregate) so the
    /// re-check reads the same committed state the block handler
    /// writes. Optional for legacy construction (tests).
    /// </summary>
    public delegate Task<bool> BlockChecker(
        long blockerId, long blockedId, CancellationToken cancellationToken);

    private readonly BlockChecker? _isBlocked;

    public EfMessageRepository(
        IDbContextFactory<ChatDbContext> contextFactory)
    {
        _contextFactory = contextFactory;
    }

    /// <summary>Constructor with the block probe (M6-T3 Phase C).
    /// Required for the PRIVATE block-vs-commit race closure.</summary>
    public EfMessageRepository(
        IDbContextFactory<ChatDbContext> contextFactory,
        BlockChecker isBlocked)
    {
        _contextFactory = contextFactory;
        _isBlocked = isBlocked;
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

    // ------------------------------------------------------------------
    // M6 final security correction: block-consistent PRIVATE TEXT persist
    // ------------------------------------------------------------------

    /// <summary>
    /// Persists a PRIVATE TEXT message with the same authorization
    /// consistency semantics as the PRIVATE attachment path (M6-T3
    /// Phase C): the FOR SHARE lock on the live PRIVATE conversation
    /// row, the idempotency probe and the bidirectional block re-check
    /// run in ONE transaction; COMMIT is the authorization
    /// linearization point.
    ///
    /// Lock pairing: <see cref="EfFriendRepository.BlockUserAsync"/>
    /// takes FOR UPDATE on the pair's PRIVATE conversation row — the
    /// same approved S4 lock pattern as the group revocation gate.
    /// Whichever transaction commits first wins: a block that commits
    /// first makes this transaction's block re-check fail; a persist
    /// that commits first was authorized at its linearization point.
    /// No deadlock is possible (single lock, consistent order).
    /// </summary>
    public async Task<PrivateSendAuthorization> SavePrivateTextAsync(
        long conversationId,
        long senderAccountId,
        Guid operationId,
        string text,
        CancellationToken cancellationToken = default)
    {
        await using var context =
            await _contextFactory.CreateDbContextAsync(cancellationToken);

        await using IDbContextTransaction transaction =
            await context.Database.BeginTransactionAsync(cancellationToken);

        try
        {
            // FOR SHARE on the live PRIVATE conversation row — the
            // serialization boundary shared with BlockUserAsync's
            // FOR UPDATE. Compatible with concurrent sends (both hold
            // FOR SHARE), conflicts with a committing block.
            var lockedIds = await context.Database
                .SqlQuery<long>($@"
                    SELECT ""Id"" AS ""Value""
                    FROM conversations
                    WHERE ""Id"" = {conversationId}
                      AND ""type"" = 'PRIVATE'
                      AND ""deleted_at"" IS NULL
                    FOR SHARE")
                .ToListAsync(cancellationToken);

            if (lockedIds.Count == 0)
            {
                await transaction.RollbackAsync(CancellationToken.None);
                return new PrivateSendAuthorization(
                    PrivateSendAuthorizationStatus.ConversationNotFound, null);
            }

            // Idempotency fast path FIRST (inside the transaction): a
            // retry with the same (sender, operationId) returns the
            // ORIGINAL row and SKIPS the block re-check — the original
            // authorization wins (same rule as the attachment path).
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
                // operation. A retry reusing it for a DIFFERENT message
                // (different text or different conversation) is a
                // conflict — never ACKed with the original row.
                bool conflict =
                    existing.Content != text ||
                    (existing.ConversationId ?? conversationId) != conversationId;

                await transaction.CommitAsync(cancellationToken);

                return new PrivateSendAuthorization(
                    conflict
                        ? PrivateSendAuthorizationStatus.OperationConflict
                        : PrivateSendAuthorizationStatus.Duplicate,
                    new SavedPrivateMessage(
                        existing.Id,
                        existing.ConversationId ?? conversationId,
                        senderAccountId,
                        existing.Content,
                        existing.CreatedAt,
                        WasDuplicate: true,
                        IsConflict: conflict));
            }

            // Bidirectional block re-check INSIDE the authorization
            // transaction, AFTER the FOR SHARE lock. The handler's
            // pre-write check ran BEFORE this transaction opened; a
            // block that commits between that check and this
            // transaction's linearization point is caught here.
            // The canonical pair ids live on the conversations columns
            // user_low_id/user_high_id (shadow properties — not mapped
            // onto ConversationEntity).
            long? otherId = await context.Database
                .SqlQuery<long?>($@"
                    SELECT CASE WHEN ""user_low_id"" = {senderAccountId}
                                THEN ""user_high_id""
                                ELSE ""user_low_id""
                           END AS ""Value""
                    FROM conversations
                    WHERE ""Id"" = {conversationId}")
                .SingleOrDefaultAsync(cancellationToken);

            if (otherId is long other && _isBlocked is not null)
            {
                bool blocked =
                    await _isBlocked(senderAccountId, other,
                        cancellationToken) ||
                    await _isBlocked(other, senderAccountId,
                        cancellationToken);

                if (blocked)
                {
                    await transaction.RollbackAsync(CancellationToken.None);
                    return new PrivateSendAuthorization(
                        PrivateSendAuthorizationStatus.Blocked, null);
                }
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
                // operationId (UX_messages_sender_operation). Re-read
                // the winner's row — the caller gets the original
                // message, never a duplicate. Same conflict rule as the
                // fast path above.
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

                return new PrivateSendAuthorization(
                    winnerConflict
                        ? PrivateSendAuthorizationStatus.OperationConflict
                        : PrivateSendAuthorizationStatus.Duplicate,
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

            return new PrivateSendAuthorization(
                PrivateSendAuthorizationStatus.Saved,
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
            return new PrivateSendAuthorization(
                PrivateSendAuthorizationStatus.Failed, null);
        }
    }

    public async Task<PrivateHistoryPage> GetPrivateHistoryAsync(
        long conversationId,
        long? beforeId,
        int limit,
        long? afterMessageId = null,
        long? viewerAccountId = null,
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
        //
        // Round 7.4: afterMessageId is the CALLER's per-user history
        // deletion boundary — only messages with Id > the boundary are
        // returned, enforced IN the database query (never by
        // client-side filtering). Null = no boundary.
        //
        // M7-02: viewerAccountId enables per-message visibility —
        // messages hidden for THIS viewer (a message_deletions row)
        // are EXCLUDED in the database query (anti-join), and
        // recalled messages are returned as the neutral placeholder
        // (Recalled=true, content withheld below). Null keeps the
        // legacy behavior (no per-message filtering).
        var query = context.Messages
            .AsNoTracking()
            .Join(
                context.Accounts.AsNoTracking(),
                m => m.SenderAccountId,
                a => a.Id,
                (m, a) => new { m.Id, m.SenderAccountId, m.ConversationId, a.Username, m.Content, m.CreatedAt, m.DeletedAt, m.MessageType, m.RecalledAt })
            // Username privacy (P0): resolve the sender's display name
            // from user_profiles (left join — empty when absent).
            .GroupJoin(
                context.UserProfiles.AsNoTracking(),
                x => x.SenderAccountId,
                p => p.UserId,
                (x, p) => new { x, DisplayName = p.Select(pp => pp.DisplayName).FirstOrDefault() })
            .Where(y => y.x.ConversationId == conversationId &&
                        y.x.DeletedAt == null &&
                        (beforeId == null || y.x.Id < beforeId.Value) &&
                        (afterMessageId == null || y.x.Id > afterMessageId.Value) &&
                        (viewerAccountId == null ||
                         !context.MessageDeletions.Any(d =>
                             d.MessageId == y.x.Id && d.UserId == viewerAccountId.Value)))
            .OrderByDescending(y => y.x.Id)
            .Take(fetchLimit + 1)
            .OrderBy(y => y.x.Id);

        List<PrivateMessageRow> rows = await query
            .Select(y => new PrivateMessageRow(
                y.x.Id,
                y.x.SenderAccountId,
                y.x.Username,
                // M7-02: a recalled row's original content is NEVER
                // returned — the placeholder text is client-side.
                y.x.RecalledAt != null ? "" : y.x.Content,
                y.x.CreatedAt,
                y.x.MessageType,
                y.DisplayName ?? "",
                y.x.RecalledAt != null))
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
        long? afterMessageId = null,
        long? viewerAccountId = null,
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
        //
        // Round 7.4: afterMessageId is the CALLER's per-user history
        // deletion boundary — only messages with Id > the boundary are
        // returned, enforced IN the database query. Applied IN
        // ADDITION to historyAccessFrom (both must pass).
        //
        // M7-02: viewerAccountId enables per-message visibility (same
        // semantics as the private history query above).
        var query = context.Messages
            .AsNoTracking()
            .Join(
                context.Accounts.AsNoTracking(),
                m => m.SenderAccountId,
                a => a.Id,
                (m, a) => new { m.Id, m.SenderAccountId, m.ConversationId, a.Username, m.Content, m.CreatedAt, m.DeletedAt, m.MessageType, m.RecalledAt })
            // Username privacy (P0): resolve the sender's display name
            // from user_profiles (left join — empty when absent).
            .GroupJoin(
                context.UserProfiles.AsNoTracking(),
                x => x.SenderAccountId,
                p => p.UserId,
                (x, p) => new { x, DisplayName = p.Select(pp => pp.DisplayName).FirstOrDefault() })
            .Where(y => y.x.ConversationId == conversationId &&
                        y.x.DeletedAt == null &&
                        (beforeId == null || y.x.Id < beforeId.Value) &&
                        (historyAccessFrom == null ||
                         y.x.CreatedAt >= historyAccessFrom.Value) &&
                        (afterMessageId == null || y.x.Id > afterMessageId.Value) &&
                        (viewerAccountId == null ||
                         !context.MessageDeletions.Any(d =>
                             d.MessageId == y.x.Id && d.UserId == viewerAccountId.Value)))
            .OrderByDescending(y => y.x.Id)
            .Take(fetchLimit + 1)
            .OrderBy(y => y.x.Id);

        List<PrivateMessageRow> rows = await query
            .Select(y => new PrivateMessageRow(
                y.x.Id,
                y.x.SenderAccountId,
                y.x.Username,
                // M7-02: a recalled row's original content is NEVER
                // returned — the placeholder text is client-side.
                y.x.RecalledAt != null ? "" : y.x.Content,
                y.x.CreatedAt,
                y.x.MessageType,
                y.DisplayName ?? "",
                y.x.RecalledAt != null))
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

            // Ban enforcement (approved ban decision): a banned user
            // is never an ACTIVE member (the ban ends the membership
            // atomically under the FOR UPDATE revocation lock, which
            // conflicts with this FOR SHARE lock), so the membership
            // check above already rejects them. The explicit check
            // below is defense in depth against any future path that
            // ends a membership without the ban-aware gate.
            bool senderBanned = await context.GroupBans
                .AsNoTracking()
                .AnyAsync(
                    b => b.ConversationId == conversationId &&
                         b.BannedAccountId == senderAccountId &&
                         b.UnbannedAt == null,
                    cancellationToken);

            if (senderBanned)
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

    // ------------------------------------------------------------------
    // GROUP SYSTEM NOTIFICATIONS: durable group event records
    // ------------------------------------------------------------------

    /// <summary>
    /// Persists a durable SYSTEM message in a live GROUP conversation
    /// (GROUP SYSTEM NOTIFICATIONS). Same transaction shape as
    /// <see cref="SaveGroupMessageAsync"/> (FOR SHARE lock on the live
    /// GROUP row → idempotency probe → insert → COMMIT) but WITHOUT
    /// the membership check: the caller is a management handler that
    /// has already committed the membership change and only calls
    /// this on the Success outcome. The row is written with
    /// MessageType = "SYSTEM" so history queries can distinguish it
    /// from member-authored TEXT/ATTACHMENT rows.
    /// </summary>
    public async Task<GroupSendAuthorization> SaveGroupSystemMessageAsync(
        long conversationId,
        long senderAccountId,
        Guid operationId,
        string text,
        CancellationToken cancellationToken = default)
    {
        await using var context =
            await _contextFactory.CreateDbContextAsync(cancellationToken);

        await using IDbContextTransaction transaction =
            await context.Database.BeginTransactionAsync(cancellationToken);

        try
        {
            // FOR SHARE on a live GROUP row only — same linearization
            // as member sends: a concurrent revocation/delete (FOR
            // UPDATE) waits for this commit, and a delete that
            // committed first makes the row lookup fail.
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

            // Idempotency probe FIRST (inside the transaction): a
            // retry with the same (sender, operationId) returns the
            // ORIGINAL row and never writes a second SYSTEM record.
            var existing = await context.Messages
                .AsNoTracking()
                .Where(m =>
                    m.SenderAccountId == senderAccountId &&
                    m.OperationId == operationId)
                .Select(m => new { m.Id, m.ConversationId, m.Content, m.CreatedAt })
                .SingleOrDefaultAsync(cancellationToken);

            if (existing is not null)
            {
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

            var message = new MessageEntity
            {
                // sender_account_id is NOT NULL — the actor's account
                // id is the stable identity of the event (RULE: stable
                // AccountId internally; the content carries display
                // names only, never login usernames).
                SenderAccountId = senderAccountId,
                Content = text,
                CreatedAt = DateTimeOffset.UtcNow,
                ConversationId = conversationId,
                OperationId = operationId,
                MessageType = "SYSTEM"
            };

            context.Messages.Add(message);

            try
            {
                await context.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException ex) when (IsUniqueViolation(ex))
            {
                // Lost a race against a concurrent retry with the
                // same operationId — re-read the winner's row.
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

    // ------------------------------------------------------------------
    // M6-T2d-2: atomic attachment message + metadata persistence
    // ------------------------------------------------------------------

    public async Task<AttachmentSendAuthorization> SaveAttachmentMessageAsync(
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
        await using var context =
            await _contextFactory.CreateDbContextAsync(cancellationToken);

        // Same transaction shape as SaveGroupMessageAsync (S4, approved
        // decision): the conversation-row lock, the membership
        // validation and the idempotent persist run in ONE transaction;
        // COMMIT is the authorization linearization point.
        // - GROUP: FOR SHARE on the live GROUP row — compatible with
        //   concurrent sends, conflicts with a revocation's FOR UPDATE.
        // - PRIVATE: FOR SHARE on the live PRIVATE row — the
        //   bidirectional block check already ran in the transfer
        //   server's final authorization immediately before this call;
        //   the block-vs-commit race is a documented limitation (task
        //   §10: no new locking policy without approval).
        await using IDbContextTransaction transaction =
            await context.Database.BeginTransactionAsync(cancellationToken);

        try
        {
            string conversationType = isGroupConversation ? "GROUP" : "PRIVATE";

            var lockedIds = await context.Database
                .SqlQuery<long>($@"
                    SELECT ""Id"" AS ""Value""
                    FROM conversations
                    WHERE ""Id"" = {conversationId}
                      AND ""type"" = {conversationType}
                      AND ""deleted_at"" IS NULL
                    FOR SHARE")
                .ToListAsync(cancellationToken);

            if (lockedIds.Count == 0)
            {
                await transaction.RollbackAsync(CancellationToken.None);
                return new AttachmentSendAuthorization(
                    AttachmentSendAuthorizationStatus.ConversationNotFound, null);
            }

            // Idempotency fast path FIRST (inside the transaction): a
            // retry with the same (sender, operationId) returns the
            // ORIGINAL row and SKIPS the membership check — the
            // original authorization wins (task §12).
            //
            // CONFLICT COMPARISON (M6 review finding 1): the logical
            // attachment identity is (original filename, content type,
            // size, sha256) — NOT the storage name, which is a PHYSICAL
            // identifier that legitimately differs between two uploads
            // of the same logical file (each upload gets a fresh
            // random storage id). An identical retry (same logical
            // content) must return Duplicate even when the storage
            // names differ; different content must be OperationConflict.
            var existing = await context.Messages
                .AsNoTracking()
                .Where(m =>
                    m.SenderAccountId == senderAccountId &&
                    m.OperationId == operationId)
                .Select(m => new
                {
                    m.Id,
                    m.ConversationId,
                    m.Content,
                    m.CreatedAt,
                    OriginalName = m.Attachments
                        .Select(a => a.OriginalName)
                        .FirstOrDefault(),
                    ContentType = m.Attachments
                        .Select(a => a.ContentType)
                        .FirstOrDefault(),
                    SizeBytes = m.Attachments
                        .Select(a => (long?)a.SizeBytes)
                        .FirstOrDefault(),
                    Sha256 = m.Attachments
                        .Select(a => a.Sha256)
                        .FirstOrDefault()
                })
                .SingleOrDefaultAsync(cancellationToken);

            if (existing is not null)
            {
                // An operationId identifies exactly ONE logical
                // operation. A retry reusing it for a DIFFERENT message
                // (different conversation or different logical file
                // content) is a conflict — never ACKed with the
                // original row.
                bool conflict =
                    (existing.ConversationId ?? conversationId) != conversationId ||
                    existing.OriginalName != originalFileName ||
                    existing.ContentType != contentType ||
                    existing.SizeBytes != sizeBytes ||
                    existing.Sha256 != sha256;

                await transaction.CommitAsync(cancellationToken);

                return new AttachmentSendAuthorization(
                    conflict
                        ? AttachmentSendAuthorizationStatus.OperationConflict
                        : AttachmentSendAuthorizationStatus.Duplicate,
                    new SavedAttachmentMessage(
                        existing.Id,
                        existing.ConversationId ?? conversationId,
                        senderAccountId,
                        existing.Content,
                        existing.CreatedAt,
                        WasDuplicate: true,
                        IsConflict: conflict));
            }

            // Membership validation INSIDE the authorization
            // transaction, AFTER the FOR SHARE lock (S4).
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
                return new AttachmentSendAuthorization(
                    AttachmentSendAuthorizationStatus.NotMember, null);
            }

            // M6-T3 Phase C: PRIVATE block re-check INSIDE the
            // authorization transaction, AFTER the FOR SHARE lock.
            // The transfer server's final authorization ran BEFORE
            // this transaction opened; a block that commits between
            // that check and this transaction's linearization point
            // is caught here. The FOR SHARE lock on the conversation
            // row serializes this read against BlockUserAsync's
            // FOR UPDATE on the same row (same approved S4 lock
            // ordering as the group revocation gate): whichever
            // transaction commits first wins — a block that commits
            // first makes this check fail; a persist that commits
            // first was authorized at its linearization point.
            if (!isGroupConversation && _isBlocked is not null)
            {
                // The canonical pair ids live on the conversations
                // columns user_low_id/user_high_id (shadow properties
                // — not mapped onto ConversationEntity).
                long? otherId = await context.Database
                    .SqlQuery<long?>($@"
                        SELECT CASE WHEN ""user_low_id"" = {senderAccountId}
                                    THEN ""user_high_id""
                                    ELSE ""user_low_id""
                               END AS ""Value""
                        FROM conversations
                        WHERE ""Id"" = {conversationId}")
                    .SingleOrDefaultAsync(cancellationToken);

                if (otherId is long other)
                {
                    bool blocked =
                        await _isBlocked(senderAccountId, other,
                            cancellationToken) ||
                        await _isBlocked(other, senderAccountId,
                            cancellationToken);

                    if (blocked)
                    {
                        await transaction.RollbackAsync(
                            CancellationToken.None);
                        return new AttachmentSendAuthorization(
                            AttachmentSendAuthorizationStatus.Blocked,
                            null);
                    }
                }
            }

            var message = new MessageEntity
            {
                SenderAccountId = senderAccountId,
                // The attachment message's content is its original
                // filename (metadata only — the file lives in storage).
                Content = originalFileName,
                CreatedAt = DateTimeOffset.UtcNow,
                ConversationId = conversationId,
                OperationId = operationId,
                MessageType = "ATTACHMENT",
                Attachments =
                [
                    new AttachmentEntity
                    {
                        OriginalName = originalFileName,
                        StorageName = storageName,
                        ContentType = contentType,
                        SizeBytes = sizeBytes,
                        Sha256 = sha256,
                        CreatedAt = DateTimeOffset.UtcNow
                    }
                ]
            };

            context.Messages.Add(message);

            try
            {
                await context.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException ex) when (IsUniqueViolation(ex))
            {
                // Lost a race against a concurrent retry with the same
                // operationId (UX_messages_sender_operation) or the
                // same storage name (UX_attachments_storage_name —
                // impossible for distinct uploads since storage names
                // are random, but handled fail-closed regardless).
                // Re-read the winner's row. Same logical-identity
                // conflict rule as the fast path above (review
                // finding 1): storage names may legitimately differ.
                var winner = await context.Messages
                    .AsNoTracking()
                    .Where(m =>
                        m.SenderAccountId == senderAccountId &&
                        m.OperationId == operationId)
                    .Select(m => new
                    {
                        m.Id,
                        m.ConversationId,
                        m.Content,
                        m.CreatedAt,
                        OriginalName = m.Attachments
                            .Select(a => a.OriginalName)
                            .FirstOrDefault(),
                        ContentType = m.Attachments
                            .Select(a => a.ContentType)
                            .FirstOrDefault(),
                        SizeBytes = m.Attachments
                            .Select(a => (long?)a.SizeBytes)
                            .FirstOrDefault(),
                        Sha256 = m.Attachments
                            .Select(a => a.Sha256)
                            .FirstOrDefault()
                    })
                    .SingleOrDefaultAsync(cancellationToken);

                if (winner is null)
                    throw;

                bool winnerConflict =
                    (winner.ConversationId ?? conversationId) != conversationId ||
                    winner.OriginalName != originalFileName ||
                    winner.ContentType != contentType ||
                    winner.SizeBytes != sizeBytes ||
                    winner.Sha256 != sha256;

                await transaction.CommitAsync(cancellationToken);

                return new AttachmentSendAuthorization(
                    winnerConflict
                        ? AttachmentSendAuthorizationStatus.OperationConflict
                        : AttachmentSendAuthorizationStatus.Duplicate,
                    new SavedAttachmentMessage(
                        winner.Id,
                        winner.ConversationId ?? conversationId,
                        senderAccountId,
                        winner.Content,
                        winner.CreatedAt,
                        WasDuplicate: true,
                        IsConflict: winnerConflict));
            }

            // COMMIT — the authorization linearization point. The
            // message and its attachment metadata become visible
            // together with the released FOR SHARE lock.
            await transaction.CommitAsync(cancellationToken);

            return new AttachmentSendAuthorization(
                AttachmentSendAuthorizationStatus.Saved,
                new SavedAttachmentMessage(
                    message.Id,
                    message.ConversationId!.Value,
                    message.SenderAccountId,
                    message.Content,
                    message.CreatedAt,
                    WasDuplicate: false));
        }
        catch
        {
            // Any failure before COMMIT leaves the messages and
            // attachments tables exactly as they were — no partial
            // state. The caller compensates by deleting the promoted
            // file (task §13.7).
            await transaction.RollbackAsync(CancellationToken.None);
            return new AttachmentSendAuthorization(
                AttachmentSendAuthorizationStatus.Failed, null);
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> GetReferencedAttachmentStorageNamesAsync(
        CancellationToken cancellationToken = default)
    {
        await using var context =
            await _contextFactory.CreateDbContextAsync(cancellationToken);

        // Every committed attachment metadata row's storage name.
        // Soft-deleted messages are INCLUDED: their files are still
        // referenced by a committed row (soft delete is recoverable
        // metadata state, not a deletion of the file) — the orphan
        // sweep must never delete a file a row points at.
        List<string> names = await context.Attachments
            .AsNoTracking()
            .Select(a => a.StorageName)
            .ToListAsync(cancellationToken);

        return names;
    }

    // ------------------------------------------------------------------
    // M6-T3 (NOTI-04): read cursors & unread counts
    // ------------------------------------------------------------------

    /// <inheritdoc />
    public async Task<MarkReadStatus> MarkConversationReadAsync(
        long conversationId,
        long accountId,
        long messageId,
        CancellationToken cancellationToken = default)
    {
        await using var context =
            await _contextFactory.CreateDbContextAsync(cancellationToken);

        await using IDbContextTransaction transaction =
            await context.Database.BeginTransactionAsync(cancellationToken);

        try
        {
            // FOR SHARE on the live conversation row: consistent with
            // the S4 send path. A concurrent membership revocation
            // (FOR UPDATE) blocks until this mark-read commits, so the
            // ACTIVE-membership check below cannot race a removal.
            var lockedIds = await context.Database
                .SqlQuery<long>($@"
                    SELECT ""Id"" AS ""Value""
                    FROM conversations
                    WHERE ""Id"" = {conversationId}
                      AND ""deleted_at"" IS NULL
                    FOR SHARE")
                .ToListAsync(cancellationToken);

            if (lockedIds.Count == 0)
            {
                await transaction.RollbackAsync(CancellationToken.None);
                return MarkReadStatus.ConversationNotFound;
            }

            // ACTIVE-membership validation INSIDE the transaction,
            // AFTER the lock: a client can never advance a read
            // cursor into a conversation it does not actively belong
            // to (former members and non-members are rejected).
            var membership = await context.ConversationMembers
                .Where(cm =>
                    cm.ConversationId == conversationId &&
                    cm.AccountId == accountId &&
                    cm.LeftAt == null)
                .Select(cm => new { cm.Id, cm.LastReadMessageId })
                .SingleOrDefaultAsync(cancellationToken);

            if (membership is null)
            {
                await transaction.RollbackAsync(CancellationToken.None);
                return MarkReadStatus.NotMember;
            }

            // Monotonic advance, evaluated ATOMICALLY in the UPDATE:
            // the cursor never regresses. Concurrent mark-read
            // requests serialize on the membership row — the highest
            // message id always wins regardless of arrival order; a
            // stale (lower) id is a no-op, not an error.
            int updated = await context.Database
                .ExecuteSqlAsync($@"
                    UPDATE conversation_members
                    SET last_read_message_id = {messageId}
                    WHERE ""Id"" = {membership.Id}
                      AND (last_read_message_id IS NULL
                           OR last_read_message_id < {messageId})",
                    cancellationToken);

            await transaction.CommitAsync(cancellationToken);

            return MarkReadStatus.Success;
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            return MarkReadStatus.Failed;
        }
    }

    /// <inheritdoc />
    public async Task<long?> GetUnreadCountAsync(
        long conversationId,
        long accountId,
        CancellationToken cancellationToken = default)
    {
        await using var context =
            await _contextFactory.CreateDbContextAsync(cancellationToken);

        // The caller's ACTIVE membership supplies both the
        // authorization (null ⇒ no active membership) and the read
        // cursor. The GROUP history boundary comes from the same row
        // (history_access_from) — messages predating the boundary are
        // never counted, matching the authorized history semantics.
        var membership = await context.ConversationMembers
            .AsNoTracking()
            .Where(cm =>
                cm.ConversationId == conversationId &&
                cm.AccountId == accountId &&
                cm.LeftAt == null)
            .Select(cm => new { cm.LastReadMessageId, cm.HistoryAccessFrom })
            .SingleOrDefaultAsync(cancellationToken);

        if (membership is null)
            return null;

        // Unread = authorized messages after the read cursor,
        // excluding the caller's own messages and soft-deleted rows
        // (SDD-017). The count is computed IN the database — no
        // full-history scan on the client and no per-message rows.
        // The conversation must still be live (a soft-deleted
        // conversation has no unread state).
        bool conversationLive = await context.Conversations
            .AsNoTracking()
            .AnyAsync(
                c => c.Id == conversationId && c.DeletedAt == null,
                cancellationToken);

        if (!conversationLive)
            return 0;

        var query = context.Messages
            .AsNoTracking()
            .Where(m =>
                m.ConversationId == conversationId &&
                m.DeletedAt == null &&
                m.SenderAccountId != accountId &&
                (membership.LastReadMessageId == null ||
                 m.Id > membership.LastReadMessageId.Value));

        if (membership.HistoryAccessFrom.HasValue)
        {
            DateTimeOffset boundary = membership.HistoryAccessFrom.Value;
            query = query.Where(m => m.CreatedAt >= boundary);
        }

        return await query.CountAsync(cancellationToken);
    }

    // ------------------------------------------------------------------
    // M7-01: message reactions
    // ------------------------------------------------------------------

    /// <summary>The legacy 6-emoji picker order (M7-01). These six
    /// keep their original summary ordering so existing clients and
    /// stored rows render exactly as before; every other catalog
    /// emoji follows in CLDR catalog order.</summary>
    public static readonly string[] LegacyReactionEmojis =
        { "👍", "❤️", "😂", "😮", "😢", "😡" };

    /// <summary>Catalog position of each supported reaction id —
    /// used to order summary counts deterministically (legacy six
    /// first, then CLDR catalog order; unknown ids sort last).</summary>
    private static readonly Dictionary<string, int> ReactionOrder =
        BuildReactionOrder();

    private static Dictionary<string, int> BuildReactionOrder()
    {
        var order = new Dictionary<string, int>(StringComparer.Ordinal);

        for (int i = 0; i < LegacyReactionEmojis.Length; i++)
            order[LegacyReactionEmojis[i]] = i;

        foreach (EmojiCatalog.EmojiEntry entry in EmojiCatalog.Entries)
            if (!order.ContainsKey(entry.ReactionId))
                order[entry.ReactionId] = order.Count;

        return order;
    }

    /// <summary>True when <paramref name="emoji"/> is a supported
    /// catalog reaction (exact, case-sensitive match of the canonical
    /// character sequence — skin tones, flags and ZWJ sequences are
    /// distinct reactions, never collapsed).</summary>
    public static bool IsReactionSupported(string? emoji)
        => EmojiCatalog.IsSupported(emoji);

    /// <inheritdoc />
    public async Task<ReactionSetStatus> SetReactionAsync(
        long conversationId,
        long messageId,
        long accountId,
        string? emoji,
        bool isGroup,
        CancellationToken cancellationToken = default)
    {
        // Normalize the desired state: null/whitespace = remove.
        string? desired = string.IsNullOrWhiteSpace(emoji) ? null : emoji.Trim();

        // Defense in depth: the handler validates the emoji first
        // (invalid_request); the repository never persists anything
        // outside the packaged catalog. Whole sequences are matched
        // exactly — no per-character handling, no normalization
        // beyond the catalog's own canonical form.
        if (desired is not null && !IsReactionSupported(desired))
            return ReactionSetStatus.Failed;

        await using var context =
            await _contextFactory.CreateDbContextAsync(cancellationToken);

        await using IDbContextTransaction transaction =
            await context.Database.BeginTransactionAsync(cancellationToken);

        try
        {
            // FOR SHARE on the live conversation row: consistent with
            // the S4 send path — a concurrent delete/revocation blocks
            // until this transaction commits.
            var lockedIds = await context.Database
                .SqlQuery<long>($@"
                    SELECT ""Id"" AS ""Value""
                    FROM conversations
                    WHERE ""Id"" = {conversationId}
                      AND ""deleted_at"" IS NULL
                    FOR SHARE")
                .ToListAsync(cancellationToken);

            if (lockedIds.Count == 0)
                return await RollbackAsync(transaction,
                    ReactionSetStatus.ConversationNotFound);

            // ACTIVE membership INSIDE the transaction, AFTER the lock.
            var membership = await context.ConversationMembers
                .Where(cm =>
                    cm.ConversationId == conversationId &&
                    cm.AccountId == accountId &&
                    cm.LeftAt == null)
                .Select(cm => new { cm.HistoryAccessFrom })
                .SingleOrDefaultAsync(cancellationToken);

            if (membership is null)
                return await RollbackAsync(transaction, ReactionSetStatus.NotMember);

            // The target message: must be live, belong to THIS
            // conversation, and not be a SYSTEM row (reactions on
            // durable group event records are not allowed).
            // M7-02: a RECALLED message also rejects every reaction —
            // the placeholder cannot be reacted to, and a late
            // reaction push must never resurrect a badge on it.
            var message = await context.Messages
                .Where(m =>
                    m.Id == messageId &&
                    m.ConversationId == conversationId &&
                    m.DeletedAt == null &&
                    m.RecalledAt == null &&
                    m.MessageType != "SYSTEM")
                .Select(m => new { m.Id, m.CreatedAt })
                .SingleOrDefaultAsync(cancellationToken);

            if (message is null)
                return await RollbackAsync(transaction,
                    ReactionSetStatus.MessageNotFound);

            // Visible-range enforcement (reuse the history rules):
            // - per-user hide boundary (Round 7.4): messages with
            //   Id <= the boundary are permanently hidden from this
            //   caller;
            // - GROUP: the membership's history_access_from boundary
            //   (created_at >= boundary, inclusive — M5-T3-D02).
            var memberRow = await context.ConversationMembers
                .Where(cm =>
                    cm.ConversationId == conversationId &&
                    cm.AccountId == accountId &&
                    cm.LeftAt == null)
                .Select(cm => new { cm.LastReadMessageId, cm.HistoryAccessFrom })
                .SingleOrDefaultAsync(cancellationToken);

            long? hideBoundary = await context.ConversationHides
                .Where(h => h.ConversationId == conversationId && h.UserId == accountId)
                .Select(h => h.LastHiddenMessageId)
                .SingleOrDefaultAsync(cancellationToken);

            if (hideBoundary.HasValue && messageId <= hideBoundary.Value)
                return await RollbackAsync(transaction,
                    ReactionSetStatus.MessageNotFound);

            // M7-02: a message the caller hid for themselves is no
            // longer visible to them — reacting to it is rejected
            // (the caller cannot see the message to react to).
            bool hiddenForCaller = await context.MessageDeletions
                .AnyAsync(d => d.MessageId == messageId && d.UserId == accountId,
                    cancellationToken);

            if (hiddenForCaller)
                return await RollbackAsync(transaction,
                    ReactionSetStatus.MessageNotFound);

            if (isGroup && memberRow is not null &&
                memberRow.HistoryAccessFrom.HasValue &&
                message.CreatedAt < memberRow.HistoryAccessFrom.Value)
            {
                return await RollbackAsync(transaction,
                    ReactionSetStatus.MessageNotFound);
            }

            if (desired is null)
            {
                // REMOVE: idempotent delete — a no-op when the caller
                // has no reaction row.
                await context.MessageReactions
                    .Where(r => r.MessageId == messageId && r.UserId == accountId)
                    .ExecuteDeleteAsync(cancellationToken);
            }
            else
            {
                // SET/REPLACE: atomic upsert on the composite PK
                // (message_id, user_id). Two concurrent sessions of the
                // same account serialize on the PK — exactly one row
                // survives, counts can never inflate.
                await context.Database.ExecuteSqlAsync($@"
                    INSERT INTO message_reactions (message_id, user_id, emoji, created_at)
                    VALUES ({messageId}, {accountId}, {desired}, NOW())
                    ON CONFLICT (message_id, user_id)
                    DO UPDATE SET emoji = EXCLUDED.emoji, created_at = NOW()",
                    cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
            return ReactionSetStatus.Success;
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            return ReactionSetStatus.Failed;
        }
    }

    /// <summary>Rolls back and returns the given outcome (keeps the
    /// happy path free of repeated rollback boilerplate).</summary>
    private static async Task<ReactionSetStatus> RollbackAsync(
        IDbContextTransaction transaction,
        ReactionSetStatus status)
    {
        await transaction.RollbackAsync(CancellationToken.None);
        return status;
    }

    /// <inheritdoc />
    public async Task<Dictionary<long, ReactionSummary>> GetReactionSummariesAsync(
        IReadOnlyList<long> messageIds,
        long viewerAccountId,
        CancellationToken cancellationToken = default)
    {
        var result = new Dictionary<long, ReactionSummary>();

        if (messageIds.Count == 0)
            return result;

        await using var context =
            await _contextFactory.CreateDbContextAsync(cancellationToken);

        // M7-02: recalled messages expose NO reaction summary (the
        // badge is hidden completely) — filter them out in the same
        // single query.
        var recalledIds = await context.Messages
            .AsNoTracking()
            .Where(m => messageIds.Contains(m.Id) && m.RecalledAt != null)
            .Select(m => m.Id)
            .ToListAsync(cancellationToken);

        var visibleIds = recalledIds.Count > 0
            ? messageIds.Where(id => !recalledIds.Contains(id)).ToList()
            : messageIds;

        if (visibleIds.Count == 0)
            return result;

        var rows = await context.MessageReactions
            .AsNoTracking()
            .Where(r => visibleIds.Contains(r.MessageId))
            .Select(r => new { r.MessageId, r.UserId, r.Emoji })
            .ToListAsync(cancellationToken);

        foreach (var group in rows.GroupBy(r => r.MessageId))
        {
            // Counts for the emojis actually present, ordered legacy
            // six first then CLDR catalog order (unknown ids last) —
            // never a scan of all 3,781 catalog entries per message.
            var counts = group
                .GroupBy(r => r.Emoji)
                .Select(g => new ReactionCountEntry(g.Key, g.Count()))
                .OrderBy(c => ReactionOrder.TryGetValue(
                    c.Emoji, out int i) ? i : int.MaxValue)
                .ThenBy(c => c.Emoji, StringComparer.Ordinal)
                .ToList();

            string? viewerEmoji = group
                .Where(r => r.UserId == viewerAccountId)
                .Select(r => (string?)r.Emoji)
                .FirstOrDefault();

            result[group.Key] = new ReactionSummary(counts, viewerEmoji);
        }

        return result;
    }

    /// <inheritdoc />
    public async Task<MessageDeletionOutcome> DeleteMessagesAsync(
        long conversationId,
        IReadOnlyList<long> messageIds,
        long accountId,
        bool forEveryone,
        bool isGroup,
        CancellationToken cancellationToken = default)
    {
        // Deduplicate (the handler also dedups; defense in depth) and
        // keep a stable order for the outcome.
        List<long> ids = messageIds.Distinct().ToList();

        if (ids.Count == 0)
            return MessageDeletionOutcome.Failure(MessageDeletionStatus.MessageNotFound);

        await using var context =
            await _contextFactory.CreateDbContextAsync(cancellationToken);

        await using IDbContextTransaction transaction =
            await context.Database.BeginTransactionAsync(cancellationToken);

        try
        {
            // FOR SHARE on the live conversation row (same shape as
            // SetReactionAsync): a concurrent delete/revocation blocks
            // until this transaction commits.
            var lockedIds = await context.Database
                .SqlQuery<long>($@"
                    SELECT ""Id"" AS ""Value""
                    FROM conversations
                    WHERE ""Id"" = {conversationId}
                      AND ""deleted_at"" IS NULL
                    FOR SHARE")
                .ToListAsync(cancellationToken);

            if (lockedIds.Count == 0)
                return await RollbackDeletionAsync(transaction,
                    MessageDeletionStatus.ConversationNotFound);

            // ACTIVE membership INSIDE the transaction, AFTER the lock.
            var membership = await context.ConversationMembers
                .Where(cm =>
                    cm.ConversationId == conversationId &&
                    cm.AccountId == accountId &&
                    cm.LeftAt == null)
                .Select(cm => new { cm.HistoryAccessFrom })
                .SingleOrDefaultAsync(cancellationToken);

            if (membership is null)
                return await RollbackDeletionAsync(transaction,
                    MessageDeletionStatus.NotMember);

            // Validate the COMPLETE batch before writing anything
            // (atomicity): every target must be live, belong to THIS
            // conversation, not be a SYSTEM row, and be within the
            // caller's visible range.
            var memberRow = await context.ConversationMembers
                .Where(cm =>
                    cm.ConversationId == conversationId &&
                    cm.AccountId == accountId &&
                    cm.LeftAt == null)
                .Select(cm => new { cm.HistoryAccessFrom })
                .SingleOrDefaultAsync(cancellationToken);

            long? hideBoundary = await context.ConversationHides
                .Where(h => h.ConversationId == conversationId && h.UserId == accountId)
                .Select(h => h.LastHiddenMessageId)
                .SingleOrDefaultAsync(cancellationToken);

            var targets = await context.Messages
                .Where(m => ids.Contains(m.Id) &&
                            m.ConversationId == conversationId &&
                            m.DeletedAt == null &&
                            m.MessageType != "SYSTEM")
                .Select(m => new { m.Id, m.SenderAccountId, m.CreatedAt })
                .ToListAsync(cancellationToken);

            // Every requested id must resolve — a missing/foreign/
            // soft-deleted/SYSTEM target rejects the WHOLE batch.
            if (targets.Count != ids.Count)
                return await RollbackDeletionAsync(transaction,
                    MessageDeletionStatus.MessageNotFound);

            foreach (var target in targets)
            {
                // Per-user hide boundary (Round 7.4).
                if (hideBoundary.HasValue && target.Id <= hideBoundary.Value)
                    return await RollbackDeletionAsync(transaction,
                        MessageDeletionStatus.MessageNotFound);

                // GROUP: history_access_from boundary (inclusive).
                if (isGroup && memberRow is not null &&
                    memberRow.HistoryAccessFrom.HasValue &&
                    target.CreatedAt < memberRow.HistoryAccessFrom.Value)
                {
                    return await RollbackDeletionAsync(transaction,
                        MessageDeletionStatus.MessageNotFound);
                }

                // Recall authorization: ONLY the original sender may
                // recall. Mixed-owner batches are rejected completely —
                // never silently downgraded to a per-user hide.
                if (forEveryone && target.SenderAccountId != accountId)
                    return await RollbackDeletionAsync(transaction,
                        MessageDeletionStatus.Forbidden);
            }

            DateTimeOffset now = DateTimeOffset.UtcNow;

            if (forEveryone)
            {
                // RECALL: mark in place. Idempotent — an already
                // recalled target keeps its original recalled_at (the
                // UPDATE only touches live rows; repeating an applied
                // deletion never corrupts state or re-fires events).
                await context.Messages
                    .Where(m => ids.Contains(m.Id) &&
                                m.ConversationId == conversationId &&
                                m.DeletedAt == null &&
                                m.RecalledAt == null)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(m => m.RecalledAt, now),
                        cancellationToken);
            }
            else
            {
                // HIDE FOR ME: one message_deletions row per (message,
                // caller). ON CONFLICT DO NOTHING — an already-hidden
                // target is a no-op (idempotent retry). The shared
                // message, reactions and attachments are untouched.
                // The id list is interpolated as a parameter list
                // (ids are longs from a bounded, validated batch —
                // never raw strings).
                var idParams = ids.Select((id, i) =>
                    (Placeholder: FormattableString.Invariant($"{{{i}}}"), Value: id)).ToList();

                var idPlaceholders = string.Join(", ",
                    idParams.Select(p => p.Placeholder));

                var sql = FormattableStringFactory.Create(                    $@"
                    INSERT INTO message_deletions (message_id, user_id, deleted_at)
                    SELECT m.""Id"", {{0}}, {{1}}
                    FROM messages m
                    WHERE m.""Id"" IN ({idPlaceholders})
                    ON CONFLICT (message_id, user_id) DO NOTHING",
                    new object[2] { accountId, now }
                        .Concat(idParams.Select(p => (object)p.Value))
                        .ToArray());

                await context.Database.ExecuteSqlAsync(sql, cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);

            // All requested ids are now in the deleted state (already-
            // applied ones included) — retries report the same set.
            return new MessageDeletionOutcome(MessageDeletionStatus.Success, ids);
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            return MessageDeletionOutcome.Failure(MessageDeletionStatus.Failed);
        }
    }

    /// <summary>Rolls back and returns a deletion failure outcome
    /// (keeps the happy path free of repeated rollback
    /// boilerplate).</summary>
    private static async Task<MessageDeletionOutcome> RollbackDeletionAsync(
        IDbContextTransaction transaction,
        MessageDeletionStatus status)
    {
        await transaction.RollbackAsync(CancellationToken.None);
        return MessageDeletionOutcome.Failure(status);
    }

    /// <inheritdoc />
    public async Task<HashSet<long>> GetHiddenOrRecalledMessageIdsAsync(
        IReadOnlyList<long> messageIds,
        long viewerAccountId,
        CancellationToken cancellationToken = default)
    {
        var result = new HashSet<long>();

        if (messageIds.Count == 0)
            return result;

        await using var context =
            await _contextFactory.CreateDbContextAsync(cancellationToken);

        // One batched query for the whole page — never N+1. A message
        // is invisible-as-live for this viewer when EITHER a per-user
        // deletion row exists OR the row was recalled.
        var hidden = await context.Messages
            .AsNoTracking()
            .Where(m => messageIds.Contains(m.Id) &&
                        (m.RecalledAt != null ||
                         context.MessageDeletions.Any(d =>
                             d.MessageId == m.Id && d.UserId == viewerAccountId)))
            .Select(m => m.Id)
            .ToListAsync(cancellationToken);

        foreach (long id in hidden)
            result.Add(id);

        return result;
    }
}
