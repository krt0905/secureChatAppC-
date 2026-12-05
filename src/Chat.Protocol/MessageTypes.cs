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

    // Errors
    public const string Error = "error";
}
