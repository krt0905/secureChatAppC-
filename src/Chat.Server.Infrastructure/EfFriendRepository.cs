using Chat.Server.Core.Friends;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Chat.Server.Infrastructure;

/// <summary>
/// EF Core implementation of <see cref="IFriendRepository"/> (M4-T2).
/// Operates on the existing friend_requests / friendships tables
/// (M2-T3 schema). Follows the per-operation DbContext pattern of the
/// other repositories.
///
/// Concurrency: unordered PENDING-pair uniqueness relies on the
/// PostgreSQL partial EXPRESSION index UX_friend_requests_pending_pair
/// (LEAST/GREATEST WHERE status = 'PENDING'). A race between two
/// simultaneous sends surfaces as a unique-violation DbUpdateException
/// and is mapped to ConcurrencyConflict — never to silent data loss.
///
/// Accept atomicity: status update + friendship insert happen in ONE
/// ChatDbContext/transaction (requirement 6) — a failure in either
/// write rolls back both.
/// </summary>
public sealed class EfFriendRepository : IFriendRepository
{
    /// <summary>Cooldown after a rejection before the same sender may
    /// request the same receiver again (SRS FRIEND rule; approved
    /// decision "rejected request 24-hour cooldown").</summary>
    public static readonly TimeSpan RejectionCooldown = TimeSpan.FromHours(24);

    private const string StatusPending = "PENDING";
    private const string StatusAccepted = "ACCEPTED";
    private const string StatusRejected = "REJECTED";

    private readonly IDbContextFactory<ChatDbContext> _contextFactory;

    public EfFriendRepository(
        IDbContextFactory<ChatDbContext> contextFactory)
    {
        _contextFactory = contextFactory;
    }

    public async Task<FriendRequestSendStatus> SendRequestAsync(
        long senderId,
        long receiverId,
        CancellationToken cancellationToken = default)
    {
        if (senderId == receiverId)
            return FriendRequestSendStatus.SelfRequest;

        await using var context =
            await _contextFactory.CreateDbContextAsync(cancellationToken);

        // Existing friendship blocks new requests (rule 7 inverse).
        bool friends = await AreFriendsTrackedAsync(
            context, senderId, receiverId, cancellationToken);
        if (friends)
            return FriendRequestSendStatus.AlreadyFriends;

        // Any PENDING request between the pair in EITHER direction
        // blocks a new one (rules 3 and 4; no auto-accept).
        bool pending = await context.FriendRequests
            .AnyAsync(fr =>
                fr.Status == StatusPending &&
                ((fr.SenderId == senderId && fr.ReceiverId == receiverId) ||
                 (fr.SenderId == receiverId && fr.ReceiverId == senderId)),
                cancellationToken);

        if (pending)
            return FriendRequestSendStatus.DuplicatePending;

        // 24-hour cooldown: the most recent REJECTED request from this
        // sender to this receiver must be older than the cooldown.
        DateTimeOffset? lastRejectedAt = await context.FriendRequests
            .Where(fr =>
                fr.SenderId == senderId &&
                fr.ReceiverId == receiverId &&
                fr.Status == StatusRejected &&
                fr.ReviewedAt != null)
            .OrderByDescending(fr => fr.ReviewedAt)
            .Select(fr => fr.ReviewedAt)
            .FirstOrDefaultAsync(cancellationToken);

        if (lastRejectedAt is not null &&
            DateTimeOffset.UtcNow - lastRejectedAt.Value < RejectionCooldown)
        {
            return FriendRequestSendStatus.Cooldown;
        }

        // Directional fields are preserved: sender stays sender,
        // receiver stays receiver (requirement 9).
        var request = new FriendRequestEntity
        {
            SenderId = senderId,
            ReceiverId = receiverId,
            Status = StatusPending,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };

        context.FriendRequests.Add(request);

        try
        {
            await context.SaveChangesAsync(cancellationToken);
            return FriendRequestSendStatus.Created;
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            // Lost a race against a concurrent PENDING insert for the
            // same unordered pair (expression index).
            return FriendRequestSendStatus.ConcurrencyConflict;
        }
    }

    public async Task<IReadOnlyList<FriendRequestSummary>> ListIncomingAsync(
        long receiverId,
        CancellationToken cancellationToken = default)
    {
        await using var context =
            await _contextFactory.CreateDbContextAsync(cancellationToken);

        List<FriendRequestSummary> rows = await context.FriendRequests
            .AsNoTracking()
            .Where(fr => fr.ReceiverId == receiverId && fr.Status == StatusPending)
            .OrderBy(fr => fr.CreatedAt)
            .ThenBy(fr => fr.Id)
            .Select(fr => new FriendRequestSummary(
                fr.Id,
                fr.SenderId,
                fr.Sender.Username,
                context.UserProfiles
                    .Where(p => p.UserId == fr.SenderId)
                    .Select(p => p.DisplayName)
                    .FirstOrDefault() ?? fr.Sender.Username,
                fr.CreatedAt))
            .ToListAsync(cancellationToken);

        return rows;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<FriendRequestSummary>> ListOutgoingAsync(
        long senderId,
        CancellationToken cancellationToken = default)
    {
        await using var context =
            await _contextFactory.CreateDbContextAsync(cancellationToken);

        // Round 6 issue 2: the caller's PENDING SENT requests, oldest
        // first. The "Sender*" fields of FriendRequestSummary carry
        // the OTHER party (the receiver) — same public-data-only
        // shape as the incoming list.
        List<FriendRequestSummary> rows = await context.FriendRequests
            .AsNoTracking()
            .Where(fr => fr.SenderId == senderId && fr.Status == StatusPending)
            .OrderBy(fr => fr.CreatedAt)
            .ThenBy(fr => fr.Id)
            .Select(fr => new FriendRequestSummary(
                fr.Id,
                fr.ReceiverId,
                fr.Receiver.Username,
                context.UserProfiles
                    .Where(p => p.UserId == fr.ReceiverId)
                    .Select(p => p.DisplayName)
                    .FirstOrDefault() ?? fr.Receiver.Username,
                fr.CreatedAt))
            .ToListAsync(cancellationToken);

        return rows;
    }

    public async Task<FriendRequestRespondStatus> AcceptRequestAsync(
        long requestId,
        long receiverId,
        CancellationToken cancellationToken = default)
    {
        await using var context =
            await _contextFactory.CreateDbContextAsync(cancellationToken);

        // Single transaction: status update + friendship insert commit
        // atomically (requirement 6).
        await using var transaction =
            await context.Database.BeginTransactionAsync(cancellationToken);

        var request = await context.FriendRequests
            .SingleOrDefaultAsync(fr => fr.Id == requestId, cancellationToken);

        if (request is null)
            return FriendRequestRespondStatus.NotFound;

        // Authorization: only the intended receiver may respond
        // (requirement 5). Sender/receiver ids are never reordered.
        if (request.ReceiverId != receiverId)
            return FriendRequestRespondStatus.Forbidden;

        if (request.Status != StatusPending)
            return FriendRequestRespondStatus.NotPending;

        request.Status = StatusAccepted;
        request.UpdatedAt = DateTimeOffset.UtcNow;
        request.ReviewedAt = DateTimeOffset.UtcNow;

        // Canonical friendship pair: user_id_1 < user_id_2 (schema
        // check constraint). This is storage canonicalization only —
        // the request's directional fields remain untouched.
        long userId1 = Math.Min(request.SenderId, request.ReceiverId);
        long userId2 = Math.Max(request.SenderId, request.ReceiverId);

        context.Friendships.Add(new FriendshipEntity
        {
            UserId1 = userId1,
            UserId2 = userId2,
            CreatedAt = DateTimeOffset.UtcNow
        });

        try
        {
            await context.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return FriendRequestRespondStatus.Success;
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            // Concurrent double-accept: the friendship PK already
            // exists. Roll back the status change too — atomicity.
            return FriendRequestRespondStatus.AlreadyFriends;
        }
    }

    public async Task<FriendRequestRespondStatus> RejectRequestAsync(
        long requestId,
        long receiverId,
        CancellationToken cancellationToken = default)
    {
        await using var context =
            await _contextFactory.CreateDbContextAsync(cancellationToken);

        var request = await context.FriendRequests
            .SingleOrDefaultAsync(fr => fr.Id == requestId, cancellationToken);

        if (request is null)
            return FriendRequestRespondStatus.NotFound;

        if (request.ReceiverId != receiverId)
            return FriendRequestRespondStatus.Forbidden;

        if (request.Status != StatusPending)
            return FriendRequestRespondStatus.NotPending;

        // Row is preserved (not deleted) so the 24-hour cooldown can
        // be evaluated on the next send attempt.
        request.Status = StatusRejected;
        request.UpdatedAt = DateTimeOffset.UtcNow;
        request.ReviewedAt = DateTimeOffset.UtcNow;

        try
        {
            await context.SaveChangesAsync(cancellationToken);
            return FriendRequestRespondStatus.Success;
        }
        catch (DbUpdateConcurrencyException)
        {
            // Request row deleted or already reviewed concurrently.
            return FriendRequestRespondStatus.ConcurrencyConflict;
        }
    }

    public async Task<bool> AreFriendsAsync(
        long userId1,
        long userId2,
        CancellationToken cancellationToken = default)
    {
        await using var context =
            await _contextFactory.CreateDbContextAsync(cancellationToken);

        return await AreFriendsTrackedAsync(
            context, userId1, userId2, cancellationToken);
    }

    public async Task<IReadOnlyList<FriendSummary>> ListFriendsAsync(
        long userId,
        CancellationToken cancellationToken = default)
    {
        await using var context =
            await _contextFactory.CreateDbContextAsync(cancellationToken);

        // Friendship is bidirectional: the canonical row stores
        // user_id_1 < user_id_2, so the caller may be either side.
        // The other participant's id is derived per row; each friend
        // appears exactly once because the composite PK admits only
        // one row per unordered pair.
        List<FriendSummary> rows = await context.Friendships
            .AsNoTracking()
            .Where(f => f.UserId1 == userId || f.UserId2 == userId)
            .OrderBy(f => f.UserId1)
            .ThenBy(f => f.UserId2)
            .Select(f => new FriendSummary(
                f.UserId1 == userId ? f.UserId2 : f.UserId1,
                f.UserId1 == userId
                    ? f.User2.Username
                    : f.User1.Username,
                f.UserId1 == userId
                    ? (context.UserProfiles
                        .Where(p => p.UserId == f.UserId2)
                        .Select(p => p.DisplayName)
                        .FirstOrDefault() ?? f.User2.Username)
                    : (context.UserProfiles
                        .Where(p => p.UserId == f.UserId1)
                        .Select(p => p.DisplayName)
                        .FirstOrDefault() ?? f.User1.Username),
                f.UserId1 == userId
                    ? context.UserProfiles
                        .Where(p => p.UserId == f.UserId2)
                        .Select(p => p.AvatarPath)
                        .FirstOrDefault()
                    : context.UserProfiles
                        .Where(p => p.UserId == f.UserId1)
                        .Select(p => p.AvatarPath)
                        .FirstOrDefault()))
            .ToListAsync(cancellationToken);

        return rows
            .OrderBy(r => r.Username, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<bool> RemoveFriendAsync(
        long userId,
        long friendId,
        CancellationToken cancellationToken = default)
    {
        if (userId == friendId)
            return false;

        await using var context =
            await _contextFactory.CreateDbContextAsync(cancellationToken);

        // Canonical pair lookup: only a participant can match this
        // predicate, so a non-participant's remove attempt finds no
        // row and returns false (no friendship enumeration).
        long id1 = Math.Min(userId, friendId);
        long id2 = Math.Max(userId, friendId);

        var friendship = await context.Friendships
            .SingleOrDefaultAsync(
                f => f.UserId1 == id1 && f.UserId2 == id2,
                cancellationToken);

        if (friendship is null)
            return false;

        // Only the friendship row is deleted. Accounts, messages,
        // attachments and block state are untouched (M4-T3 rules 8/9).
        context.Friendships.Remove(friendship);
        await context.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task<BlockUserStatus> BlockUserAsync(
        long blockerId,
        long blockedId,
        CancellationToken cancellationToken = default)
    {
        if (blockerId == blockedId)
            return BlockUserStatus.SelfBlock;

        await using var context =
            await _contextFactory.CreateDbContextAsync(cancellationToken);

        // The target must exist. Unknown target is a distinct outcome
        // so the handler can answer "not_found" without enumerating.
        bool targetExists = await context.Accounts
            .AnyAsync(a => a.Id == blockedId, cancellationToken);
        if (!targetExists)
            return BlockUserStatus.TargetNotFound;

        // Atomicity (M4-T4 requirement 6): the block insert and the
        // friendship removal commit in ONE transaction — a failure in
        // either write rolls back both, so a block never coexists with
        // a friendship.
        await using var transaction =
            await context.Database.BeginTransactionAsync(cancellationToken);

        try
        {
            // M6-T3 Phase C (block-vs-commit race closure): take FOR
            // UPDATE on the pair's PRIVATE conversation row (when one
            // exists) as the SERIALIZATION POINT against the PRIVATE
            // attachment persist transaction, which holds FOR SHARE on
            // the same row while it re-checks the block state inside
            // its own transaction. Same approved S4 lock pattern as
            // the group revocation gate: whichever transaction
            // commits first wins — a block that commits first makes
            // the persist's in-transaction block re-check fail; a
            // persist that commits first was authorized at its
            // linearization point. No PRIVATE conversation exists →
            // no row to lock (the block still applies to future
            // conversations via the pre-write checks).
            long pairId1 = Math.Min(blockerId, blockedId);
            long pairId2 = Math.Max(blockerId, blockedId);

            await context.Database
                .SqlQuery<long>($@"
                    SELECT ""Id"" AS ""Value""
                    FROM conversations
                    WHERE ""type"" = 'PRIVATE'
                      AND ""user_low_id"" = {pairId1}
                      AND ""user_high_id"" = {pairId2}
                    FOR UPDATE")
                .ToListAsync(cancellationToken);

            // Idempotency: an existing identical directional block is
            // left untouched and still reported as success.
            bool alreadyBlocked = await context.BlockedUsers
                .AnyAsync(b =>
                    b.BlockerId == blockerId && b.BlockedId == blockedId,
                    cancellationToken);

            if (!alreadyBlocked)
            {
                context.BlockedUsers.Add(new BlockedUserEntity
                {
                    BlockerId = blockerId,
                    BlockedId = blockedId,
                    CreatedAt = DateTimeOffset.UtcNow
                });
            }

            // Blocking removes the existing friendship (rule 4). The
            // canonical pair lookup mirrors RemoveFriendAsync; when no
            // friendship exists this is a no-op.
            long id1 = Math.Min(blockerId, blockedId);
            long id2 = Math.Max(blockerId, blockedId);

            var friendship = await context.Friendships
                .SingleOrDefaultAsync(
                    f => f.UserId1 == id1 && f.UserId2 == id2,
                    cancellationToken);

            if (friendship is not null)
                context.Friendships.Remove(friendship);

            await context.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return BlockUserStatus.Created;
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            // Lost a race against a concurrent identical block insert
            // (composite PK). The other writer's block stands, which
            // is exactly the idempotent outcome — report success.
            return BlockUserStatus.Created;
        }
    }

    public async Task<UnblockUserStatus> UnblockUserAsync(
        long blockerId,
        long blockedId,
        CancellationToken cancellationToken = default)
    {
        if (blockerId == blockedId)
            return UnblockUserStatus.NotFound;

        await using var context =
            await _contextFactory.CreateDbContextAsync(cancellationToken);

        // Directional lookup: only the blocker's own row matches, so
        // a non-blocker's unblock attempt finds no row and returns
        // NotFound (no block-list enumeration).
        var block = await context.BlockedUsers
            .SingleOrDefaultAsync(
                b => b.BlockerId == blockerId && b.BlockedId == blockedId,
                cancellationToken);

        if (block is null)
            return UnblockUserStatus.NotFound;

        // Only the block row is deleted. Accounts, profiles, messages
        // and conversation history are untouched (rule 5).
        context.BlockedUsers.Remove(block);
        await context.SaveChangesAsync(cancellationToken);
        return UnblockUserStatus.Success;
    }

    public async Task<IReadOnlyList<BlockedUserSummary>> ListBlockedUsersAsync(
        long blockerId,
        CancellationToken cancellationToken = default)
    {
        await using var context =
            await _contextFactory.CreateDbContextAsync(cancellationToken);

        // Directional: only rows where the caller is the blocker.
        // Rows where the caller is the blocked party are invisible —
        // a user cannot discover who blocked them.
        List<BlockedUserSummary> rows = await context.BlockedUsers
            .AsNoTracking()
            .Where(b => b.BlockerId == blockerId)
            .OrderBy(b => b.BlockedId)
            .Select(b => new BlockedUserSummary(
                b.BlockedId,
                b.Blocked.Username,
                context.UserProfiles
                    .Where(p => p.UserId == b.BlockedId)
                    .Select(p => p.DisplayName)
                    .FirstOrDefault() ?? b.Blocked.Username,
                context.UserProfiles
                    .Where(p => p.UserId == b.BlockedId)
                    .Select(p => p.AvatarPath)
                    .FirstOrDefault()))
            .ToListAsync(cancellationToken);

        return rows
            .OrderBy(r => r.Username, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<bool> IsBlockedAsync(
        long blockerId,
        long blockedId,
        CancellationToken cancellationToken = default)
    {
        if (blockerId == blockedId)
            return false;

        await using var context =
            await _contextFactory.CreateDbContextAsync(cancellationToken);

        // Directional: only the exact (blocker → blocked) row matches.
        // The reverse row (blocked → blocker) does NOT match. The
        // private-send path enforces the approved BIDIRECTIONAL
        // communication-blocking policy by calling this in BOTH
        // directions (sender→recipient OR recipient→sender); this
        // method itself never creates or removes rows.
        return await context.BlockedUsers
            .AsNoTracking()
            .AnyAsync(
                b => b.BlockerId == blockerId && b.BlockedId == blockedId,
                cancellationToken);
    }

    private static async Task<bool> AreFriendsTrackedAsync(
        ChatDbContext context,
        long userId1,
        long userId2,
        CancellationToken cancellationToken)
    {
        long id1 = Math.Min(userId1, userId2);
        long id2 = Math.Max(userId1, userId2);

        return await context.Friendships
            .AnyAsync(f => f.UserId1 == id1 && f.UserId2 == id2,
                cancellationToken);
    }

    /// <summary>
    /// True when the DbUpdateException wraps a PostgreSQL unique
    /// violation (SQLSTATE 23505). Used to map index races to
    /// ConcurrencyConflict instead of a 500-style failure.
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
