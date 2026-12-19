using System.Text.Json;

namespace Chat.Protocol;

/// <summary>
/// Strongly typed DTOs for the existing wire payloads.
/// Property names serialize to the exact camelCase field names already
/// exchanged by the legacy client and server (verified against
/// server.cs, client.cs, ChatConnection.cs and ChatWindow.xaml.cs).
/// These DTOs are additive: nothing existing reads them yet.
/// </summary>
public static class Contracts
{
    // ------------------------------------------------------------------
    // Authentication
    // ------------------------------------------------------------------

    /// <summary>Payload for "auth.register" / "auth.login".</summary>
    public sealed record AuthRequest(string Username, string Password);

    /// <summary>Payload for "auth.result".</summary>
    public sealed record AuthResult(
        bool Success,
        string Code,
        string Message,
        string? Username);

    // ------------------------------------------------------------------
    // Chat
    // ------------------------------------------------------------------

    /// <summary>Payload for "chat.send".</summary>
    public sealed record ChatSend(string Text);

    /// <summary>Payload for "chat.receive".</summary>
    public sealed record ChatReceived(
        long MessageId,
        string Sender,
        string Text,
        DateTimeOffset SentAtUtc);

    /// <summary>Payload for "chat.system".</summary>
    public sealed record ChatSystem(string Text);

    // ------------------------------------------------------------------
    // History
    // ------------------------------------------------------------------

    /// <summary>Payload for "history.get".</summary>
    public sealed record HistoryGet(int Limit, long? BeforeId);

    /// <summary>One message row inside "history.result".</summary>
    public sealed record HistoryItem(
        long MessageId,
        string Sender,
        string Text,
        DateTimeOffset SentAtUtc);

    /// <summary>Payload for "history.result".</summary>
    public sealed record HistoryResult(
        IReadOnlyList<HistoryItem> Messages,
        bool HasMore);

    // ------------------------------------------------------------------
    // Presence
    // ------------------------------------------------------------------

    /// <summary>Payload for "presence.list".</summary>
    public sealed record PresenceList(IReadOnlyList<string> Users);

    /// <summary>Payload for "presence.changed".</summary>
    public sealed record PresenceChanged(string Username, bool Online);

    // ------------------------------------------------------------------
    // User profile (M3-T3)
    // ------------------------------------------------------------------

    /// <summary>Payload for "users.get_profile". Username is optional;
    /// when absent the server returns the caller's own profile.</summary>
    public sealed record UsersGetProfile(string? Username);

    /// <summary>Payload for "users.update_profile". DisplayName is
    /// required (1-100 chars). The biology fields are optional and are
    /// only accepted for the CALLER's own profile; null means
    /// "unchanged" for each field (an explicit empty string clears).
    /// BirthDate uses the dd/MM/yyyy text form on the wire and is
    /// validated server-side.</summary>
    public sealed record UsersUpdateProfile(
        string? DisplayName,
        string? BirthDate = null,
        string? Gender = null,
        string? Address = null,
        string? PhoneNumber = null,
        bool? ShareBioWithFriends = null);

    /// <summary>Payload for "users.profile_result". Success=false
    /// carries an ErrorCode (e.g. "not_found", "unauthorized",
    /// "invalid_display_name") and never leaks other users' data.
    /// The biology fields are included ONLY when the viewer is
    /// authorized (owner, or accepted friend while the owner's
    /// share-bio flag is on); otherwise they are null.
    /// ShareBioWithFriends is likewise only returned to the owner.</summary>
    public sealed record UsersProfileResult(
        bool Success,
        string ErrorCode,
        string Message,
        string? Username,
        string? DisplayName,
        string? AvatarPath,
        string? Bio,
        string? BirthDate = null,
        string? Gender = null,
        string? Address = null,
        string? PhoneNumber = null,
        bool? ShareBioWithFriends = null);

    // ------------------------------------------------------------------
    // User search (M4-T1, P0 USER-04)
    // ------------------------------------------------------------------

    /// <summary>Payload for "users.search". The query is matched
    /// partially and case-insensitively against username and display
    /// name; the requesting user is always excluded from the results.</summary>
    public sealed record UsersSearch(string Query);

    /// <summary>One entry of a "users.search_result". Public data only:
    /// username, display name and the avatar reference. Password
    /// material, session data and private settings are never included.</summary>
    public sealed record UsersSearchItem(
        string Username,
        string DisplayName,
        string? AvatarPath);

    /// <summary>Payload for "users.search_result". Success=false
    /// carries an ErrorCode (e.g. "unauthorized", "invalid_query",
    /// "unavailable") and an empty user list.</summary>
    public sealed record UsersSearchResult(
        bool Success,
        string ErrorCode,
        string Message,
        IReadOnlyList<UsersSearchItem> Users);

    // ------------------------------------------------------------------
    // Friend requests (M4-T2, P0 FRIEND-02/03/04)
    // ------------------------------------------------------------------

    /// <summary>Action carried by "friends.respond". Only Accept and
    /// Reject exist; there is no server-side cancel in M4-T2
    /// (FRIEND-05 cancel is P1).</summary>
    public static class FriendRequestActions
    {
        public const string Accept = "accept";
        public const string Reject = "reject";
    }

    /// <summary>Payload for "friends.request". The target is addressed
    /// by username (normalized server-side); the server resolves the
    /// account id and preserves the directional sender_id/receiver_id
    /// semantics — the caller is always the sender.</summary>
    public sealed record FriendsSendRequest(string Username);

    /// <summary>Payload for "friends.respond". RequestId is the
    /// friend-request id (not the envelope correlation id) and must
    /// reference a PENDING request addressed to the caller.</summary>
    public sealed record FriendsRespondRequest(long RequestId, string Action);

    /// <summary>Payload for "friends.list_incoming". Empty — the
    /// server always returns the CALLER's pending incoming requests;
    /// there is no way to address another user's inbox.</summary>
    public sealed record FriendsListIncomingRequest();

    /// <summary>Payload for "friends.list_outgoing" (Round 6 issue 2).
    /// Empty — the server always returns the CALLER's pending SENT
    /// requests; the sender id resolves from the authenticated
    /// identity only.</summary>
    public sealed record FriendsListOutgoingRequest();

    /// <summary>One pending incoming friend request inside
    /// "friends.result". Only public sender data is included.</summary>
    public sealed record FriendsRequestItem(
        long RequestId,
        string SenderUsername,
        string SenderDisplayName,
        DateTimeOffset CreatedAtUtc);

    /// <summary>Payload for "friends.result" — the single response
    /// type for friends.request, friends.list_incoming and
    /// friends.respond. Success=false carries an ErrorCode (e.g.
    /// "unauthorized", "invalid_username", "self_request",
    /// "duplicate_pending", "reverse_pending", "cooldown",
    /// "not_found", "forbidden", "invalid_action", "unavailable").
    /// Items is non-empty only for a successful list_incoming.</summary>
    public sealed record FriendsResult(
        bool Success,
        string ErrorCode,
        string Message,
        IReadOnlyList<FriendsRequestItem> Items);

    // ------------------------------------------------------------------
    // Friend list & remove (M4-T3, P0 FRIEND-01/05)
    // ------------------------------------------------------------------

    /// <summary>Payload for "friends.list". Empty — the server always
    /// returns the CALLER's accepted friendships; there is no way to
    /// address another user's friend list.</summary>
    public sealed record FriendsListRequest();

    /// <summary>One accepted friend inside "friends.list_result".
    /// Public data only: username, display name and the avatar
    /// reference (same public shape as UsersSearchItem).</summary>
    public sealed record FriendsListItem(
        string Username,
        string DisplayName,
        string? AvatarPath);

    /// <summary>Payload for "friends.list_result". Each accepted
    /// friend appears exactly once (friendship is bidirectional and
    /// stored canonically). Success=false carries an ErrorCode (e.g.
    /// "unauthorized", "unavailable") and an empty list.</summary>
    public sealed record FriendsListResult(
        bool Success,
        string ErrorCode,
        string Message,
        IReadOnlyList<FriendsListItem> Friends);

    /// <summary>Payload for "friends.remove". The friend is addressed
    /// by username; the server resolves the account id and checks that
    /// the CALLER is a participant in the friendship — a non-participant
    /// receives "not_found" (no friendship enumeration).</summary>
    public sealed record FriendsRemoveRequest(string Username);

    /// <summary>Outcome of a remove-friend attempt (M4-T3).</summary>
    public static class FriendRemoveStatus
    {
        /// <summary>The friendship row was deleted.</summary>
        public const string Ok = "ok";

        /// <summary>No friendship exists with that username (also
        /// returned when the username is unknown — no enumeration).</summary>
        public const string NotFound = "not_found";

        /// <summary>Authentication required.</summary>
        public const string Unauthorized = "unauthorized";

        /// <summary>Transient storage failure.</summary>
        public const string Unavailable = "unavailable";
    }

    // ------------------------------------------------------------------
    // Blocking & unblocking (M4-T4, P0 BLOCK-01/02/03)
    // ------------------------------------------------------------------

    /// <summary>Payload for "blocks.add". The target is addressed by
    /// username; the server resolves the blocker id from the
    /// authenticated session, never from client input. Blocking is
    /// directional and removes any existing friendship atomically.</summary>
    public sealed record BlocksAddRequest(string Username);

    /// <summary>Payload for "blocks.remove". Only the blocker may
    /// unblock; a non-blocker receives "not_found" (no enumeration).</summary>
    public sealed record BlocksRemoveRequest(string Username);

    /// <summary>Payload for "blocks.list". Empty — the server always
    /// returns the CALLER's blocked users; there is no way to address
    /// another user's block list.</summary>
    public sealed record BlocksListRequest();

    /// <summary>One blocked user inside "blocks.result" (list
    /// variant). Public data only: username, display name and the
    /// avatar reference (same public shape as FriendsListItem).</summary>
    public sealed record BlockedListItem(
        string Username,
        string DisplayName,
        string? AvatarPath);

    /// <summary>Payload for "blocks.result" — the single response
    /// type for blocks.add, blocks.remove and blocks.list.
    /// Success=false carries an ErrorCode (e.g. "unauthorized",
    /// "invalid_username", "self_block", "not_found",
    /// "unavailable"). Items is non-empty only for a successful
    /// blocks.list.</summary>
    public sealed record BlocksResult(
        bool Success,
        string ErrorCode,
        string Message,
        IReadOnlyList<BlockedListItem> Blocked);

    /// <summary>Outcome codes for block/unblock attempts (M4-T4).</summary>
    public static class BlockStatus
    {
        /// <summary>The block was created (or already existed —
        /// blocking is idempotent).</summary>
        public const string Ok = "ok";

        /// <summary>The block row did not exist (also returned when
        /// the username is unknown — no enumeration).</summary>
        public const string NotFound = "not_found";

        /// <summary>The caller addressed themselves.</summary>
        public const string SelfBlock = "self_block";

        /// <summary>Authentication required.</summary>
        public const string Unauthorized = "unauthorized";

        /// <summary>Malformed username.</summary>
        public const string InvalidUsername = "invalid_username";

        /// <summary>Transient storage failure.</summary>
        public const string Unavailable = "unavailable";
    }

    // ------------------------------------------------------------------
    // File transfer / avatar (M3-T4, P0 USER-03)
    // ------------------------------------------------------------------

    /// <summary>Payload for "users.avatar_upload_token". Empty — the
    /// target is always the caller's own profile; there is no way to
    /// address another user's avatar, so cross-user modification is
    /// impossible by construction.</summary>
    public sealed record UsersAvatarUploadToken();

    /// <summary>Payload for "users.avatar_download_token". Username is
    /// optional: when absent the caller's own avatar is returned.</summary>
    public sealed record UsersAvatarDownloadToken(string? Username);

    /// <summary>Payload for "users.avatar_token_result". On success it
    /// carries a single-use, short-lived transfer token plus the host
    /// and port of the dedicated file-transfer TLS endpoint. The token
    /// never appears in user_profiles; avatar_path keeps storing only
    /// the server-side storage id.</summary>
    public sealed record UsersAvatarTokenResult(
        bool Success,
        string ErrorCode,
        string Message,
        string? TransferToken,
        string? Host,
        int? Port,
        string? AvatarPath,
        string? ContentType,
        long? SizeBytes);

    // ------------------------------------------------------------------
    // Private messaging (M4-T5, P0 MSG-01/02)
    // ------------------------------------------------------------------

    /// <summary>Payload for "private.send". Exactly one address form is
    /// required: an existing conversation id OR a recipient username
    /// (the server finds-or-creates the unique PRIVATE conversation for
    /// the pair). operationId is the client idempotency token — a retry
    /// with the same (sender, operationId) returns the original message
    /// instead of duplicating it (UX_messages_sender_operation).</summary>
    public sealed record PrivateSendRequest(
        long? ConversationId,
        string? RecipientUsername,
        Guid OperationId,
        string Text);

    /// <summary>Payload for "private.result" — the ACK to private.send.
    /// Success=false carries an ErrorCode (see PrivateStatus) and zero
    /// ids. Success=true always carries the persisted message id, the
    /// conversation id and the creation timestamp of the stored row.</summary>
    public sealed record PrivateSendResult(
        bool Success,
        string ErrorCode,
        string Message,
        long MessageId,
        long ConversationId,
        Guid OperationId,
        DateTimeOffset CreatedAtUtc);

    /// <summary>Payload for "private.received" — the server-push event
    /// delivered to the ONLINE recipient after the message is persisted
    /// and the sender ACKed. RequestId is empty (unsolicited event).</summary>
    public sealed record PrivateReceivedEvent(
        long MessageId,
        long ConversationId,
        long SenderAccountId,
        string SenderUsername,
        string Text,
        DateTimeOffset CreatedAtUtc,
        string MessageType = "TEXT",
        // Username privacy (P0): additive, wire-compatible display name
        // of the sender (empty when the profile has none). Clients
        // present this with a neutral fallback; SenderUsername stays
        // for internal identity/routing only.
        string SenderDisplayName = "");

    /// <summary>Payload for "private.history_get". Keyset pagination:
    /// beforeMessageId=null returns the NEWEST page; otherwise messages
    /// with id &lt; beforeMessageId. Limit is clamped server-side to
    /// 1..50 (default 50).</summary>
    public sealed record PrivateHistoryRequest(
        long ConversationId,
        long? BeforeMessageId,
        int? Limit);

    /// <summary>One message row inside "private.history_result".
    /// Public data only.</summary>
    public sealed record PrivateMessageItem(
        long MessageId,
        long SenderAccountId,
        string SenderUsername,
        string Text,
        DateTimeOffset CreatedAtUtc,
        string MessageType = "TEXT",
        // Username privacy (P0): additive, wire-compatible display name
        // of the sender (empty when the profile has none).
        string SenderDisplayName = "",
        // M7-01: additive, wire-compatible reaction summary — shared
        // emoji counts (only count > 0, canonical order) and the
        // CALLER's own reaction (null when none). Null Counts = the
        // message carries no reactions.
        IReadOnlyList<ReactionCountItem>? ReactionCounts = null,
        string? MyReaction = null,
        // M7-02: additive, wire-compatible recall marker. When true
        // the server has ALREADY withheld the original content: Text
        // is empty, no attachment metadata is returned, and the
        // client must render the neutral recalled placeholder.
        bool Recalled = false);

    /// <summary>Payload for "private.history_result". Messages are
    /// ordered oldest → newest within the page (same convention as
    /// history.result).</summary>
    public sealed record PrivateHistoryResult(
        bool Success,
        string ErrorCode,
        string Message,
        IReadOnlyList<PrivateMessageItem> Messages,
        bool HasMore);

    /// <summary>Outcome codes for private messaging (M4-T5).</summary>
    public static class PrivateStatus
    {
        /// <summary>The message was persisted (or already existed for
        /// this operationId — idempotent retry).</summary>
        public const string Ok = "ok";

        /// <summary>Authentication required.</summary>
        public const string Unauthorized = "unauthorized";

        /// <summary>The caller addressed themselves.</summary>
        public const string SelfMessage = "self_message";

        /// <summary>The recipient username or conversation id does not
        /// exist (no enumeration of other users' conversations).</summary>
        public const string NotFound = "not_found";

        /// <summary>The recipient has blocked the sender (directional
        /// block enforced server-side). The sender is never told WHO
        /// blocked them beyond this generic code.</summary>
        public const string Blocked = "blocked";

        /// <summary>Malformed text (empty or over 4000 chars).</summary>
        public const string InvalidText = "invalid_text";

        /// <summary>Malformed request: neither conversationId nor
        /// recipientUsername was supplied, or operationId is empty.</summary>
        public const string InvalidRequest = "invalid_request";

        /// <summary>The operationId was already used for a DIFFERENT
        /// message (different text or different conversation). An
        /// operationId identifies exactly one logical operation; the
        /// retry is rejected instead of ACKed with the original row.</summary>
        public const string OperationConflict = "operation_conflict";

        /// <summary>Transient storage failure.</summary>
        public const string Unavailable = "unavailable";
    }

    // ------------------------------------------------------------------
    // Conversation list (M4-T6, P0 MSG-03)
    // ------------------------------------------------------------------

    /// <summary>Payload for "conversations.list". Empty — the server
    /// always returns the CALLER's own PRIVATE conversations; the
    /// caller's identity resolves from the authenticated session and
    /// there is no way to address another user's list.</summary>
    public sealed record ConversationsListRequest();

    /// <summary>One PRIVATE conversation inside
    /// "conversations.list_result". Public data only: the OTHER
    /// participant's username/display name/avatar reference plus the
    /// last message preview and last activity timestamp. Conversations
    /// without any message still appear (preview and timestamp are
    /// null). Ordered by most recent activity (newest first).</summary>
    public sealed record ConversationListItem(
        long ConversationId,
        string OtherUsername,
        string OtherDisplayName,
        string? AvatarPath,
        string? LastMessagePreview,
        DateTimeOffset? LastMessageAtUtc);

    /// <summary>Payload for "conversations.list_result". Success=false
    /// carries an ErrorCode (e.g. "unauthorized", "unavailable") and
    /// an empty list.</summary>
    public sealed record ConversationsListResult(
        bool Success,
        string ErrorCode,
        string Message,
        IReadOnlyList<ConversationListItem> Conversations);

    /// <summary>Payload for "conversations.hide" (Round 3 UI): hides
    /// ONE conversation for the CALLER only. Other participants are
    /// unaffected; shared history and attachment files are never
    /// touched. The conversation reappears in the caller's list when
    /// a new message arrives.</summary>
    public sealed record ConversationsHideRequest(long ConversationId);

    /// <summary>Payload for "conversations.hide_result". Success=false
    /// carries an ErrorCode (see ConversationHideStatus).</summary>
    public sealed record ConversationsHideResult(
        bool Success,
        string ErrorCode,
        string Message);

    /// <summary>Outcome codes for conversations.hide (Round 3 UI).</summary>
    public static class ConversationHideStatus
    {
        /// <summary>The conversation is now hidden for the caller.</summary>
        public const string Ok = "ok";

        /// <summary>Authentication required.</summary>
        public const string Unauthorized = "unauthorized";

        /// <summary>Malformed request: the conversation id was missing
        /// or non-positive.</summary>
        public const string InvalidRequest = "invalid_request";

        /// <summary>The conversation does not exist, is soft-deleted,
        /// or the caller is not an ACTIVE member (one generic code —
        /// no enumeration).</summary>
        public const string NotFound = "not_found";

        /// <summary>Transient storage failure.</summary>
        public const string Unavailable = "unavailable";
    }

    // ------------------------------------------------------------------
    // Group creation (M5-T1, P0 GROUP-01)
    // ------------------------------------------------------------------

    /// <summary>Payload for "groups.create" — create a new GROUP
    /// conversation. The creator ALWAYS resolves from the
    /// authenticated identity (never a client-supplied field); only
    /// the creator is added as an active ADMIN member — no other
    /// members are added automatically (M5-T1 rule 10).
    ///
    /// Round 5 (additive, backward compatible): Members optionally
    /// carries the usernames selected in the "Tạo nhóm" form. Null or
    /// empty keeps the M5-T1 creator-only behavior; a non-empty list
    /// adds every resolved user as an ACTIVE MEMBER in the SAME
    /// transaction (no invitation, no approval). MaxMembers (50)
    /// includes the creator.</summary>
    public sealed record GroupsCreateRequest(
        string Name,
        IReadOnlyList<string>? Members = null);

    /// <summary>Payload for "groups.create_result". Success=true
    /// carries the new conversation id, the stored (trimmed) group
    /// name and the creator's account id. Success=false carries an
    /// ErrorCode (see GroupStatus) and zero ids.</summary>
    public sealed record GroupsCreateResult(
        bool Success,
        string ErrorCode,
        string Message,
        long ConversationId,
        string GroupName,
        long CreatorAccountId);

    /// <summary>Outcome codes for group creation (M5-T1).</summary>
    public static class GroupStatus
    {
        /// <summary>The group was created.</summary>
        public const string Ok = "ok";

        /// <summary>Authentication required.</summary>
        public const string Unauthorized = "unauthorized";

        /// <summary>Malformed name (empty, whitespace-only, or over
        /// 100 characters after trimming — the conversations.name
        /// column bound).</summary>
        public const string InvalidName = "invalid_name";

        /// <summary>Malformed request: the name field was missing
        /// from the payload.</summary>
        public const string InvalidRequest = "invalid_request";

        /// <summary>Round 5: one of the selected member usernames does
        /// not resolve to an existing account. Nothing was persisted
        /// (the whole creation rolled back).</summary>
        public const string MemberNotFound = "member_not_found";

        /// <summary>Round 5: the selected member list contains
        /// duplicates, the creator themselves, or exceeds
        /// GroupRules.MaxMembers (50, including the creator). Nothing
        /// was persisted.</summary>
        public const string InvalidMembers = "invalid_members";

        /// <summary>Transient storage failure (the creation was
        /// rolled back — no orphan conversation or membership).</summary>
        public const string Unavailable = "unavailable";
    }

    // ------------------------------------------------------------------
    // Group list (Round 3 UI)
    // ------------------------------------------------------------------

    /// <summary>Payload for "groups.list". Empty — the server always
    /// returns the CALLER's own ACTIVE group memberships in live
    /// GROUP conversations; the caller resolves from the
    /// authenticated identity.</summary>
    public sealed record GroupsListRequest();

    /// <summary>One ACTIVE group membership inside
    /// "groups.list_result". Public data only: the group's
    /// conversation id, name, the caller's role and the last message
    /// preview/timestamp (null when the group has no messages
    /// yet).</summary>
    public sealed record GroupListItem(
        long ConversationId,
        string GroupName,
        string Role,
        string? LastMessagePreview,
        DateTimeOffset? LastMessageAtUtc);

    /// <summary>Payload for "groups.list_result". Success=false
    /// carries an ErrorCode and an empty list.</summary>
    public sealed record GroupsListResult(
        bool Success,
        string ErrorCode,
        string Message,
        IReadOnlyList<GroupListItem> Groups);

    // ------------------------------------------------------------------
    // Direct member addition (Round 4 UI — no invitation/approval)
    // ------------------------------------------------------------------

    /// <summary>Payload for "groups.add_member" — DIRECT addition of a
    /// user into a live GROUP (Round 4 policy: no invitation, no admin
    /// approval). The caller (group creator or any ACTIVE member) and
    /// the target both resolve server-side — the caller from the
    /// authenticated identity, the target from the normalized
    /// username. The target becomes an ACTIVE MEMBER immediately with
    /// a fresh history_access_from interval per the history policy.</summary>
    public sealed record GroupsAddMemberRequest(
        long ConversationId,
        string TargetUsername);

    /// <summary>Payload for "groups.add_member_result". Success=false
    /// carries an ErrorCode (see GroupAddMemberStatus) and zero ids.</summary>
    public sealed record GroupsAddMemberResult(
        bool Success,
        string ErrorCode,
        string Message,
        long ConversationId,
        string TargetUsername);

    /// <summary>Outcome codes for direct member addition (Round 4).
    /// Deliberately a SEPARATE code family from the legacy invitation
    /// flow so the two policies can never be confused.</summary>
    public static class GroupAddMemberStatus
    {
        /// <summary>The target is now an ACTIVE MEMBER.</summary>
        public const string Ok = "ok";

        /// <summary>Authentication required.</summary>
        public const string Unauthorized = "unauthorized";

        /// <summary>The conversation does not exist, is PRIVATE, or
        /// is soft-deleted (no enumeration of other groups).</summary>
        public const string GroupNotFound = "group_not_found";

        /// <summary>The caller has no ACTIVE membership in the group
        /// (covers former members with left_at != NULL).</summary>
        public const string NotMember = "not_member";

        /// <summary>The target account does not exist.</summary>
        public const string TargetNotFound = "target_not_found";

        /// <summary>The caller addressed themselves.</summary>
        public const string SelfAdd = "self_add";

        /// <summary>The target is already an ACTIVE member of the
        /// group (a past membership with left_at != NULL does not
        /// count — rejoin creates a NEW interval).</summary>
        public const string AlreadyMember = "already_member";

        /// <summary>The group already has the maximum number of
        /// ACTIVE members (GroupRules.MaxMembers = 50).</summary>
        public const string GroupFull = "group_full";

        /// <summary>Malformed request payload.</summary>
        public const string InvalidRequest = "invalid_request";

        /// <summary>Transient storage failure (rolled back).</summary>
        public const string Unavailable = "unavailable";
    }

    // ------------------------------------------------------------------
    // Active member listing (Round 4 UI — View Members window)
    // ------------------------------------------------------------------

    /// <summary>Payload for "groups.members" — list the ACTIVE
    /// members of one live GROUP. Only an ACTIVE member of that group
    /// may list them; the caller resolves from the authenticated
    /// identity.</summary>
    public sealed record GroupsMembersRequest(long ConversationId);

    /// <summary>One ACTIVE member inside "groups.members_result".
    /// Public data only: username, display name, role and the online
    /// flag. Never account ids, emails or membership metadata.</summary>
    public sealed record GroupMemberItem(
        string Username,
        string DisplayName,
        string Role,
        bool Online);

    /// <summary>Payload for "groups.members_result". Success=false
    /// carries an ErrorCode (see GroupAddMemberStatus — the same code
    /// family as the direct-add path) and an empty list.</summary>
    public sealed record GroupsMembersResult(
        bool Success,
        string ErrorCode,
        string Message,
        string GroupName,
        IReadOnlyList<GroupMemberItem> Members);

    // ------------------------------------------------------------------
    // Group invitations (M5-T2, P0 GROUP-01 workflow)
    // ------------------------------------------------------------------

    /// <summary>Payload for "groups.invite" — an ACTIVE group member
    /// (ADMIN or MEMBER) invites a user by username into an active
    /// GROUP. The inviter resolves from the authenticated identity;
    /// the target is resolved server-side from the username
    /// (normalized) — client-supplied account ids are never trusted.
    /// The invitation is stored as INVITED; membership creation
    /// happens only after admin approval (M5-T3).</summary>
    public sealed record GroupInviteRequest(
        long ConversationId,
        string TargetUsername);

    /// <summary>Payload for "groups.list_invitations". Empty — the
    /// server always returns the CALLER's incoming invitations; the
    /// target resolves from the authenticated identity and there is
    /// no way to address another user's invitation inbox.</summary>
    public sealed record GroupListInvitationsRequest();

    /// <summary>Payload for "groups.respond_invitation". Accept=true
    /// moves INVITED → WAITING_APPROVAL (admin approval is M5-T3);
    /// Accept=false moves INVITED → DECLINED. Only the invited
    /// target may respond (enforced server-side).</summary>
    public sealed record GroupRespondInvitationRequest(
        long InvitationId,
        bool Accept);

    /// <summary>One incoming group invitation inside
    /// "groups.invitation_result". Public data only: the group name,
    /// the inviter's username and the creation time.</summary>
    public sealed record GroupInvitationItem(
        long InvitationId,
        long ConversationId,
        string GroupName,
        string InviterUsername,
        DateTimeOffset CreatedAtUtc,
        string Status,
        // Username privacy (P0): additive, wire-compatible display
        // name of the inviter (empty when the profile has none).
        string InviterDisplayName = "");

    /// <summary>Payload for "groups.invitation_result" — the single
    /// response type for groups.invite, groups.list_invitations and
    /// groups.respond_invitation. Success=false carries an ErrorCode
    /// (see GroupInvitationStatus) and an empty list; Items is
    /// non-empty only for a successful list_invitations.</summary>
    public sealed record GroupsInvitationResult(
        bool Success,
        string ErrorCode,
        string Message,
        IReadOnlyList<GroupInvitationItem> Items);

    /// <summary>Outcome codes for group invitations (M5-T2).</summary>
    public static class GroupInvitationStatus
    {
        /// <summary>The operation succeeded.</summary>
        public const string Ok = "ok";

        /// <summary>Authentication required.</summary>
        public const string Unauthorized = "unauthorized";

        /// <summary>The conversation does not exist, is PRIVATE, or
        /// is soft-deleted (no enumeration of other groups).</summary>
        public const string GroupNotFound = "group_not_found";

        /// <summary>The invited account does not exist.</summary>
        public const string TargetNotFound = "target_not_found";

        /// <summary>The caller addressed themselves.</summary>
        public const string SelfInvite = "self_invite";

        /// <summary>The target is already an ACTIVE member of the
        /// group (a past membership with left_at != NULL does not
        /// count).</summary>
        public const string AlreadyMember = "already_member";

        /// <summary>An active invitation (INVITED or
        /// WAITING_APPROVAL) already exists for the same
        /// (conversation, target) — enforced by
        /// UX_group_join_requests_active.</summary>
        public const string DuplicateInvitation = "duplicate_invitation";

        /// <summary>The caller is not an ACTIVE member of the group
        /// (covers former members with left_at != NULL).</summary>
        public const string NotMember = "not_member";

        /// <summary>The invitation id does not exist or is not
        /// addressed to the caller.</summary>
        public const string InvitationNotFound = "invitation_not_found";

        /// <summary>The invitation is no longer INVITED (invalid
        /// state transition — never silently accepted).</summary>
        public const string InvalidState = "invalid_state";

        /// <summary>Malformed request payload.</summary>
        public const string InvalidRequest = "invalid_request";

        /// <summary>Transient storage failure.</summary>
        public const string Unavailable = "unavailable";
    }

    // ------------------------------------------------------------------
    // Admin approval & membership (M5-T3, P0 GROUP-01 workflow)
    // ------------------------------------------------------------------

    /// <summary>Payload for "groups.list_approvals". Empty — the
    /// server returns the WAITING_APPROVAL invitations of all groups
    /// where the CALLER is an ACTIVE ADMIN; the admin resolves from
    /// the authenticated identity and there is no way to address
    /// another admin's queue.</summary>
    public sealed record GroupListApprovalsRequest();

    /// <summary>Payload for "groups.review_invitation". Approve=true
    /// moves WAITING_APPROVAL → APPROVED and creates the target's
    /// MEMBER membership atomically (max 50 active members enforced);
    /// Approve=false moves WAITING_APPROVAL → REJECTED with no
    /// membership. ShareAllHistory is the admin's history-sharing
    /// choice (meaningful only on approval; forced false on
    /// rejection). Only an ACTIVE ADMIN of the invitation's group may
    /// review (enforced server-side).</summary>
    public sealed record GroupReviewInvitationRequest(
        long InvitationId,
        bool Approve,
        bool ShareAllHistory);

    /// <summary>One pending admin approval inside
    /// "groups.approval_result". Public data only: the group name,
    /// the invited user's username, the inviter's username and the
    /// invitation creation time.</summary>
    public sealed record GroupApprovalItem(
        long InvitationId,
        long ConversationId,
        string GroupName,
        string InvitedUsername,
        string InviterUsername,
        DateTimeOffset CreatedAtUtc,
        // Username privacy (P0): additive, wire-compatible display
        // names (empty when the profile has none).
        string InvitedDisplayName = "",
        string InviterDisplayName = "");

    /// <summary>Payload for "groups.approval_result" — the single
    /// response type for groups.list_approvals and
    /// groups.review_invitation. Success=false carries an ErrorCode
    /// (see GroupApprovalStatus) and an empty list; Items is
    /// non-empty only for a successful list_approvals.</summary>
    public sealed record GroupsApprovalResult(
        bool Success,
        string ErrorCode,
        string Message,
        IReadOnlyList<GroupApprovalItem> Items);

    /// <summary>Outcome codes for admin approval (M5-T3).</summary>
    public static class GroupApprovalStatus
    {
        /// <summary>The operation succeeded.</summary>
        public const string Ok = "ok";

        /// <summary>Authentication required.</summary>
        public const string Unauthorized = "unauthorized";

        /// <summary>The conversation does not exist, is PRIVATE, or
        /// is soft-deleted (no enumeration of other groups).</summary>
        public const string GroupNotFound = "group_not_found";

        /// <summary>The caller is not an ACTIVE ADMIN of the
        /// invitation's group (MEMBER, former member, or admin of a
        /// different group — one generic code, no enumeration).</summary>
        public const string NotAdmin = "not_admin";

        /// <summary>The invitation id does not exist.</summary>
        public const string InvitationNotFound = "invitation_not_found";

        /// <summary>The invitation is no longer WAITING_APPROVAL
        /// (invalid state transition — never silently accepted).</summary>
        public const string InvalidState = "invalid_state";

        /// <summary>The target is already an ACTIVE member of the
        /// group.</summary>
        public const string AlreadyMember = "already_member";

        /// <summary>The group already has the maximum number of
        /// ACTIVE members (approved decision: 50).</summary>
        public const string GroupFull = "group_full";

        /// <summary>Malformed request payload.</summary>
        public const string InvalidRequest = "invalid_request";

        /// <summary>Transient storage failure (rolled back).</summary>
        public const string Unavailable = "unavailable";
    }

    // ------------------------------------------------------------------
    // Group messaging (M5-T4, P0 GROUP-02)
    // ------------------------------------------------------------------

    /// <summary>Payload for "groups.send" — an ACTIVE member of a
    /// live GROUP sends a text message into the group. The sender
    /// ALWAYS resolves from the authenticated identity (never a
    /// client-supplied field). operationId is the client idempotency
    /// token — a retry with the same (sender, operationId) returns
    /// the original message instead of duplicating it
    /// (UX_messages_sender_operation).</summary>
    public sealed record GroupSendRequest(
        long ConversationId,
        Guid OperationId,
        string Text);

    /// <summary>Payload for "groups.send_result" — the ACK to
    /// groups.send. Success=false carries an ErrorCode (see
    /// GroupMessageStatus) and zero ids. Success=true always carries
    /// the persisted message id, the conversation id and the creation
    /// timestamp of the stored row.</summary>
    public sealed record GroupSendResult(
        bool Success,
        string ErrorCode,
        string Message,
        long MessageId,
        long ConversationId,
        Guid OperationId,
        DateTimeOffset CreatedAtUtc);

    /// <summary>Payload for "groups.received" — the server-push event
    /// delivered to each ONLINE ACTIVE member (except the sender)
    /// after the message is persisted and the sender ACKed.
    /// RequestId is empty (unsolicited event).</summary>
    public sealed record GroupReceivedEvent(
        long MessageId,
        long ConversationId,
        string GroupName,
        long SenderAccountId,
        string SenderUsername,
        string Text,
        DateTimeOffset CreatedAtUtc,
        string MessageType = "TEXT",
        // Username privacy (P0): additive, wire-compatible display name
        // of the sender (empty when the profile has none).
        string SenderDisplayName = "");

    /// <summary>Outcome codes for group messaging (M5-T4).</summary>
    public static class GroupMessageStatus
    {
        /// <summary>The message was persisted (or already existed for
        /// this operationId — idempotent retry).</summary>
        public const string Ok = "ok";

        /// <summary>Authentication required.</summary>
        public const string Unauthorized = "unauthorized";

        /// <summary>The conversation does not exist, is PRIVATE, or
        /// is soft-deleted (no enumeration of other groups).</summary>
        public const string GroupNotFound = "group_not_found";

        /// <summary>The caller is not an ACTIVE member of the group
        /// (covers former members with left_at != NULL — one generic
        /// code, no enumeration).</summary>
        public const string NotMember = "not_member";

        /// <summary>Malformed text (empty or over 4000 chars).</summary>
        public const string InvalidText = "invalid_text";

        /// <summary>Malformed request: conversationId or operationId
        /// missing/empty.</summary>
        public const string InvalidRequest = "invalid_request";

        /// <summary>The operationId was already used for a DIFFERENT
        /// message (different text or different conversation). An
        /// operationId identifies exactly one logical operation; the
        /// retry is rejected instead of ACKed with the original row.</summary>
        public const string OperationConflict = "operation_conflict";

        /// <summary>Transient storage failure.</summary>
        public const string Unavailable = "unavailable";
    }

    // ------------------------------------------------------------------
    // Group history (M5-T5, P0 GROUP-03)
    // ------------------------------------------------------------------

    /// <summary>Payload for "groups.history_get". Keyset pagination:
    /// beforeMessageId=null returns the NEWEST page; otherwise messages
    /// with id &lt; beforeMessageId. Limit is clamped server-side to
    /// 1..50 (default 50). The server resolves the caller from the
    /// authenticated identity and enforces the membership
    /// history_access_from boundary in the database query.</summary>
    public sealed record GroupHistoryRequest(
        long ConversationId,
        long? BeforeMessageId,
        int? Limit);

    /// <summary>One message row inside "groups.history_result".
    /// Public data only.</summary>
    public sealed record GroupMessageItem(
        long MessageId,
        long SenderAccountId,
        string SenderUsername,
        string Text,
        DateTimeOffset CreatedAtUtc,
        string MessageType = "TEXT",
        // Username privacy (P0): additive, wire-compatible display name
        // of the sender (empty when the profile has none).
        string SenderDisplayName = "",
        // M7-01: additive, wire-compatible reaction summary — shared
        // emoji counts (only count > 0, canonical order) and the
        // CALLER's own reaction (null when none). Null Counts = the
        // message carries no reactions.
        IReadOnlyList<ReactionCountItem>? ReactionCounts = null,
        string? MyReaction = null,
        // M7-02: additive, wire-compatible recall marker (same
        // semantics as on PrivateMessageItem).
        bool Recalled = false);

    /// <summary>Payload for "groups.history_result". Messages are
    /// ordered oldest → newest within the page (same convention as
    /// private.history_result). HasMore comes from the repository's
    /// limit+1 probe, so an exactly-full final page is NOT misreported
    /// as having more history.</summary>
    public sealed record GroupHistoryResult(
        bool Success,
        string ErrorCode,
        string Message,
        IReadOnlyList<GroupMessageItem> Messages,
        bool HasMore);

    /// <summary>Outcome codes for group history (M5-T5).</summary>
    public static class GroupHistoryStatus
    {
        /// <summary>The history page was loaded.</summary>
        public const string Ok = "ok";

        /// <summary>Authentication required.</summary>
        public const string Unauthorized = "unauthorized";

        /// <summary>The conversation does not exist, is PRIVATE, or
        /// is soft-deleted (no enumeration of other groups).</summary>
        public const string GroupNotFound = "group_not_found";

        /// <summary>The caller is not an ACTIVE member of the group
        /// (covers former members with left_at != NULL — one generic
        /// code, no enumeration).</summary>
        public const string NotMember = "not_member";

        /// <summary>Malformed request payload.</summary>
        public const string InvalidRequest = "invalid_request";

        /// <summary>Transient storage failure.</summary>
        public const string Unavailable = "unavailable";
    }

    // ------------------------------------------------------------------
    // Group management & membership revocation (M5-T6, P0 GROUP-04)
    // ------------------------------------------------------------------

    /// <summary>Payload for "groups.leave" — the authenticated caller
    /// leaves the group (left_at = now). The last ACTIVE ADMIN cannot
    /// leave while no other ACTIVE ADMIN remains (O1/O2).</summary>
    public sealed record GroupLeaveRequest(
        long ConversationId);

    /// <summary>Payload for "groups.remove_member" — an ACTIVE ADMIN
    /// removes another ACTIVE member by username (left_at = now).
    /// Equal ADMINs may remove each other; the last ADMIN is
    /// protected (O2).</summary>
    public sealed record GroupRemoveMemberRequest(
        long ConversationId,
        string TargetUsername);

    /// <summary>Payload for "groups.set_role" — an ACTIVE ADMIN
    /// promotes a MEMBER to ADMIN or demotes an ADMIN to MEMBER.
    /// Self-demotion is allowed only when another ACTIVE ADMIN
    /// remains (O1); at most 3 ACTIVE ADMINs (O7).</summary>
    public sealed record GroupSetRoleRequest(
        long ConversationId,
        string TargetUsername,
        string NewRole);

    /// <summary>Payload for "groups.delete" — an ACTIVE ADMIN
    /// soft-deletes the group (deleted_at = now). Pending
    /// INVITED/WAITING_APPROVAL requests become CANCELLED atomically
    /// (O4); terminal history is preserved (O6).</summary>
    public sealed record GroupDeleteRequest(
        long ConversationId);

    /// <summary>Payload for "groups.transfer_admin" — the current
    /// ACTIVE ADMIN transfers ownership to an ACTIVE MEMBER (single-
    /// ADMIN ownership model). The caller and the successor BOTH
    /// resolve server-side (authenticated identity / normalized
    /// username) — client-supplied ids are never trusted. When
    /// <see cref="LeaveAfterTransfer"/> is true the old ADMIN also
    /// leaves the group in the SAME transaction (transfer-and-leave:
    /// no intermediate ownerless state). Responds with the existing
    /// groups.management_result.</summary>
    public sealed record GroupsTransferAdminRequest(
        long ConversationId,
        string TargetUsername,
        bool LeaveAfterTransfer = false);

    /// <summary>Payload for "groups.management_result" — the single
    /// response type for groups.leave, groups.remove_member,
    /// groups.set_role and groups.delete. Success=false carries an
    /// ErrorCode (see GroupManagementStatus) and no data.</summary>
    public sealed record GroupManagementResult(
        bool Success,
        string ErrorCode,
        string Message);

    /// <summary>Outcome codes for group management (M5-T6).</summary>
    public static class GroupManagementStatus
    {
        /// <summary>The operation was applied and committed.</summary>
        public const string Ok = "ok";

        /// <summary>Authentication required.</summary>
        public const string Unauthorized = "unauthorized";

        /// <summary>The conversation does not exist, is PRIVATE, or
        /// is already soft-deleted (no enumeration of other
        /// groups).</summary>
        public const string GroupNotFound = "group_not_found";

        /// <summary>The caller has no ACTIVE membership in the group
        /// (covers former members with left_at != NULL).</summary>
        public const string NotMember = "not_member";

        /// <summary>The operation requires the ADMIN role and the
        /// caller is an ACTIVE MEMBER.</summary>
        public const string NotAdmin = "not_admin";

        /// <summary>The target account does not exist.</summary>
        public const string TargetNotFound = "target_not_found";

        /// <summary>The target has no ACTIVE membership (already
        /// left, already removed, or never a member).</summary>
        public const string NotActiveMember = "not_active_member";

        /// <summary>The requested role is not ADMIN or MEMBER.</summary>
        public const string InvalidRole = "invalid_role";

        /// <summary>The last ACTIVE ADMIN cannot leave, be removed or
        /// be demoted while no other ACTIVE ADMIN remains
        /// (O1/O2).</summary>
        public const string LastAdmin = "last_admin";

        /// <summary>Promotion would exceed the 3-ACTIVE-ADMIN cap
        /// (O7).</summary>
        public const string AdminLimitReached = "admin_limit_reached";

        /// <summary>The operation is no longer part of the approved
        /// authorization model (single-ADMIN ownership): ad-hoc
        /// promote/demote via groups.set_role was disabled — use
        /// groups.transfer_admin instead.</summary>
        public const string UnsupportedOperation = "unsupported_operation";

        /// <summary>Malformed request payload.</summary>
        public const string InvalidRequest = "invalid_request";

        /// <summary>Transient storage failure.</summary>
        public const string Unavailable = "unavailable";
    }

    // ------------------------------------------------------------------
    // Group management push events (M6-T3, O3 — deferred from M5-T6)
    // ------------------------------------------------------------------

    /// <summary>Payload for "groups.event" — the server-push event
    /// delivered to each ONLINE ACTIVE member (except the actor)
    /// AFTER a successful group-management DB commit. RequestId is
    /// empty (unsolicited event).
    ///
    /// SECURITY: the payload carries only public data (usernames,
    /// role names, the group name). A removed member is NEVER a
    /// recipient — the member list is read inside the per-group
    /// delivery gate AFTER the revocation commit, so the removed
    /// member is already excluded (O5). Membership is never leaked:
    /// recipients only learn about the one member the event names.</summary>
    public sealed record GroupEvent(
        string EventType,
        long ConversationId,
        string GroupName,
        string ActorUsername,
        string TargetUsername,
        string? NewRole,
        // Username privacy (P0 / RULE 15): additive, wire-compatible
        // display names for the system notification. Empty when the
        // profile has none — the client falls back to a neutral label.
        // Login usernames are NEVER rendered by the client.
        string ActorDisplayName = "",
        string TargetDisplayName = "");

    /// <summary>Event types carried in <see cref="GroupEvent.EventType"/>
    /// (M6-T3, O3).</summary>
    public static class GroupEventTypes
    {
        /// <summary>A member was added (invitation approved).</summary>
        public const string MemberAdded = "member_added";

        /// <summary>A member was removed by an admin.</summary>
        public const string MemberRemoved = "member_removed";

        /// <summary>A member left the group.</summary>
        public const string MemberLeft = "member_left";

        /// <summary>A member's role changed (ADMIN/MEMBER).</summary>
        public const string RoleChanged = "role_changed";

        /// <summary>The group was soft-deleted by an admin.</summary>
        public const string GroupDeleted = "group_deleted";

        /// <summary>A member was banned by an admin (approved ban
        /// decision).</summary>
        public const string MemberBanned = "member_banned";

        /// <summary>A ban was lifted by an admin (approved ban
        /// decision).</summary>
        public const string MemberUnbanned = "member_unbanned";
    }

    // ------------------------------------------------------------------
    // Group bans (approved decision: sole ADMIN bans/unbans users)
    // ------------------------------------------------------------------

    /// <summary>Payload for "groups.ban" — ban a user from one live
    /// GROUP. The caller (ACTIVE ADMIN) and the target both resolve
    /// server-side. The ban INSERT and the target's membership end are
    /// written atomically; a banned user cannot be re-added or re-join
    /// while the ban is active.</summary>
    public sealed record GroupsBanRequest(
        long ConversationId,
        string TargetUsername,
        string? Reason = null);

    /// <summary>Payload for "groups.unban" — lift an ACTIVE ban. The
    /// target is NOT re-added as a member; a fresh add/invite is
    /// required afterwards.</summary>
    public sealed record GroupsUnbanRequest(
        long ConversationId,
        string TargetUsername);

    /// <summary>Payload for "groups.list_bans" — list the ACTIVE bans
    /// of one live GROUP. Only an ACTIVE member of that group may list
    /// them.</summary>
    public sealed record GroupsListBansRequest(long ConversationId);

    /// <summary>One ACTIVE ban inside "groups.list_bans_result".
    /// Public data only: username, display name, reason, banned-at.
    /// Never account ids.</summary>
    public sealed record GroupBanItem(
        string Username,
        string DisplayName,
        string? Reason,
        DateTimeOffset BannedAtUtc);

    /// <summary>Payload for "groups.list_bans_result". Success=false
    /// carries an ErrorCode (see GroupManagementStatus — the same code
    /// family as the other group-management paths) and an empty
    /// list.</summary>
    public sealed record GroupsListBansResult(
        bool Success,
        string ErrorCode,
        string Message,
        string GroupName,
        IReadOnlyList<GroupBanItem> Bans);

    /// <summary>Outcome codes specific to the ban feature. Reuses the
    /// GroupManagementStatus family where the semantics match; these
    /// codes cover the ban-specific rejections.</summary>
    public static class GroupBanStatus
    {
        /// <summary>The ban was applied / lifted and committed.</summary>
        public const string Ok = GroupManagementStatus.Ok;

        /// <summary>The target already has an ACTIVE ban in this
        /// group.</summary>
        public const string AlreadyBanned = "already_banned";

        /// <summary>The target has no ACTIVE ban to lift.</summary>
        public const string NotBanned = "not_banned";

        /// <summary>An ACTIVE ADMIN cannot be banned (single-ADMIN
        /// ownership model).</summary>
        public const string AdminBanNotAllowed = "admin_ban_not_allowed";
    }

    // ------------------------------------------------------------------
    // Attachment transfer tokens (M6-T2d-1, P0 MEDIA-03/04)
    // ------------------------------------------------------------------

    /// <summary>Payload for "file.upload_token" — request a single-use,
    /// claim-bound upload token for one conversation. The server binds
    /// the conversation id, the client idempotency operationId, the
    /// original filename (extension allowlist) and the declared size
    /// into the token claims; none of them can be changed afterwards.</summary>
    public sealed record FileUploadTokenRequest(
        long ConversationId,
        string OriginalFileName,
        long DeclaredSizeBytes,
        Guid OperationId);

    /// <summary>Payload for "file.download_token" — request a single-use,
    /// claim-bound download token for one attachment message. The server
    /// resolves the message's attachment server-side; the client never
    /// supplies a storage name.</summary>
    public sealed record FileDownloadTokenRequest(long MessageId);

    /// <summary>Payload for "file.token_result" — the single response
    /// type for both token requests. On success it carries the transfer
    /// token plus the dedicated file-transfer TLS endpoint and the
    /// attachment metadata the client needs for the binary phase.
    /// SECURITY: the response NEVER contains the server storage name or
    /// any other internal claim — those stay server-side in the token.</summary>
    public sealed record FileTokenResult(
        bool Success,
        string ErrorCode,
        string Message,
        string? TransferToken,
        string? Host,
        int? Port,
        string? ContentType,
        long? SizeBytes,
        long? ConversationId,
        Guid OperationId);

    // ------------------------------------------------------------------
    // Read cursors & unread counts (M6-T3, NOTI-04, SDD-017)
    // ------------------------------------------------------------------

    /// <summary>Payload for "private.mark_read" — advance the caller's
    /// read cursor for one conversation (PRIVATE or GROUP) to
    /// MessageId. The server resolves the caller from the authenticated
    /// identity; the cursor advances monotonically (never regresses)
    /// and only for ACTIVE members.</summary>
    public sealed record MarkReadRequest(
        long ConversationId,
        long MessageId);

    /// <summary>Payload for "private.unread_count_get" — request the
    /// caller's unread count for one conversation (PRIVATE or GROUP).
    /// The server resolves the caller from the authenticated
    /// identity.</summary>
    public sealed record UnreadCountRequest(
        long ConversationId);

    /// <summary>Payload for "private.unread_count_result" — the single
    /// response type for both private.mark_read (UnreadCount is null)
    /// and private.unread_count_get. On success for a count request,
    /// UnreadCount carries the number of authorized messages after the
    /// caller's read cursor, excluding the caller's own messages and
    /// soft-deleted rows (SDD-017).</summary>
    public sealed record UnreadCountResult(
        bool Success,
        string ErrorCode,
        string Message,
        long? UnreadCount);

    /// <summary>Outcome codes for read cursors / unread counts
    /// (M6-T3).</summary>
    public static class UnreadStatus
    {
        /// <summary>The operation succeeded.</summary>
        public const string Ok = "ok";

        /// <summary>Authentication required.</summary>
        public const string Unauthorized = "unauthorized";

        /// <summary>Malformed request payload.</summary>
        public const string InvalidRequest = "invalid_request";

        /// <summary>The conversation does not exist, is of the wrong
        /// type, or is soft-deleted (one generic code — no
        /// enumeration).</summary>
        public const string ConversationNotFound = "conversation_not_found";

        /// <summary>The caller has no ACTIVE membership (non-member or
        /// former member — one generic code, no enumeration).</summary>
        public const string NotMember = "not_member";

        /// <summary>Transient storage failure — the caller may
        /// retry.</summary>
        public const string Unavailable = "unavailable";
    }

    /// <summary>Outcome codes for attachment token issuance (M6-T2d-1).
    /// The codes deliberately mirror the authorization statuses without
    /// exposing which check failed internally.</summary>
    public static class FileTokenStatus
    {
        /// <summary>A claim-bound token was issued.</summary>
        public const string Ok = "ok";

        /// <summary>Authentication required.</summary>
        public const string Unauthorized = "unauthorized";

        /// <summary>Malformed request payload (missing fields, empty
        /// filename, non-positive size, empty operationId).</summary>
        public const string InvalidRequest = "invalid_request";

        /// <summary>The original filename is malformed (empty, control
        /// characters, path separators).</summary>
        public const string InvalidFileName = "invalid_file_name";

        /// <summary>The file extension is not on the approved
        /// allowlist.</summary>
        public const string UnsupportedFileType = "unsupported_file_type";

        /// <summary>The declared size exceeds the 100 MiB attachment
        /// cap (or is non-positive).</summary>
        public const string FileTooLarge = "file_too_large";

        /// <summary>The conversation does not exist, is of the wrong
        /// type, or is soft-deleted (one generic code — no
        /// enumeration).</summary>
        public const string ConversationNotFound = "conversation_not_found";

        /// <summary>The caller has no ACTIVE membership (groups) or is
        /// not an active participant (private); for downloads this also
        /// covers the group history boundary.</summary>
        public const string NotMember = "not_member";

        /// <summary>A bidirectional block exists between the caller and
        /// the other PRIVATE participant.</summary>
        public const string Blocked = "blocked";

        /// <summary>The requested attachment message does not exist, is
        /// soft-deleted, or carries no attachment.</summary>
        public const string AttachmentNotFound = "attachment_not_found";

        /// <summary>Transient storage failure — the caller may
        /// retry.</summary>
        public const string Unavailable = "unavailable";
    }

    // ------------------------------------------------------------------
    // Errors
    // ------------------------------------------------------------------

    /// <summary>Payload for "error".</summary>
    public sealed record ErrorPayload(string Message);

    // ------------------------------------------------------------------
    // Message reactions (M7-01)
    // ------------------------------------------------------------------

    /// <summary>Payload for "messages.reaction_set" — an EXPLICIT
    /// desired-state request (M7-01): Emoji non-empty sets/replaces the
    /// caller's one reaction on the message; Emoji null or empty
    /// REMOVES it. The server never toggles on a retried request —
    /// the UI interprets clicking the same emoji as removal and sends
    /// the remove form.</summary>
    public sealed record ReactionSetRequest(
        long ConversationId,
        long MessageId,
        string? Emoji);

    /// <summary>Payload for "messages.reaction_result" — the single
    /// solicited response to messages.reaction_set. On success
    /// (Success=true) Counts carries the message's shared reaction
    /// summary AFTER the commit and MyEmoji the caller's own reaction
    /// (null when removed). On failure both are null.</summary>
    public sealed record ReactionResult(
        bool Success,
        string ErrorCode,
        string Message,
        long MessageId,
        long ConversationId,
        IReadOnlyList<ReactionCountItem>? Counts,
        string? MyEmoji);

    /// <summary>One emoji → count row of a reaction summary. Only
    /// emojis with count &gt; 0 are included, in the canonical picker
    /// order (👍 ❤️ 😂 😮 😢 😡).</summary>
    public sealed record ReactionCountItem(
        string Emoji,
        int Count);

    /// <summary>Payload for "messages.reaction_updated" — the
    /// UNSOLICITED server-push event sent to ONLINE authorized viewers
    /// after the reaction commit. RequestId is empty. Counts is the
    /// SHARED summary (identical for every recipient); MyEmoji is the
    /// RECIPIENT's own reaction (resolved per recipient, null when
    /// they have none) — never the actor's selection.</summary>
    public sealed record ReactionUpdatedEvent(
        long MessageId,
        long ConversationId,
        bool IsGroup,
        IReadOnlyList<ReactionCountItem> Counts,
        string? MyEmoji);

    /// <summary>Outcome codes for message reactions (M7-01). Generic
    /// codes only — no enumeration of other users' conversations or
    /// messages.</summary>
    public static class ReactionStatus
    {
        /// <summary>The reaction was set, replaced or removed.</summary>
        public const string Ok = "ok";

        /// <summary>Authentication required.</summary>
        public const string Unauthorized = "unauthorized";

        /// <summary>Malformed request payload (non-positive ids, emoji
        /// not on the approved 6-emoji set, emoji longer than the
        /// column allows).</summary>
        public const string InvalidRequest = "invalid_request";

        /// <summary>The conversation does not exist, is of the wrong
        /// type, or is soft-deleted (one generic code — no
        /// enumeration).</summary>
        public const string ConversationNotFound = "conversation_not_found";

        /// <summary>The caller has no ACTIVE membership, is banned, or
        /// the message is outside the caller's authorized visible
        /// range (hidden history, deleted, SYSTEM row) — one generic
        /// code, no disclosure of why.</summary>
        public const string NotMember = "not_member";

        /// <summary>The target message does not exist (or is not
        /// visible to the caller) — one generic code.</summary>
        public const string MessageNotFound = "message_not_found";

        /// <summary>Transient storage failure — the caller may
        /// retry.</summary>
        public const string Unavailable = "unavailable";
    }

    // ------------------------------------------------------------------
    // Message deletion (M7-02)
    // ------------------------------------------------------------------

    /// <summary>Payload for "messages.delete" — a BATCH deletion request
    /// (M7-02). Mode "for_me" hides every listed message for the CALLER
    /// only (per-user rows; never pushed to other accounts). Mode
    /// "for_everyone" recalls every listed message in place — allowed
    /// ONLY when every target was sent by the caller (mixed-owner batches
    /// are rejected atomically, never downgraded). MessageIds are
    /// deduplicated server-side; the batch size is bounded.</summary>
    public sealed record MessagesDeleteRequest(
        long ConversationId,
        IReadOnlyList<long> MessageIds,
        string Mode);

    /// <summary>Payload for "messages.delete_result" — the single
    /// solicited response to messages.delete. On success DeletedIds
    /// carries the DEDUPLICATED ids actually applied (a repeated,
    /// already-applied deletion returns them again — retries are safe
    /// and idempotent). On failure it is empty and nothing was changed
    /// (batch atomicity).</summary>
    public sealed record MessagesDeleteResult(
        bool Success,
        string ErrorCode,
        string Message,
        long ConversationId,
        string Mode,
        IReadOnlyList<long> DeletedIds);

    /// <summary>Payload for "messages.deleted" — the UNSOLICITED
    /// server-push event sent to ONLINE authorized viewers after a
    /// successful RECALL commit (delete-for-me is never pushed — it is
    /// account-private). RequestId is empty. Recipients replace the
    /// message row in place with the recalled placeholder using
    /// MessageId; the sender's other sessions receive the same event.</summary>
    public sealed record MessageDeletedEvent(
        long MessageId,
        long ConversationId,
        bool IsGroup,
        long SenderAccountId);

    /// <summary>Outcome codes for message deletion (M7-02). Generic
    /// codes only — no enumeration of other users' conversations or
    /// messages.</summary>
    public static class MessageDeleteStatus
    {
        /// <summary>The deletion (hide or recall) was applied.</summary>
        public const string Ok = "ok";

        /// <summary>Authentication required.</summary>
        public const string Unauthorized = "unauthorized";

        /// <summary>Malformed request payload (non-positive ids, empty or
        /// oversized batch, unknown mode, duplicates in the raw list are
        /// fine — they are deduplicated, but the deduplicated batch must
        /// still respect the size bound).</summary>
        public const string InvalidRequest = "invalid_request";

        /// <summary>The conversation does not exist, is of the wrong
        /// type, or is soft-deleted (one generic code — no
        /// enumeration).</summary>
        public const string ConversationNotFound = "conversation_not_found";

        /// <summary>The caller has no ACTIVE membership, is banned, or at
        /// least one target is outside the caller's authorized visible
        /// range — one generic code, no disclosure of which target or
        /// why. The WHOLE batch is rejected (atomicity).</summary>
        public const string NotMember = "not_member";

        /// <summary>At least one target message does not exist (or is not
        /// visible to the caller) — one generic code. The WHOLE batch is
        /// rejected (atomicity).</summary>
        public const string MessageNotFound = "message_not_found";

        /// <summary>A "for_everyone" batch contains at least one message
        /// NOT sent by the caller. The whole batch is rejected — the
        /// server never silently downgrades to "for_me".</summary>
        public const string Forbidden = "forbidden";

        /// <summary>Transient storage failure — the caller may
        /// retry.</summary>
        public const string Unavailable = "unavailable";
    }
}

/// <summary>
/// Helpers to build and read typed payloads on <see cref="ChatMessage"/>
/// envelopes without changing the wire format.
/// </summary>
public static class ChatMessageExtensions
{
    /// <summary>
    /// JSON options matching MessageFraming: camelCase property names,
    /// case-insensitive when reading.
    /// </summary>
    /// <remarks>
    /// Note: System.Text.Json in .NET 8 binds missing JSON properties to
    /// default values for record positional parameters without throwing.
    /// Callers that need strict shape validation should use
    /// <see cref="ChatMessageExtensions.TryGetPayload{T}"/> plus explicit
    /// field checks, or wait for .NET 9's RespectNullableAnnotations.
    /// </remarks>
    public static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    /// <summary>
    /// Creates an envelope with a typed payload serialized to the same
    /// camelCase JSON the legacy anonymous-object payloads produce.
    /// </summary>
    public static ChatMessage Create<T>(
        string type,
        string requestId,
        T payload,
        int version = ProtocolVersion.Current)
    {
        return new ChatMessage
        {
            Version = version,
            Type = type,
            RequestId = requestId,
            Payload = JsonSerializer.SerializeToElement(payload, SerializerOptions)
        };
    }

    /// <summary>
    /// Deserializes the envelope payload into a typed DTO.
    /// Returns null when the payload is absent or null.
    /// Throws JsonException when the payload shape does not match.
    /// </summary>
    public static T? GetPayload<T>(this ChatMessage message)
        where T : class
    {
        if (message.Payload.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return null;

        return JsonSerializer.Deserialize<T>(message.Payload.GetRawText(), SerializerOptions);
    }

    /// <summary>
    /// Attempts to deserialize the payload into a typed DTO without throwing.
    /// </summary>
    public static bool TryGetPayload<T>(this ChatMessage message, out T? payload)
        where T : class
    {
        try
        {
            payload = message.GetPayload<T>();
            return payload is not null;
        }
        catch (JsonException)
        {
            payload = null;
            return false;
        }
    }
}
