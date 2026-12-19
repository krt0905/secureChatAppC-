namespace Chat.Protocol;

/// <summary>
/// Canonical message type strings exchanged on the wire.
/// Single source of truth; avoids magic strings in client and server.
/// </summary>
public static class MessageTypes
{
    // Authentication
    public const string AuthRegister = "auth.register";
    public const string AuthLogin = "auth.login";
    public const string AuthLogout = "auth.logout";
    public const string AuthResult = "auth.result";

    // Chat
    public const string ChatSend = "chat.send";
    public const string ChatReceive = "chat.receive";
    public const string ChatSystem = "chat.system";

    // History
    public const string HistoryGet = "history.get";
    public const string HistoryResult = "history.result";

    // Presence
    public const string PresenceList = "presence.list";
    public const string PresenceChanged = "presence.changed";

    // User profile (M3-T3, SDD §3.1 users.* family)
    public const string UsersGetProfile = "users.get_profile";
    public const string UsersUpdateProfile = "users.update_profile";
    public const string UsersProfileResult = "users.profile_result";

    // User search (M4-T1, P0 USER-04).
    public const string UsersSearch = "users.search";
    public const string UsersSearchResult = "users.search_result";

    // Friend requests (M4-T2, P0 FRIEND-02/03/04).
    // friends.request        — send a friend request to a username.
    // friends.list_incoming  — list the caller's pending incoming requests.
    // friends.respond        — accept or reject one pending request by id.
    // friends.result         — response to any of the three requests above.
    public const string FriendsRequest = "friends.request";
    public const string FriendsListIncoming = "friends.list_incoming";
    public const string FriendsRespond = "friends.respond";
    public const string FriendsResult = "friends.result";
    // Round 6 issue 2: list the caller's pending SENT (outgoing)
    // requests — same FriendsResult row shape, receiver = caller.
    public const string FriendsListOutgoing = "friends.list_outgoing";

    // Friend list & remove (M4-T3, P0 FRIEND-01/05).
    // friends.list       — list the caller's accepted friendships.
    // friends.list_result— response to friends.list (own type because
    //                      the row shape differs from friends.result).
    // friends.remove     — remove an existing friendship by username;
    //                      responds with the existing friends.result.
    public const string FriendsList = "friends.list";
    public const string FriendsListResult = "friends.list_result";
    public const string FriendsRemove = "friends.remove";

    // Blocking & unblocking (M4-T4, P0 BLOCK-01/02/03).
    // blocks.add        — block a user by username; removes any
    //                     existing friendship atomically.
    // blocks.remove     — unblock a previously blocked user; only
    //                     the blocker may unblock.
    // blocks.list       — list the caller's blocked users.
    // blocks.result     — single response type for all three; the
    //                     list variant carries BlockedListItem rows.
    public const string BlocksAdd = "blocks.add";
    public const string BlocksRemove = "blocks.remove";
    public const string BlocksList = "blocks.list";
    public const string BlocksResult = "blocks.result";

    // File transfer (M3-T4, P0 USER-03 avatar upload/download).
    // users.avatar_upload_token / users.avatar_download_token are
    // request/response envelopes on the MAIN chat connection; they
    // return a short-lived single-use transfer token. The actual bytes
    // are streamed on a SEPARATE authenticated TLS connection
    // (file.transfer protocol, see FileTransferProtocol) — binary
    // image data never travels through the JSON chat channel, whose
    // framing caps messages at 1 MiB.
    public const string UsersAvatarUploadToken = "users.avatar_upload_token";
    public const string UsersAvatarDownloadToken = "users.avatar_download_token";
    public const string UsersAvatarTokenResult = "users.avatar_token_result";

    // Private messaging (M4-T5, P0 MSG-01/02).
    // private.send          — send a text message to another user by
    //                         username (or an existing conversation id);
    //                         the server finds-or-creates the unique
    //                         PRIVATE conversation for the pair.
    // private.result        — ACK to private.send: carries the persisted
    //                         message id and conversation id (idempotent
    //                         on the client-supplied operationId).
    // private.received      — server-push event to the ONLINE recipient
    //                         after the message is saved and the sender
    //                         ACKed (save → ACK → forward).
    // private.history_get   — keyset-paginated history of one PRIVATE
    //                         conversation; only participants authorized.
    // private.history_result— response to private.history_get.
    public const string PrivateSend = "private.send";
    public const string PrivateResult = "private.result";
    public const string PrivateReceived = "private.received";
    public const string PrivateHistoryGet = "private.history_get";
    public const string PrivateHistoryResult = "private.history_result";

    // Conversation list (M4-T6, P0 MSG-03).
    // conversations.list        — list the caller's own PRIVATE
    //                             conversations (active participant
    //                             only; resolved from the authenticated
    //                             identity, never client input).
    // conversations.list_result — response: one row per conversation
    //                             with the other participant's public
    //                             data, last message preview and last
    //                             activity timestamp, ordered by most
    //                             recent activity.
    public const string ConversationsList = "conversations.list";
    public const string ConversationsListResult = "conversations.list_result";

    // Round 3 UI: per-user conversation hiding. conversations.hide
    // marks ONE conversation hidden for the CALLER only (other
    // participants are unaffected; shared history and attachment
    // files are never touched). The conversation reappears in the
    // caller's list when a new message arrives.
    public const string ConversationsHide = "conversations.hide";
    public const string ConversationsHideResult = "conversations.hide_result";

    // Group creation (M5-T1, P0 GROUP-01).
    // groups.create        — create a new GROUP conversation. The
    //                        creator resolves from the authenticated
    //                        identity; only the creator is added (as
    //                        ADMIN). No other members are added.
    // groups.create_result — response: the new conversation id and
    //                        group name, or an error code.
    public const string GroupsCreate = "groups.create";
    public const string GroupsCreateResult = "groups.create_result";

    // Round 4 UI: DIRECT member addition (no invitation, no admin
    // approval). The group creator and every ACTIVE member (ADMIN or
    // MEMBER) may add an existing user directly; the target becomes
    // an ACTIVE MEMBER immediately. The caller and the target both
    // resolve server-side from the authenticated identity / the
    // normalized username — client-supplied ids are never trusted.
    // groups.add_member       — add a user to a live GROUP directly.
    // groups.add_member_result — response: ok or an error code.
    public const string GroupsAddMember = "groups.add_member";
    public const string GroupsAddMemberResult = "groups.add_member_result";

    // Round 4 UI: list the ACTIVE members of one live GROUP. Only an
    // ACTIVE member of that group may list them (authorization is
    // enforced server-side); the response carries public data only
    // (username, display name, role, online flag).
    // groups.members       — list ACTIVE members of one group.
    // groups.members_result — response: the member list or an error.
    public const string GroupsMembers = "groups.members";
    public const string GroupsMembersResult = "groups.members_result";

    // Round 3 UI: list the caller's own ACTIVE groups (ACTIVE
    // membership in a live GROUP conversation). Resolved from the
    // authenticated identity — no client-supplied user id.
    public const string GroupsList = "groups.list";
    public const string GroupsListResult = "groups.list_result";

    // Group invitations (M5-T2, P0 GROUP-01 workflow).
    // groups.invite             — an ACTIVE group member (ADMIN or
    //                             MEMBER) invites a user by username
    //                             into an active GROUP.
    // groups.list_invitations   — list the CALLER's incoming
    //                             invitations (target resolves from
    //                             the authenticated identity).
    // groups.respond_invitation — the invited target accepts
    //                             (INVITED → WAITING_APPROVAL) or
    //                             declines (INVITED → DECLINED).
    // groups.invitation_result  — single response type for all three.
    public const string GroupsInvite = "groups.invite";
    public const string GroupsListInvitations = "groups.list_invitations";
    public const string GroupsRespondInvitation = "groups.respond_invitation";
    public const string GroupsInvitationResult = "groups.invitation_result";

    // Admin approval & membership (M5-T3, P0 GROUP-01 workflow).
    // groups.list_approvals  — an ACTIVE ADMIN lists the
    //                          WAITING_APPROVAL invitations of groups
    //                          they administer (admin resolves from
    //                          the authenticated identity).
    // groups.review_invitation — an ACTIVE ADMIN approves
    //                          (WAITING_APPROVAL → APPROVED + MEMBER
    //                          membership, atomic) or rejects
    //                          (WAITING_APPROVAL → REJECTED, no
    //                          membership). share_all_history is the
    //                          admin's choice on approval.
    // groups.approval_result — single response type for both.
    public const string GroupsListApprovals = "groups.list_approvals";
    public const string GroupsReviewInvitation = "groups.review_invitation";
    public const string GroupsApprovalResult = "groups.approval_result";

    // Group messaging (M5-T4, P0 GROUP-02).
    // groups.send        — an ACTIVE member of a live GROUP sends a
    //                      text message into the group; idempotent on
    //                      the client-supplied operationId.
    // groups.send_result — ACK to groups.send: carries the persisted
    //                      message id and conversation id (save → ACK
    //                      → forward; never ACK before persistence).
    // groups.received    — server-push event to each ONLINE ACTIVE
    //                      member (except the sender) after the
    //                      message is saved and the sender ACKed.
    //                      Offline members recover via authorized
    //                      group history (M5-T5).
    public const string GroupsSend = "groups.send";
    public const string GroupsSendResult = "groups.send_result";
    public const string GroupsReceived = "groups.received";

    // Group history (M5-T5, P0 GROUP-03).
    // groups.history_get    — an ACTIVE member of a live GROUP fetches
    //                         one keyset-paginated page of the group's
    //                         authorized history; the server enforces
    //                         the history_access_from boundary.
    // groups.history_result — response to groups.history_get.
    public const string GroupsHistoryGet = "groups.history_get";
    public const string GroupsHistoryResult = "groups.history_result";

    // Group management & membership revocation (M5-T6, P0 GROUP-04).
    // groups.leave            — an ACTIVE member leaves the group
    //                           (left_at = now). The last ACTIVE ADMIN
    //                           cannot leave while no other ADMIN
    //                           remains (O1/O2).
    // groups.remove_member    — an ACTIVE ADMIN removes another ACTIVE
    //                           member (left_at = now). Equal ADMINs
    //                           may remove each other; the last ADMIN
    //                           is protected (O2).
    // groups.set_role         — an ACTIVE ADMIN promotes MEMBER →
    //                           ADMIN or demotes ADMIN → MEMBER
    //                           (self-demotion only when another
    //                           active ADMIN remains, O1; max 3
    //                           active ADMINs, O7).
    // groups.delete           — an ACTIVE ADMIN soft-deletes the
    //                           group (deleted_at = now; pending
    //                           INVITED/WAITING_APPROVAL requests
    //                           become CANCELLED atomically, O4/O6).
    // groups.management_result— single response type for all four.
    public const string GroupsLeave = "groups.leave";
    public const string GroupsRemoveMember = "groups.remove_member";
    public const string GroupsSetRole = "groups.set_role";
    public const string GroupsDelete = "groups.delete";
    public const string GroupsManagementResult = "groups.management_result";

    // Single-ADMIN ownership model: explicit ownership transfer.
    // groups.transfer_admin — the current ACTIVE ADMIN transfers
    // ownership to an ACTIVE MEMBER (old ADMIN → MEMBER, successor →
    // ADMIN, atomic). With LeaveAfterTransfer=true the old ADMIN also
    // leaves in the SAME transaction (transfer-and-leave). Responds
    // with the existing groups.management_result.
    public const string GroupsTransferAdmin = "groups.transfer_admin";

    // Group bans (approved decision: the sole ADMIN bans/unbans users
    // from a specific group). The ban INSERT and the target's
    // membership end are written atomically; a banned user cannot be
    // re-added or re-join while the ban is active. Unbanning sets
    // unbanned_at and preserves the ban history row; the target is
    // NOT re-added automatically.
    // groups.ban            — an ACTIVE ADMIN bans a user by username
    //                         (optional reason, max 500 chars).
    // groups.unban          — an ACTIVE ADMIN lifts an ACTIVE ban.
    // groups.list_bans      — list the ACTIVE bans of one live GROUP
    //                         (ACTIVE members only).
    // groups.ban_result     — single response type for ban/unban.
    // groups.list_bans_result — response: the ban list or an error.
    public const string GroupsBan = "groups.ban";
    public const string GroupsUnban = "groups.unban";
    public const string GroupsListBans = "groups.list_bans";
    public const string GroupsBanResult = "groups.ban_result";
    public const string GroupsListBansResult = "groups.list_bans_result";

    // Group management push events (M6-T3, O3 — deferred from M5-T6).
    // groups.event — server-push event to ONLINE ACTIVE members after
    //                a successful group-management DB commit: member
    //                added, member removed, member role changed, or
    //                group deleted. Removed members are NEVER notified
    //                (they are no longer authorized recipients); the
    //                actor receives the management_result ACK instead.
    public const string GroupsEvent = "groups.event";

    // Attachment transfer tokens (M6-T2d-1, P0 MEDIA-03/04). The JSON
    // control-channel messages that authorize and issue the single-use,
    // claim-bound binary transfer tokens. The binary payload itself
    // flows over the dedicated TLS file-transfer channel (kinds
    // "attachment_upload" / "attachment_download").
    // file.upload_token   — request a claim-bound upload token for one
    //                       conversation (PRIVATE or GROUP).
    // file.download_token — request a claim-bound download token for
    //                       one attachment message.
    // file.token_result   — single response type for both requests.
    public const string FileUploadToken = "file.upload_token";
    public const string FileDownloadToken = "file.download_token";
    public const string FileTokenResult = "file.token_result";

    // Read cursors & unread counts (M6-T3, NOTI-04, SDD-017).
    // private.mark_read        — advance the caller's read cursor for
    //                            one conversation (PRIVATE or GROUP);
    //                            monotonic, membership-authorized.
    // private.unread_count_get — request the caller's unread count for
    //                            one conversation.
    // private.unread_count_result — single response type for both:
    //                            mark-read ACK and unread count.
    public const string PrivateMarkRead = "private.mark_read";
    public const string PrivateUnreadCountGet = "private.unread_count_get";
    public const string PrivateUnreadCountResult = "private.unread_count_result";

    // Message reactions (M7-01). One emoji per user per message;
    // explicit desired-state semantics (set or remove — never a
    // server-side toggle, so a retried request is idempotent).
    // messages.reaction_set    — set or remove the caller's reaction
    //                            on one message (PRIVATE or GROUP).
    // messages.reaction_result — solicited ACK/error for reaction_set.
    // messages.reaction_updated— UNSOLICITED server-push event to
    //                            ONLINE authorized viewers after the
    //                            commit; carries shared counts only
    //                            (never another viewer's selection).
    public const string MessagesReactionSet = "messages.reaction_set";
    public const string MessagesReactionResult = "messages.reaction_result";
    public const string MessagesReactionUpdated = "messages.reaction_updated";

    // Message deletion (M7-02). Two modes with distinct semantics:
    //   - "delete for me"  — per-user hiding (message_deletions row);
    //     the shared message, its reactions and attachments stay
    //     untouched for every other viewer. Never pushed to others.
    //   - "delete for everyone" — recall: the message row is marked
    //     recalled in place (stable id + position); every viewer sees
    //     the neutral "Tin nhắn đã được thu hồi" placeholder; content,
    //     attachment metadata and reactions are withheld.
    // messages.delete        — batch request (dedup + bounded size).
    // messages.delete_result — solicited ACK/error for messages.delete.
    // messages.deleted       — UNSOLICITED server-push event to ONLINE
    //                          authorized viewers after the recall
    //                          commit (delete-for-me is never pushed).
    public const string MessagesDelete = "messages.delete";
    public const string MessagesDeleteResult = "messages.delete_result";
    public const string MessagesDeleted = "messages.deleted";

    // Errors
    public const string Error = "error";
}
