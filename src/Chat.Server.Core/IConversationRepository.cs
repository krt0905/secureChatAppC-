namespace Chat.Server.Core;

/// <summary>Outcome of a find-or-create attempt for the unique PRIVATE
/// conversation between two users (M4-T5, SDD §6
/// ConversationService.FindOrCreatePrivateAsync).</summary>
public enum PrivateConversationStatus
{
    /// <summary>An active PRIVATE conversation for the pair already
    /// existed and was returned.</summary>
    Found,

    /// <summary>A new PRIVATE conversation (plus both active
    /// memberships) was created for the pair.</summary>
    Created,

    /// <summary>The caller addressed themselves — a PRIVATE
    /// conversation requires two distinct users.</summary>
    SelfConversation,

    /// <summary>The conversation id supplied by the caller does not
    /// exist, is not PRIVATE, or is soft-deleted.</summary>
    NotFound,

    /// <summary>The conversation exists but the caller is not an
    /// active participant (authorization failure).</summary>
    NotParticipant,

    /// <summary>Lost a race against a concurrent find-or-create for
    /// the same unordered pair (unique index violation that could not
    /// be resolved by re-reading). The caller may retry.</summary>
    ConcurrencyConflict
}

/// <summary>A PRIVATE conversation resolved for a user pair
/// (M4-T5). Ids are the canonical pair (low &lt; high) stored on the
/// conversations row.</summary>
public sealed record PrivateConversation(
    long ConversationId,
    long UserLowId,
    long UserHighId);

/// <summary>
/// Conversation persistence contract (M4-T5, P0 MSG-01). Implemented
/// by <c>EfConversationRepository</c> (Chat.Server.Infrastructure).
///
/// Uniqueness of the PRIVATE conversation per unordered user pair is
/// enforced by the database (UX_conversations_private_pair filtered
/// on type = 'PRIVATE' plus CK_conversations_canonical_pair); the
/// repository handles the concurrent find-or-create race by catching
/// the unique violation and re-reading the winning row.
/// </summary>
public interface IConversationRepository
{
    /// <summary>
    /// Returns the unique PRIVATE conversation for the unordered pair
    /// (<paramref name="userA"/>, <paramref name="userB"/>), creating
    /// it (with both active MEMBER memberships) when it does not
    /// exist. Safe under concurrency: two simultaneous calls for the
    /// same pair produce exactly one conversation row.
    /// </summary>
    Task<(PrivateConversationStatus Status, PrivateConversation? Conversation)>
        FindOrCreatePrivateAsync(
            long userA,
            long userB,
            CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the existing PRIVATE conversation for the unordered
    /// pair, or null when none exists. Never creates anything.
    /// </summary>
    Task<PrivateConversation?> FindPrivateAsync(
        long userA,
        long userB,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the live (not soft-deleted) PRIVATE conversation with
    /// the given id, or null when it does not exist, is a GROUP
    /// conversation, or is soft-deleted. Used by the send path when
    /// the caller addresses an existing conversation by id.
    /// </summary>
    Task<PrivateConversation?> FindPrivateByIdAsync(
        long conversationId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns true when <paramref name="accountId"/> is an active
    /// member (left_at IS NULL) of the conversation. Used by the
    /// history handler for server-side authorization.
    /// </summary>
    Task<bool> IsParticipantAsync(
        long conversationId,
        long accountId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the username of the OTHER active member of a PRIVATE
    /// conversation (the one who is not <paramref name="accountId"/>),
    /// or null when the caller is not an active member. Used by the
    /// send path to locate the recipient's online session.
    /// </summary>
    Task<string?> GetOtherMemberUsernameAsync(
        long conversationId,
        long accountId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists the PRIVATE conversations in which
    /// <paramref name="accountId"/> is an ACTIVE participant (M4-T6,
    /// P0 MSG-03). One row per conversation with the OTHER
    /// participant's public data (username, display name, avatar
    /// reference) and the conversation's last message (preview text
    /// and timestamp; both null when no message exists yet).
    /// Ordered by most recent activity — last message time when a
    /// message exists, otherwise the conversation's creation time —
    /// newest first. Blocked conversations are NOT filtered out
    /// (blocking must not remove existing conversations from the
    /// list); soft-deleted conversations are excluded.
    /// </summary>
    Task<IReadOnlyList<ConversationSummary>> ListPrivateConversationsAsync(
        long accountId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Resolves the server-side scope of one attachment message
    /// (M6-T2d-1): the conversation it lives in (with the canonical
    /// PRIVATE pair ids when the conversation is PRIVATE), the
    /// message's creation time and the storage name of its FIRST
    /// attachment row. Returns null when the message does not exist,
    /// is soft-deleted, has no attachment row, or its conversation is
    /// soft-deleted. Everything is resolved from the database — the
    /// caller never supplies a storage name.
    /// </summary>
    Task<AttachmentMessageScope?> FindAttachmentMessageScopeAsync(
        long messageId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Hides ONE conversation for the CALLER only (Round 3 UI) and
    /// advances the caller's PER-USER HISTORY DELETION BOUNDARY
    /// (Round 7.4): the boundary is persisted as the id of the newest
    /// live message in the conversation at hide time; subsequent
    /// history and attachment authorization for this user only return
    /// messages with Id &gt; the boundary. The conversation row, its
    /// members, its history and its attachments are never touched;
    /// other participants are unaffected. The hidden conversation
    /// stops appearing in <see cref="ListPrivateConversationsAsync"/>
    /// until a NEW message arrives (newest live message id &gt;
    /// boundary). Idempotent: a repeated hide ADVANCES the boundary
    /// (never moves it backward). Returns false when the conversation
    /// does not exist, is soft-deleted, or the caller is not an
    /// ACTIVE member.
    /// </summary>
    Task<bool> HideConversationAsync(
        long conversationId,
        long accountId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the caller's per-user history deletion boundary for the
    /// conversation (Round 7.4): the id of the newest live message at
    /// the caller's last deletion, or null when the caller never
    /// deleted the history (or the row predates Round 7.4). Messages
    /// with Id &gt;= the returned value + 1 are visible; messages with
    /// Id &lt;= the boundary are permanently hidden from this caller.
    /// </summary>
    Task<long?> GetHideBoundaryAsync(
        long conversationId,
        long accountId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// M7-02: true when the given viewer has hidden THIS message for
    /// themselves (a message_deletions row exists for the
    /// (message, viewer) pair). Used by the attachment download
    /// authorization — a hidden message's attachments are not
    /// downloadable by the viewer who hid it (other viewers are
    /// unaffected). Runs on fresh state at both authorization points.
    /// </summary>
    Task<bool> IsMessageHiddenForUserAsync(
        long messageId,
        long accountId,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// One row of the caller's PRIVATE conversation list (M4-T6).
/// Public data only — the other participant's username, display name
/// and avatar reference; never the caller's own identity, message
/// bodies beyond the preview, or other users' conversations.
/// </summary>
public sealed record ConversationSummary(
    long ConversationId,
    long OtherAccountId,
    string OtherUsername,
    string OtherDisplayName,
    string? AvatarPath,
    string? LastMessagePreview,
    DateTimeOffset? LastMessageAtUtc);
