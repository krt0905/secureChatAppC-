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

    /// <summary>Payload for "users.update_profile". Only display_name
    /// is editable in M3-T3; username is immutable and bio/avatar
    /// editing is a later task.</summary>
    public sealed record UsersUpdateProfile(string? DisplayName);

    /// <summary>Payload for "users.profile_result". Success=false
    /// carries an ErrorCode (e.g. "not_found", "unauthorized",
    /// "invalid_display_name") and never leaks other users' data.</summary>
    public sealed record UsersProfileResult(
        bool Success,
        string ErrorCode,
        string Message,
        string? Username,
        string? DisplayName,
        string? AvatarPath,
        string? Bio);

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
    // Errors
    // ------------------------------------------------------------------

    /// <summary>Payload for "error".</summary>
    public sealed record ErrorPayload(string Message);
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
