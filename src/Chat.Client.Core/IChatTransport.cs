using Chat.Protocol;

namespace Chat.Client.Core;

/// <summary>
/// Transport-agnostic response to an authentication request
/// (auth.login / auth.register → auth.result).
/// </summary>
public sealed record AuthResponse(
    bool Success,
    string Code,
    string Message,
    string? Username);

/// <summary>
/// Client-side chat transport abstraction (SAD §3: presentation layer
/// depends on abstractions, not on TcpClient/SslStream).
///
/// Implementations own the connection lifecycle: connect, framed
/// send/receive, and disposal. Exactly one internal receive loop reads
/// from the transport; incoming messages surface through
/// <see cref="MessageReceived"/> and connection loss through
/// <see cref="Disconnected"/>.
/// </summary>
public interface IChatTransport : IAsyncDisposable
{
    /// <summary>Raised for every non-auth server message.</summary>
    event Action<ChatMessage>? MessageReceived;

    /// <summary>Raised once when the connection is lost.</summary>
    event Action? Disconnected;

    /// <summary>True while the transport has a live connection.</summary>
    bool IsConnected { get; }

    /// <summary>
    /// Opens the connection and starts the receive loop.
    /// </summary>
    Task ConnectAsync(
        string host,
        int port = 5000,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends an authentication request and awaits the matching
    /// auth.result (15 s timeout).
    /// </summary>
    Task<AuthResponse> AuthenticateAsync(
        string requestType,
        string username,
        string password,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends auth.logout and awaits the matching auth.result
    /// (15 s timeout). The response is correlated by RequestId.
    /// </summary>
    Task<AuthResponse> LogoutAsync(
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends users.get_profile and awaits the correlated
    /// users.profile_result (15 s timeout). M3-T3.
    /// </summary>
    Task<Contracts.UsersProfileResult> GetProfileAsync(
        string? username,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends users.update_profile (display name) and awaits the
    /// correlated users.profile_result (15 s timeout). M3-T3.
    /// </summary>
    Task<Contracts.UsersProfileResult> UpdateDisplayNameAsync(
        string displayName,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends users.update_profile with the biology section (birth
    /// date dd/MM/yyyy, gender, address, phone, share-with-friends
    /// flag) and awaits the correlated users.profile_result (15 s
    /// timeout). Only the caller's own profile is ever addressed;
    /// null fields mean "unchanged". Biology task.
    /// </summary>
    Task<Contracts.UsersProfileResult> UpdateBiologyAsync(
        string displayName,
        string? birthDate,
        string? gender,
        string? address,
        string? phoneNumber,
        bool shareBioWithFriends,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends users.search and awaits the correlated
    /// users.search_result (15 s timeout). M4-T1. Returns public
    /// data only (username, display name, avatar reference); the
    /// requesting user is excluded server-side.
    /// </summary>
    Task<Contracts.UsersSearchResult> SearchUsersAsync(
        string query,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends friends.request and awaits the correlated
    /// friends.result (15 s timeout). M4-T2. The caller is always the
    /// sender; the server resolves the receiver from the username.
    /// </summary>
    Task<Contracts.FriendsResult> SendFriendRequestAsync(
        string username,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends friends.list_incoming and awaits the correlated
    /// friends.result (15 s timeout). M4-T2. Returns the caller's
    /// pending incoming requests.
    /// </summary>
    Task<Contracts.FriendsResult> ListIncomingFriendRequestsAsync(
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Round 6 issue 2: sends friends.list_outgoing and awaits the
    /// correlated friends.result (15 s timeout). Returns the caller's
    /// pending SENT requests (the item fields carry the receiver).
    /// </summary>
    Task<Contracts.FriendsResult> ListOutgoingFriendRequestsAsync(
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends friends.respond (accept or reject) and awaits the
    /// correlated friends.result (15 s timeout). M4-T2. Only the
    /// receiver of the request may respond; the server enforces this.
    /// </summary>
    Task<Contracts.FriendsResult> RespondToFriendRequestAsync(
        long requestId,
        string action,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends friends.list and awaits the correlated
    /// friends.list_result (15 s timeout). M4-T3. Returns the caller's
    /// accepted friends with public data only; each friend appears
    /// exactly once (friendship is bidirectional).
    /// </summary>
    Task<Contracts.FriendsListResult> ListFriendsAsync(
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends friends.remove and awaits the correlated friends.result
    /// (15 s timeout). M4-T3. Only a participant in the friendship may
    /// remove it; the server enforces this.
    /// </summary>
    Task<Contracts.FriendsResult> RemoveFriendAsync(
        string username,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends blocks.add and awaits the correlated blocks.result
    /// (15 s timeout). M4-T4. The caller is always the blocker; the
    /// server resolves the target from the username. Blocking is
    /// directional and removes any existing friendship atomically.
    /// </summary>
    Task<Contracts.BlocksResult> BlockUserAsync(
        string username,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends blocks.remove and awaits the correlated blocks.result
    /// (15 s timeout). M4-T4. Only the blocker may unblock; the
    /// server enforces this.
    /// </summary>
    Task<Contracts.BlocksResult> UnblockUserAsync(
        string username,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends blocks.list and awaits the correlated blocks.result
    /// (15 s timeout). M4-T4. Returns the caller's blocked users
    /// with public data only; the reverse direction (who blocked the
    /// caller) is never included.
    /// </summary>
    Task<Contracts.BlocksResult> ListBlockedUsersAsync(
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends private.send and awaits the correlated private.result
    /// (15 s timeout). M4-T5. Exactly one address form is required:
    /// an existing conversation id OR a recipient username (the
    /// server finds-or-creates the unique PRIVATE conversation).
    /// operationId is the client idempotency token — a retry with the
    /// same token returns the original message instead of duplicating.
    /// </summary>
    Task<Contracts.PrivateSendResult> SendPrivateMessageAsync(
        long? conversationId,
        string? recipientUsername,
        Guid operationId,
        string text,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends private.history_get and awaits the correlated
    /// private.history_result (15 s timeout). M4-T5. Keyset
    /// pagination: beforeMessageId=null returns the newest page;
    /// limit is clamped server-side to 1..50.
    /// </summary>
    Task<Contracts.PrivateHistoryResult> GetPrivateHistoryAsync(
        long conversationId,
        long? beforeMessageId,
        int? limit,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends conversations.list and awaits the correlated
    /// conversations.list_result (15 s timeout). M4-T6. Returns the
    /// caller's own PRIVATE conversations (active participant only,
    /// resolved server-side from the authenticated identity) with the
    /// other participant's public data, last message preview and last
    /// activity timestamp, ordered by most recent activity.
    /// </summary>
    Task<Contracts.ConversationsListResult> ListConversationsAsync(
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends conversations.hide and awaits the correlated
    /// conversations.hide_result (15 s timeout). Round 3 UI. Hides
    /// ONE conversation for the CALLER only: the conversation row,
    /// its members, its history and its attachments are never
    /// touched, and other participants are unaffected. The
    /// conversation reappears in the caller's list when a new message
    /// arrives.
    /// </summary>
    Task<Contracts.ConversationsHideResult> HideConversationAsync(
        long conversationId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends groups.create and awaits the correlated
    /// groups.create_result (15 s timeout). M5-T1. Creates a new
    /// GROUP conversation; the creator resolves server-side from the
    /// authenticated identity and becomes its ADMIN member. No other
    /// members are added.
    /// </summary>
    Task<Contracts.GroupsCreateResult> CreateGroupAsync(
        string name,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Round 5: sends groups.create with the usernames selected in the
    /// "Tạo nhóm" form. The server resolves every username, validates
    /// the list (no duplicates, no self, MaxMembers=50 including the
    /// creator) and inserts the conversation + ALL memberships in ONE
    /// transaction — no invitation, no approval. A creator-only group
    /// (empty list) remains valid.
    /// </summary>
    Task<Contracts.GroupsCreateResult> CreateGroupWithMembersAsync(
        string name,
        IReadOnlyList<string> memberUsernames,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends groups.list and awaits the correlated
    /// groups.list_result (15 s timeout). Round 3 UI. Returns every
    /// live GROUP conversation in which the caller is an ACTIVE
    /// member, with the caller's own role, a last-message preview and
    /// the last activity timestamp, ordered by most recent activity.
    /// </summary>
    Task<Contracts.GroupsListResult> ListGroupsAsync(
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends groups.add_member and awaits the correlated
    /// groups.add_member_result (15 s timeout). Round 4 UI: DIRECT
    /// member addition — the caller (creator or any ACTIVE member)
    /// adds an existing user to a live GROUP; the target becomes an
    /// ACTIVE MEMBER immediately (no invitation, no approval).
    /// </summary>
    Task<Contracts.GroupsAddMemberResult> AddGroupMemberAsync(
        long conversationId,
        string targetUsername,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends groups.members and awaits the correlated
    /// groups.members_result (15 s timeout). Round 4 UI: lists the
    /// ACTIVE members of one live GROUP (public data only). Only an
    /// ACTIVE member of that group may list them.
    /// </summary>
    Task<Contracts.GroupsMembersResult> ListGroupMembersAsync(
        long conversationId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends groups.invite and awaits the correlated
    /// groups.invitation_result (15 s timeout). M5-T2. An ACTIVE
    /// group member (ADMIN or MEMBER) invites a user by username
    /// into an active GROUP; the invitation is stored as INVITED and
    /// no membership is created.
    /// </summary>
    Task<Contracts.GroupsInvitationResult> InviteToGroupAsync(
        long conversationId,
        string targetUsername,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends groups.list_invitations and awaits the correlated
    /// groups.invitation_result (15 s timeout). M5-T2. Returns the
    /// caller's incoming invitations (target resolves server-side
    /// from the authenticated identity).
    /// </summary>
    Task<Contracts.GroupsInvitationResult> ListGroupInvitationsAsync(
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends groups.respond_invitation and awaits the correlated
    /// groups.invitation_result (15 s timeout). M5-T2. Only the
    /// invited target may respond; accept moves INVITED →
    /// WAITING_APPROVAL, decline moves INVITED → DECLINED. No
    /// membership is created (admin approval is M5-T3).
    /// </summary>
    Task<Contracts.GroupsInvitationResult> RespondToGroupInvitationAsync(
        long invitationId,
        bool accept,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends groups.list_approvals and awaits the correlated
    /// groups.approval_result (15 s timeout). M5-T3. Returns the
    /// WAITING_APPROVAL invitations of groups where the caller is an
    /// ACTIVE ADMIN (admin resolves server-side from the
    /// authenticated identity).
    /// </summary>
    Task<Contracts.GroupsApprovalResult> ListGroupApprovalsAsync(
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends groups.review_invitation and awaits the correlated
    /// groups.approval_result (15 s timeout). M5-T3. Only an ACTIVE
    /// ADMIN of the invitation's group may review; approve moves
    /// WAITING_APPROVAL → APPROVED and creates the MEMBER membership
    /// atomically (max 50 active members), reject moves
    /// WAITING_APPROVAL → REJECTED with no membership.
    /// </summary>
    Task<Contracts.GroupsApprovalResult> ReviewGroupInvitationAsync(
        long invitationId,
        bool approve,
        bool shareAllHistory,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends groups.send and awaits the correlated groups.send_result
    /// (15 s timeout). M5-T4. Only an ACTIVE member of a live GROUP
    /// may send; operationId is the client idempotency token — a
    /// retry with the same token returns the original message instead
    /// of duplicating it.
    /// </summary>
    Task<Contracts.GroupSendResult> SendGroupMessageAsync(
        long conversationId,
        Guid operationId,
        string text,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends groups.history_get and awaits the correlated
    /// groups.history_result (15 s timeout). M5-T5. Only an ACTIVE
    /// member of a live GROUP may read history; the server enforces
    /// the membership history_access_from boundary. Keyset pagination:
    /// beforeMessageId=null returns the newest page; limit is clamped
    /// server-side to 1..50.
    /// </summary>
    Task<Contracts.GroupHistoryResult> GetGroupHistoryAsync(
        long conversationId,
        long? beforeMessageId,
        int? limit,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends groups.leave and awaits the correlated
    /// groups.management_result (15 s timeout). M5-T6. The caller
    /// leaves the group; the last ACTIVE ADMIN cannot leave while no
    /// other ACTIVE ADMIN remains (server-enforced).
    /// </summary>
    Task<Contracts.GroupManagementResult> LeaveGroupAsync(
        long conversationId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends groups.remove_member and awaits the correlated
    /// groups.management_result (15 s timeout). M5-T6. Only an
    /// ACTIVE ADMIN may remove another ACTIVE member; the last ADMIN
    /// is protected (server-enforced).
    /// </summary>
    Task<Contracts.GroupManagementResult> RemoveGroupMemberAsync(
        long conversationId,
        string targetUsername,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends groups.set_role and awaits the correlated
    /// groups.management_result (15 s timeout). M5-T6. newRole is
    /// "ADMIN" or "MEMBER"; promotion is capped at 3 ACTIVE ADMINs
    /// and demotion requires another remaining ADMIN
    /// (server-enforced).
    /// </summary>
    Task<Contracts.GroupManagementResult> SetGroupMemberRoleAsync(
        long conversationId,
        string targetUsername,
        string newRole,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends groups.delete and awaits the correlated
    /// groups.management_result (15 s timeout). M5-T6. Only an
    /// ACTIVE ADMIN may soft-delete the group; pending invitations
    /// become CANCELLED atomically (server-enforced).
    /// </summary>
    Task<Contracts.GroupManagementResult> DeleteGroupAsync(
        long conversationId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends groups.transfer_admin and awaits the correlated
    /// groups.management_result (15 s timeout). Single-ADMIN
    /// ownership model: the current ACTIVE ADMIN transfers ownership
    /// to an ACTIVE MEMBER (atomic swap). When
    /// <paramref name="leaveAfterTransfer"/> is true the old ADMIN
    /// also leaves in the same server-side transaction.
    /// </summary>
    Task<Contracts.GroupManagementResult> TransferGroupAdminAsync(
        long conversationId,
        string targetUsername,
        bool leaveAfterTransfer = false,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends groups.ban and awaits the correlated groups.ban_result
    /// (15 s timeout). Approved ban decision: only an ACTIVE ADMIN may
    /// ban; the ban INSERT and the target's membership end are atomic
    /// server-side; a banned user cannot be re-added or re-join while
    /// the ban is active. The optional reason is trimmed server-side
    /// (max 500 chars).
    /// </summary>
    Task<Contracts.GroupManagementResult> BanGroupMemberAsync(
        long conversationId,
        string targetUsername,
        string? reason = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends groups.unban and awaits the correlated groups.ban_result
    /// (15 s timeout). Only an ACTIVE ADMIN may unban; the target is
    /// NOT re-added as a member afterwards.
    /// </summary>
    Task<Contracts.GroupManagementResult> UnbanGroupMemberAsync(
        long conversationId,
        string targetUsername,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends groups.list_bans and awaits the correlated
    /// groups.list_bans_result (15 s timeout). Only an ACTIVE member
    /// of the group may list its ACTIVE bans.
    /// </summary>
    Task<Contracts.GroupsListBansResult> ListGroupBansAsync(
        long conversationId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Requests a single-use avatar upload token on the main
    /// connection (users.avatar_upload_token →
    /// users.avatar_token_result, 15 s timeout). M3-T4. The actual
    /// bytes are sent by <see cref="UploadAvatarAsync"/> on a separate
    /// TLS connection — binary data never rides this channel.
    /// </summary>
    Task<Contracts.UsersAvatarTokenResult> RequestAvatarUploadTokenAsync(
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Requests a single-use avatar download token for the given
    /// username (null = own avatar). M3-T4.
    /// </summary>
    Task<Contracts.UsersAvatarTokenResult> RequestAvatarDownloadTokenAsync(
        string? username,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Uploads avatar bytes over the dedicated file-transfer TLS
    /// connection using a token previously obtained from
    /// <see cref="RequestAvatarUploadTokenAsync"/>. M3-T4.
    /// <paramref name="host"/> may be null when the server does not
    /// advertise a transfer host; the implementation then reuses the
    /// host of the authenticated chat connection (M3-T4.1).
    /// Returns true when the server accepted and stored the file.
    /// </summary>
    Task<bool> UploadAvatarAsync(
        string transferToken,
        string? host,
        int port,
        byte[] content,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Downloads avatar bytes over the dedicated file-transfer TLS
    /// connection using a token previously obtained from
    /// <see cref="RequestAvatarDownloadTokenAsync"/>. M3-T4.
    /// <paramref name="host"/> may be null when the server does not
    /// advertise a transfer host; the implementation then reuses the
    /// host of the authenticated chat connection (M3-T4.1).
    /// Returns null when the server has no avatar for the user.
    /// </summary>
    Task<(byte[] Content, string ContentType)?> DownloadAvatarAsync(
        string transferToken,
        string? host,
        int port,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Requests a single-use, claim-bound attachment upload token for
    /// one conversation on the main connection (file.upload_token →
    /// file.token_result, 15 s timeout). M6-T2d-1. The actual bytes
    /// are sent on the dedicated TLS transfer connection — binary data
    /// never rides this channel.
    /// </summary>
    Task<Contracts.FileTokenResult> RequestAttachmentUploadTokenAsync(
        long conversationId,
        string originalFileName,
        long declaredSizeBytes,
        Guid operationId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Requests a single-use, claim-bound attachment download token
    /// for one attachment message (file.download_token →
    /// file.token_result). M6-T2d-1.
    /// </summary>
    Task<Contracts.FileTokenResult> RequestAttachmentDownloadTokenAsync(
        long messageId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Uploads attachment bytes from a stream over the dedicated
    /// file-transfer TLS connection using a token previously obtained
    /// from <see cref="RequestAttachmentUploadTokenAsync"/>. M6-T2e.
    /// <paramref name="host"/> may be null when the server does not
    /// advertise a transfer host; the implementation then reuses the
    /// host of the authenticated chat connection.
    /// Returns true when the server accepted and stored the file.
    /// <para>R7-02: <paramref name="progress"/> (optional) receives the
    /// cumulative count of bytes written to the network stream — real
    /// byte-level transfer progress. Bytes sent ≠ persisted; the
    /// boolean result remains the ONLY success signal.</para>
    /// </summary>
    Task<bool> UploadAttachmentStreamAsync(
        string transferToken,
        string? host,
        int port,
        Stream source,
        long length,
        CancellationToken cancellationToken = default,
        IProgress<long>? progress = null);

    /// <summary>
    /// Downloads attachment bytes into a stream over the dedicated
    /// file-transfer TLS connection using a token previously obtained
    /// from <see cref="RequestAttachmentDownloadTokenAsync"/>. M6-T2e.
    /// <paramref name="host"/> may be null when the server does not
    /// advertise a transfer host; the implementation then reuses the
    /// host of the authenticated chat connection.
    /// Returns null when the server rejected the transfer; on failure
    /// the caller must discard the partially written bytes.
    /// </summary>
    Task<(string ContentType, long BytesWritten)?> DownloadAttachmentStreamAsync(
        string transferToken,
        string? host,
        int port,
        Stream target,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Advances the caller's read cursor for one conversation
    /// (private.mark_read → private.unread_count_result, 15 s
    /// timeout). M6-T3 (NOTI-04). The cursor advances monotonically;
    /// only ACTIVE members are authorized.
    /// </summary>
    Task<Contracts.UnreadCountResult> MarkConversationReadAsync(
        long conversationId,
        long messageId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Requests the caller's unread count for one conversation
    /// (private.unread_count_get → private.unread_count_result, 15 s
    /// timeout). M6-T3 (NOTI-04).
    /// </summary>
    Task<Contracts.UnreadCountResult> GetUnreadCountAsync(
        long conversationId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sets, replaces or removes the caller's ONE reaction on a
    /// message (messages.reaction_set → messages.reaction_result, 15 s
    /// timeout). M7-01. EXPLICIT desired-state semantics: pass the
    /// emoji to set/replace, or null/empty to remove — never a toggle.
    /// On success the result carries the shared counts and the
    /// caller's own emoji after the commit.
    /// </summary>
    Task<Contracts.ReactionResult> SetReactionAsync(
        long conversationId,
        long messageId,
        string? emoji,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes a BATCH of messages in one conversation
    /// (messages.delete → messages.delete_result, 15 s timeout).
    /// M7-02. mode "for_me" hides the messages for the caller only;
    /// "for_everyone" recalls them (server rejects any message not
    /// sent by the caller — the whole batch, atomically).
    /// </summary>
    Task<Contracts.MessagesDeleteResult> DeleteMessagesAsync(
        long conversationId,
        IReadOnlyList<long> messageIds,
        string mode,
        CancellationToken cancellationToken = default);

    /// <summary>Sends a framed message to the server.</summary>
    Task SendAsync(
        ChatMessage message,
        CancellationToken cancellationToken = default);
}
