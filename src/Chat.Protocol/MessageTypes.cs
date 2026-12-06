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
