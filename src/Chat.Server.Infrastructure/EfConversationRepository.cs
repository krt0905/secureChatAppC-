using Chat.Server.Core;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Chat.Server.Infrastructure;

/// <summary>
/// EF Core implementation of <see cref="IConversationRepository"/>
/// (M4-T5). Operates on the existing conversations /
/// conversation_members tables (M2-T2 schema) — no schema changes.
///
/// Uniqueness of the PRIVATE conversation per unordered user pair is
/// enforced by the database:
/// - CK_conversations_canonical_pair forces PRIVATE rows into
///   canonical order (user_low_id &lt; user_high_id, both non-null);
/// - UX_conversations_private_pair (unique, filtered
///   type = 'PRIVATE') guarantees one row per unordered pair.
///
/// Concurrency: two simultaneous find-or-create calls for the same
/// pair race on the unique index. The loser catches the 23505
/// violation and re-reads the winner's row, so both callers observe
/// the SAME conversation — the race is resolved, never surfaced as
/// an error (unless the winner's row disappears, which cannot happen
/// while messages reference it).
/// </summary>
public sealed class EfConversationRepository : IConversationRepository
{
    private const string TypePrivate = "PRIVATE";
    private const string RoleMember = "MEMBER";

    private readonly IDbContextFactory<ChatDbContext> _contextFactory;

    public EfConversationRepository(
        IDbContextFactory<ChatDbContext> contextFactory)
    {
        _contextFactory = contextFactory;
    }

    public async Task<(PrivateConversationStatus Status, PrivateConversation? Conversation)>
        FindOrCreatePrivateAsync(
            long userA,
            long userB,
            CancellationToken cancellationToken = default)
    {
        if (userA == userB)
            return (PrivateConversationStatus.SelfConversation, null);

        long low = Math.Min(userA, userB);
        long high = Math.Max(userA, userB);

        // Fast path: the conversation already exists.
        PrivateConversation? existing = await FindPrivateAsync(
            userA, userB, cancellationToken);

        if (existing is not null)
            return (PrivateConversationStatus.Found, existing);

        await using var context =
            await _contextFactory.CreateDbContextAsync(cancellationToken);

        var conversation = new ConversationEntity
        {
            Type = TypePrivate,
            CreatedByAccountId = userA,
            CreatedAt = DateTimeOffset.UtcNow
        };
        context.Entry(conversation).Property("UserLowId").CurrentValue = low;
        context.Entry(conversation).Property("UserHighId").CurrentValue = high;

        context.Conversations.Add(conversation);
        context.ConversationMembers.Add(new ConversationMemberEntity
        {
            Conversation = conversation,
            AccountId = userA,
            Role = RoleMember,
            JoinedAt = DateTimeOffset.UtcNow
        });
        context.ConversationMembers.Add(new ConversationMemberEntity
        {
            Conversation = conversation,
            AccountId = userB,
            Role = RoleMember,
            JoinedAt = DateTimeOffset.UtcNow
        });

        try
        {
            // Conversation + both memberships commit atomically: a
            // conversation without both members would break the
            // participant-authorization invariant.
            await context.SaveChangesAsync(cancellationToken);

            return (PrivateConversationStatus.Created, new PrivateConversation(
                conversation.Id, low, high));
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            // Lost the race: a concurrent call created the pair's
            // conversation first. Re-read the winner's row so both
            // callers return the SAME conversation id.
            PrivateConversation? winner = await FindPrivateAsync(
                userA, userB, cancellationToken);

            return winner is not null
                ? (PrivateConversationStatus.Found, winner)
                : (PrivateConversationStatus.ConcurrencyConflict, null);
        }
    }

    public async Task<PrivateConversation?> FindPrivateAsync(
        long userA,
        long userB,
        CancellationToken cancellationToken = default)
    {
        if (userA == userB)
            return null;

        long low = Math.Min(userA, userB);
        long high = Math.Max(userA, userB);

        await using var context =
            await _contextFactory.CreateDbContextAsync(cancellationToken);

        var row = await context.Conversations
            .AsNoTracking()
            .Where(c =>
                c.Type == TypePrivate &&
                c.DeletedAt == null &&
                EF.Property<long?>(c, "UserLowId") == low &&
                EF.Property<long?>(c, "UserHighId") == high)
            .Select(c => new { c.Id })
            .SingleOrDefaultAsync(cancellationToken);

        return row is null
            ? null
            : new PrivateConversation(row.Id, low, high);
    }

    public async Task<PrivateConversation?> FindPrivateByIdAsync(
        long conversationId,
        CancellationToken cancellationToken = default)
    {
        await using var context =
            await _contextFactory.CreateDbContextAsync(cancellationToken);

        var row = await context.Conversations
            .AsNoTracking()
            .Where(c =>
                c.Id == conversationId &&
                c.Type == TypePrivate &&
                c.DeletedAt == null)
            .Select(c => new
            {
                c.Id,
                Low = EF.Property<long?>(c, "UserLowId"),
                High = EF.Property<long?>(c, "UserHighId")
            })
            .SingleOrDefaultAsync(cancellationToken);

        return row is null || row.Low is null || row.High is null
            ? null
            : new PrivateConversation(row.Id, row.Low.Value, row.High.Value);
    }

    public async Task<bool> IsParticipantAsync(
        long conversationId,
        long accountId,
        CancellationToken cancellationToken = default)
    {
        await using var context =
            await _contextFactory.CreateDbContextAsync(cancellationToken);

        return await context.ConversationMembers
            .AsNoTracking()
            .AnyAsync(
                cm => cm.ConversationId == conversationId &&
                      cm.AccountId == accountId &&
                      cm.LeftAt == null,
                cancellationToken);
    }

    public async Task<string?> GetOtherMemberUsernameAsync(
        long conversationId,
        long accountId,
        CancellationToken cancellationToken = default)
    {
        await using var context =
            await _contextFactory.CreateDbContextAsync(cancellationToken);

        return await context.ConversationMembers
            .AsNoTracking()
            .Where(cm =>
                cm.ConversationId == conversationId &&
                cm.AccountId != accountId &&
                cm.LeftAt == null)
            .Select(cm => cm.Account.Username)
            .FirstOrDefaultAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<ConversationSummary>>
        ListPrivateConversationsAsync(
            long accountId,
            CancellationToken cancellationToken = default)
    {
        await using var context =
            await _contextFactory.CreateDbContextAsync(cancellationToken);

        // One row per PRIVATE conversation where the caller is an
        // ACTIVE member. The other participant is the active member
        // whose AccountId differs from the caller (a PRIVATE
        // conversation has exactly two active members; the canonical
        // pair columns guarantee they are distinct users).
        //
        // Last message: the newest non-deleted message of the
        // conversation (any sender). Conversations without messages
        // still appear — preview and timestamp stay null and the row
        // sorts by the conversation's creation time.
        //
        // Ordering: most recent activity first — last message time
        // when one exists, otherwise conversation creation time.
        // Blocking is deliberately NOT a filter here (M4-T6 rule 9):
        // a blocked conversation remains listed; only new sends are
        // rejected by the bidirectional block policy.
        List<ConversationSummary> rows = await context.Conversations
            .AsNoTracking()
            .Where(c =>
                c.Type == TypePrivate &&
                c.DeletedAt == null &&
                c.Members.Any(m =>
                    m.AccountId == accountId && m.LeftAt == null) &&
                // Round 6 (D05/D06): per-user hide. A conversation the
                // caller hid stays out of THEIR list until a NEW live
                // message arrives — then it reappears naturally. Other
                // participants are never affected (the hide row is per
                // (conversation, user)).
                //
                // Round 7.4: the reappearance comparison uses the SAME
                // deletion boundary as history visibility (newest live
                // message Id > last_hidden_message_id) so a message can
                // never cause reappearance while remaining invisible in
                // history, or vice versa. Legacy rows (NULL boundary)
                // keep the Round 6 timestamp comparison.
                !context.ConversationHides.Any(h =>
                    h.UserId == accountId &&
                    h.ConversationId == c.Id &&
                    (h.LastHiddenMessageId == null
                        ? !context.Messages.Any(msg =>
                            msg.ConversationId == c.Id &&
                            msg.DeletedAt == null &&
                            msg.CreatedAt > h.HiddenAt)
                        : !context.Messages.Any(msg =>
                            msg.ConversationId == c.Id &&
                            msg.DeletedAt == null &&
                            msg.Id > h.LastHiddenMessageId))))
            .Select(c => new ConversationSummary(
                c.Id,
                c.Members
                    .Where(m => m.AccountId != accountId && m.LeftAt == null)
                    .Select(m => m.AccountId)
                    .FirstOrDefault(),
                c.Members
                    .Where(m => m.AccountId != accountId && m.LeftAt == null)
                    .Select(m => m.Account.Username)
                    .FirstOrDefault() ?? "",
                c.Members
                    .Where(m => m.AccountId != accountId && m.LeftAt == null)
                    .Select(m => m.AccountId)
                    .Select(otherId => context.UserProfiles
                        .Where(p => p.UserId == otherId)
                        .Select(p => p.DisplayName)
                        .FirstOrDefault())
                    .FirstOrDefault() ?? "",
                c.Members
                    .Where(m => m.AccountId != accountId && m.LeftAt == null)
                    .Select(m => m.AccountId)
                    .Select(otherId => context.UserProfiles
                        .Where(p => p.UserId == otherId)
                        .Select(p => p.AvatarPath)
                        .FirstOrDefault())
                    .FirstOrDefault(),
                // ConversationEntity has no Messages navigation; the
                // last message is a correlated subquery on
                // context.Messages by ConversationId (newest live row).
                context.Messages
                    .Where(m => m.ConversationId == c.Id && m.DeletedAt == null)
                    .OrderByDescending(m => m.Id)
                    .Select(m => m.Content)
                    .FirstOrDefault(),
                context.Messages
                    .Where(m => m.ConversationId == c.Id && m.DeletedAt == null)
                    .OrderByDescending(m => m.Id)
                    .Select(m => m.CreatedAt)
                    .FirstOrDefault()))
            .ToListAsync(cancellationToken);

        return rows
            // FirstOrDefault over the non-nullable CreatedAt column
            // yields default(DateTimeOffset) (0001-01-01) for
            // conversations without messages, not null — normalize it
            // so the contract's nullable timestamp stays null.
            .Select(r => r.LastMessageAtUtc == default(DateTimeOffset)
                ? r with { LastMessageAtUtc = null }
                : r)
            .OrderByDescending(r => r.LastMessageAtUtc)
            .ThenByDescending(r => r.ConversationId)
            .ToList();
    }

    /// <inheritdoc />
    public async Task<AttachmentMessageScope?> FindAttachmentMessageScopeAsync(
        long messageId,
        CancellationToken cancellationToken = default)
    {
        await using var context =
            await _contextFactory.CreateDbContextAsync(cancellationToken);

        // M6-T2d-1: resolve the attachment's conversation scope
        // server-side. The message must be live (deleted_at IS NULL),
        // carry at least one attachment row and belong to a live
        // conversation. The canonical PRIVATE pair ids come from the
        // conversation row (null for GROUP). The storage name is the
        // server-generated attachments.storage_name — never client
        // input.
        //
        // M7-02: a RECALLED message never authorizes a download —
        // the scope resolves to null (generic attachment_not_found),
        // so both the token-issuance and the transfer-start checks
        // reject it. The stored file itself is NOT deleted (it may
        // be referenced by other rows / retention policy).
        return await context.Messages
            .AsNoTracking()
            .Where(m =>
                m.Id == messageId &&
                m.DeletedAt == null &&
                m.RecalledAt == null &&
                m.ConversationId != null &&
                m.Conversation!.DeletedAt == null &&
                m.Attachments.Any())
            .Select(m => new AttachmentMessageScope(
                m.Id,
                m.ConversationId!.Value,
                m.Conversation!.Type,
                // Canonical pair columns are shadow properties on
                // ConversationEntity (mapped in ChatDbContext).
                EF.Property<long?>(m.Conversation!, "UserLowId"),
                EF.Property<long?>(m.Conversation!, "UserHighId"),
                m.CreatedAt,
                m.Attachments
                    .OrderBy(a => a.Id)
                    .Select(a => a.StorageName)
                    .First()))
            .FirstOrDefaultAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<bool> HideConversationAsync(
        long conversationId,
        long accountId,
        CancellationToken cancellationToken = default)
    {
        await using var context =
            await _contextFactory.CreateDbContextAsync(cancellationToken);

        // The caller must be an ACTIVE member of a live conversation.
        // This is authorization, not a lookup shortcut: hiding is
        // per-user, so a non-member must never be able to create a
        // hide row for a conversation they cannot see.
        bool isMember = await context.ConversationMembers
            .AsNoTracking()
            .AnyAsync(m =>
                m.ConversationId == conversationId &&
                m.AccountId == accountId &&
                m.LeftAt == null &&
                m.Conversation!.DeletedAt == null,
                cancellationToken);

        if (!isMember)
            return false;

        DateTimeOffset now = DateTimeOffset.UtcNow;

        // Round 7.4: the deletion boundary is the id of the newest
        // live message in the conversation AT HIDE TIME. Message.Id
        // is a PostgreSQL IDENTITY assigned on INSERT inside the send
        // transaction, so any message committed before this read has
        // a strictly smaller Id — the boundary is a safe cut. A
        // message whose INSERT commits AFTER this read (concurrent
        // send) gets a LARGER Id and stays visible, which is the
        // approved semantics (a message sent while deleting is "new").
        long? newestMessageId = await context.Messages
            .AsNoTracking()
            .Where(m => m.ConversationId == conversationId &&
                        m.DeletedAt == null)
            .OrderByDescending(m => m.Id)
            .Select(m => (long?)m.Id)
            .FirstOrDefaultAsync(cancellationToken);

        // Upsert: hiding an already-hidden conversation ADVANCES the
        // boundary (never moves it backward — Round 7.4 H16). The
        // composite PK (conversation_id, user_id) makes the race
        // between two concurrent hides of the same pair harmless —
        // the loser retries the update path.
        ConversationHideEntity? existing = await context.ConversationHides
            .FirstOrDefaultAsync(h =>
                h.ConversationId == conversationId &&
                h.UserId == accountId,
                cancellationToken);

        if (existing is not null)
        {
            existing.HiddenAt = now;
            if (newestMessageId.HasValue &&
                (!existing.LastHiddenMessageId.HasValue ||
                 newestMessageId.Value > existing.LastHiddenMessageId.Value))
            {
                existing.LastHiddenMessageId = newestMessageId;
            }
        }
        else
        {
            context.ConversationHides.Add(new ConversationHideEntity
            {
                ConversationId = conversationId,
                UserId = accountId,
                HiddenAt = now,
                LastHiddenMessageId = newestMessageId
            });
        }

        try
        {
            await context.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            // Concurrent hide of the same (conversation, user) pair:
            // the row already exists, which is the desired end state.
            return true;
        }
    }

    /// <inheritdoc />
    public async Task<long?> GetHideBoundaryAsync(
        long conversationId,
        long accountId,
        CancellationToken cancellationToken = default)
    {
        await using var context =
            await _contextFactory.CreateDbContextAsync(cancellationToken);

        // NULL boundary = legacy row (pre-Round 7.4) or no hide row at
        // all: no history filtering for this caller (safe default —
        // never silently hides more than the legacy behavior).
        return await context.ConversationHides
            .AsNoTracking()
            .Where(h => h.ConversationId == conversationId &&
                        h.UserId == accountId)
            .Select(h => h.LastHiddenMessageId)
            .FirstOrDefaultAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<bool> IsMessageHiddenForUserAsync(
        long messageId,
        long accountId,
        CancellationToken cancellationToken = default)
    {
        await using var context =
            await _contextFactory.CreateDbContextAsync(cancellationToken);

        // M7-02: per-message per-user hiding (message_deletions).
        return await context.MessageDeletions
            .AsNoTracking()
            .AnyAsync(d => d.MessageId == messageId && d.UserId == accountId,
                cancellationToken);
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
            if (current is PostgresException pg &&
                pg.SqlState == "23505")
            {
                return true;
            }
        }

        return false;
    }
}
