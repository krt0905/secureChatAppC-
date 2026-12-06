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
