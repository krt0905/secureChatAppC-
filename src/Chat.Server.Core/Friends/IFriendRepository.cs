namespace Chat.Server.Core.Friends;

/// <summary>Outcome of a friend-request send attempt (M4-T2).</summary>
public enum FriendRequestSendStatus
{
    /// <summary>The request was stored as PENDING.</summary>
    Created,

    /// <summary>The target account does not exist.</summary>
    TargetNotFound,

    /// <summary>The sender addressed themselves.</summary>
    SelfRequest,

    /// <summary>A PENDING request already exists between the two
    /// accounts in either direction (expression-index uniqueness).</summary>
    DuplicatePending,

    /// <summary>The receiver rejected a previous request from this
    /// sender less than 24 hours ago (cooldown).</summary>
    Cooldown,

    /// <summary>The two accounts are already friends.</summary>
    AlreadyFriends,

    /// <summary>The receiver's friend_request_visibility setting
    /// prevents this sender from requesting (NOBODY, or FRIENDS
    /// without an existing friendship).</summary>
    NotAllowed,

    /// <summary>The database rejected the insert concurrently (unique
    /// index race); the caller should surface a retry hint.</summary>
    ConcurrencyConflict
}

/// <summary>Outcome of an accept/reject attempt (M4-T2).</summary>
public enum FriendRequestRespondStatus
{
    /// <summary>The action was applied (request no longer PENDING).</summary>
    Success,

    /// <summary>The request id does not exist.</summary>
    NotFound,

    /// <summary>The request exists but is not addressed to the caller
    /// (only the intended receiver may respond).</summary>
    Forbidden,

    /// <summary>The request is no longer PENDING.</summary>
    NotPending,

    /// <summary>The action string is not accept/reject.</summary>
    InvalidAction,

    /// <summary>Accept failed because the friendship row already
    /// exists (concurrent double-accept).</summary>
    AlreadyFriends,

    /// <summary>The database rejected the write concurrently.</summary>
    ConcurrencyConflict
}

/// <summary>One pending incoming friend request (M4-T2).</summary>
public sealed record FriendRequestSummary(
    long RequestId,
    long SenderId,
    string SenderUsername,
    string SenderDisplayName,
    DateTimeOffset CreatedAtUtc);

/// <summary>One accepted friend (M4-T3). Public data only.</summary>
public sealed record FriendSummary(
    long FriendId,
    string Username,
    string DisplayName,
    string? AvatarPath);

/// <summary>Outcome of a block attempt (M4-T4).</summary>
public enum BlockUserStatus
{
    /// <summary>The block row was created (or already existed —
    /// blocking is idempotent). Any friendship between the pair was
    /// removed in the same transaction.</summary>
    Created,

    /// <summary>The caller addressed themselves.</summary>
    SelfBlock,

    /// <summary>The target account does not exist.</summary>
    TargetNotFound,

    /// <summary>The database rejected the write concurrently.</summary>
    ConcurrencyConflict
}

/// <summary>Outcome of an unblock attempt (M4-T4).</summary>
public enum UnblockUserStatus
{
    /// <summary>The block row was deleted.</summary>
    Success,

    /// <summary>No block row exists for this blocker/target pair
    /// (also covers unknown usernames — no enumeration).</summary>
    NotFound
}

/// <summary>One blocked user (M4-T4). Public data only.</summary>
public sealed record BlockedUserSummary(
    long BlockedId,
    string Username,
    string DisplayName,
    string? AvatarPath);

/// <summary>
/// Friend-request persistence contract (M4-T2, P0 FRIEND-02/03/04).
/// Implemented by <c>EfFriendRepository</c> (Chat.Server.Infrastructure).
///</summary>
/// Directional semantics are preserved end to end: sender_id is the
/// requesting account, receiver_id the addressed account; no method
/// ever reorders these fields. Unordered uniqueness of PENDING pairs
/// is enforced by the PostgreSQL expression index
/// UX_friend_requests_pending_pair (LEAST/GREATEST WHERE status =
/// 'PENDING'), not by application logic.
/// </summary>
public interface IFriendRepository
{
    /// <summary>
    /// Stores a PENDING friend request from <paramref name="senderId"/>
    /// to <paramref name="receiverId"/> after checking the business
    /// rules (self, duplicate pending in either direction, 24-hour
    /// rejection cooldown, existing friendship). The receiver's
    /// friend_request_visibility is NOT evaluated here — handlers own
    /// that policy decision.
    /// </summary>
    Task<FriendRequestSendStatus> SendRequestAsync(
        long senderId,
        long receiverId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the caller's PENDING incoming requests, oldest first,
    /// with public sender data only.
    /// </summary>
    Task<IReadOnlyList<FriendRequestSummary>> ListIncomingAsync(
        long receiverId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Round 6 issue 2: returns the caller's PENDING outgoing (sent)
    /// requests, oldest first, with public receiver data only. The
    /// FriendRequestSummary.SenderUsername/SenderDisplayName fields
    /// carry the OTHER party (the receiver here) — the row shape is
    /// reused to avoid a protocol change.
    /// </summary>
    Task<IReadOnlyList<FriendRequestSummary>> ListOutgoingAsync(
        long senderId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Accepts a PENDING request inside a single database transaction:
    /// the request status becomes ACCEPTED (with reviewed_at) and the
    /// canonical friendship row is inserted; both commit atomically or
    /// not at all. Only a request addressed to
    /// <paramref name="receiverId"/> may be accepted.
    /// </summary>
    Task<FriendRequestRespondStatus> AcceptRequestAsync(
        long requestId,
        long receiverId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Rejects a PENDING request addressed to
    /// <paramref name="receiverId"/>: status becomes REJECTED with
    /// reviewed_at set (starting the sender's 24-hour cooldown). The
    /// row is preserved for cooldown evaluation.
    /// </summary>
    Task<FriendRequestRespondStatus> RejectRequestAsync(
        long requestId,
        long receiverId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns true when the two accounts share a friendship row
    /// (either canonical direction). Used by handlers for visibility
    /// checks and by tests.
    /// </summary>
    Task<bool> AreFriendsAsync(
        long userId1,
        long userId2,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the caller's accepted friends (M4-T3, P0 FRIEND-01),
    /// ordered by username. Friendship is bidirectional: a canonical
    /// row (user_id_1 &lt; user_id_2) is visible to BOTH participants,
    /// and each friend appears exactly once. Public data only
    /// (username, display name, avatar reference).
    /// </summary>
    Task<IReadOnlyList<FriendSummary>> ListFriendsAsync(
        long userId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes the friendship between <paramref name="userId"/> and
    /// <paramref name="friendId"/> (M4-T3, P0 FRIEND-05). Only the
    /// friendship row is deleted: neither account, nor message
    /// history, nor any block state is touched. Returns false when no
    /// friendship exists between the two accounts (this includes a
    /// non-participant attempting to remove someone else's friendship
    /// — the pair simply does not exist for them).
    /// </summary>
    Task<bool> RemoveFriendAsync(
        long userId,
        long friendId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Blocks <paramref name="blockedId"/> on behalf of
    /// <paramref name="blockerId"/> (M4-T4, P0 BLOCK-01). Directional:
    /// only one row (blocker → blocked) is inserted; the reverse
    /// direction is a separate, independent block. Idempotent: an
    /// existing identical block is left untouched and reported as
    /// success. Any friendship between the two accounts is removed in
    /// the SAME database transaction — block + unfriend commit
    /// atomically or not at all. Accounts, profiles, messages and
    /// conversation history are never touched.
    /// </summary>
    Task<BlockUserStatus> BlockUserAsync(
        long blockerId,
        long blockedId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes the directional block
    /// (<paramref name="blockerId"/> → <paramref name="blockedId"/>)
    /// (M4-T4, P0 BLOCK-02). Only the blocker's own row is deleted;
    /// a non-existent pair returns <see cref="UnblockUserStatus.NotFound"/>
    /// (idempotent rejection, no enumeration). Returns
    /// <see cref="UnblockUserStatus.Success"/> when the row existed
    /// and was deleted.
    /// </summary>
    Task<UnblockUserStatus> UnblockUserAsync(
        long blockerId,
        long blockedId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the users <paramref name="blockerId"/> has blocked
    /// (M4-T4, P0 BLOCK-03), ordered by username. Public data only
    /// (username, display name, avatar reference). The reverse
    /// direction (who blocked the caller) is NOT included — blocking
    /// is directional.
    /// </summary>
    Task<IReadOnlyList<BlockedUserSummary>> ListBlockedUsersAsync(
        long blockerId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns true when the directional block
    /// (<paramref name="blockerId"/> → <paramref name="blockedId"/>)
    /// exists (M4-T5). Used by the private-send path to enforce the
    /// approved bidirectional communication-blocking policy: the
    /// handler calls this in BOTH directions —
    /// IsBlockedAsync(sender, recipient) OR
    /// IsBlockedAsync(recipient, sender) — and rejects the message
    /// when either returns true. The blocked_users rows themselves
    /// remain directional; this method never matches the reverse row.
    /// </summary>
    Task<bool> IsBlockedAsync(
        long blockerId,
        long blockedId,
        CancellationToken cancellationToken = default);
}
