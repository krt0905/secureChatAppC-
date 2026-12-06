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

    // Errors
    public const string Error = "error";
}
