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

    // Errors
    public const string Error = "error";
}
