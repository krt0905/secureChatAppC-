using System.Collections.Concurrent;
using System.IO;
using System.Text.Json;
using System.Threading.Channels;
using Chat.Client.Core;
using Chat.Protocol;

namespace Chat.Client.Tests;

/// <summary>
/// In-memory IChatTransport fake. No sockets, no TLS, no database.
/// Simulates a server: AuthenticateAsync is answered by pushing an
/// auth.result into the receive channel; SendAsync records frames.
/// </summary>
internal sealed class FakeChatTransport : IChatTransport
{
    private readonly Channel<ChatMessage> _incoming =
        Channel.CreateUnbounded<ChatMessage>();

    private readonly TaskCompletionSource _disconnectSignal =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public List<ChatMessage> Sent { get; } = new();

    public ConcurrentDictionary<string, string> RegisteredUsers { get; } = new();

    public bool FailAuthentication { get; set; }

    public bool IsConnected { get; private set; }

    public event Action<ChatMessage>? MessageReceived;
    public event Action? Disconnected;

    public Task ConnectAsync(
        string host,
        int port = 5000,
        CancellationToken cancellationToken = default)
    {
        IsConnected = true;
        return Task.CompletedTask;
    }

    public async Task<AuthResponse> AuthenticateAsync(
        string requestType,
        string username,
        string password,
        CancellationToken cancellationToken = default)
    {
        ChatMessage request = ChatPayload.Create(
            requestType, new { username, password });

        Sent.Add(request);

        bool success = !FailAuthentication &&
            (requestType == "auth.register"
                ? RegisteredUsers.TryAdd(username, password)
                : RegisteredUsers.TryGetValue(username, out string? stored) &&
                  stored == password);

        // Simulate the server pushing auth.result back.
        ChatMessage result = ChatPayload.Create(
            "auth.result",
            new
            {
                success,
                code = success ? "authenticated" : "invalid_credentials",
                message = success ? "Login successful." : "Denied.",
                username
            });

        await _incoming.Writer.WriteAsync(result, cancellationToken);

        return new AuthResponse(
            success,
            success ? "authenticated" : "invalid_credentials",
            success ? "Login successful." : "Denied.",
            username);
    }

    public Task SendAsync(
        ChatMessage message,
        CancellationToken cancellationToken = default)
    {
        if (!IsConnected)
            throw new InvalidOperationException("Not connected.");

        Sent.Add(message);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Simulates the server answering auth.logout. Records the request
    /// and pushes an auth.result correlated by RequestId.
    /// </summary>
    public bool FailLogout { get; set; }

    public async Task<AuthResponse> LogoutAsync(
        CancellationToken cancellationToken = default)
    {
        string requestId = Guid.NewGuid().ToString("N");

        var request = new ChatMessage
        {
            Type = "auth.logout",
            RequestId = requestId,
            Payload = JsonSerializer.SerializeToElement(new { })
        };

        Sent.Add(request);

        bool success = !FailLogout && IsConnected;

        // Simulate the server pushing auth.result back.
        ChatMessage result = ChatPayload.Create(
            "auth.result",
            new
            {
                success,
                code = success ? "logged_out" : "not_authenticated",
                message = success ? "Logout successful." : "Authentication required.",
                username = (string?)null
            });

        await _incoming.Writer.WriteAsync(result, cancellationToken);

        return new AuthResponse(
            success,
            success ? "logged_out" : "not_authenticated",
            success ? "Logout successful." : "Authentication required.",
            null);
    }

    /// <summary>Simulates the server pushing a message to the client.</summary>
    public void SimulateIncoming(ChatMessage message)
    {
        MessageReceived?.Invoke(message);
    }

    // ------------------------------------------------------------------
    // M3-T3: profile request simulation
    // ------------------------------------------------------------------

    /// <summary>Display names the fake "server" knows about, keyed by username.</summary>
    public ConcurrentDictionary<string, string> DisplayNames { get; } = new();

    /// <summary>When true, profile requests fail with "unauthorized".</summary>
    public bool FailProfileRequests { get; set; }

    public Task<Contracts.UsersProfileResult> GetProfileAsync(
        string? username,
        CancellationToken cancellationToken = default)
    {
        if (FailProfileRequests)
        {
            return Task.FromResult(new Contracts.UsersProfileResult(
                false, "unauthorized", "Authentication required.",
                null, null, null, null));
        }

        string? name = null;
        bool found = username is not null &&
            DisplayNames.TryGetValue(username, out name);

        return Task.FromResult(new Contracts.UsersProfileResult(
            found,
            found ? "ok" : "not_found",
            found ? "Profile loaded." : "Profile not found.",
            username,
            found ? name : null,
            null,
            null));
    }

    public Task<Contracts.UsersProfileResult> UpdateDisplayNameAsync(
        string displayName,
        CancellationToken cancellationToken = default)
    {
        if (FailProfileRequests)
        {
            return Task.FromResult(new Contracts.UsersProfileResult(
                false, "unauthorized", "Authentication required.",
                null, null, null, null));
        }

        DisplayNames["self"] = displayName;

        return Task.FromResult(new Contracts.UsersProfileResult(
            true, "updated", "Display name updated.",
            "self", displayName, null, null));
    }

    public Task<Contracts.UsersProfileResult> UpdateBiologyAsync(
        string displayName,
        string? birthDate,
        string? gender,
        string? address,
        string? phoneNumber,
        bool shareBioWithFriends,
        CancellationToken cancellationToken = default)
    {
        if (FailProfileRequests)
        {
            return Task.FromResult(new Contracts.UsersProfileResult(
                false, "unauthorized", "Authentication required.",
                null, null, null, null));
        }

        return Task.FromResult(new Contracts.UsersProfileResult(
            true, "updated", "Profile updated.",
            "self", displayName, null, null));
    }

    // ------------------------------------------------------------------
    // M4-T1: user search simulation
    // ------------------------------------------------------------------

    /// <summary>Users the fake "server" can find, keyed by username.</summary>
    public ConcurrentDictionary<string, (string DisplayName, string? AvatarPath)> SearchableUsers { get; } = new();

    /// <summary>When true, search requests fail with "unauthorized".</summary>
    public bool FailSearchRequests { get; set; }

    public Task<Contracts.UsersSearchResult> SearchUsersAsync(
        string query,
        CancellationToken cancellationToken = default)
    {
        if (FailSearchRequests)
        {
            return Task.FromResult(new Contracts.UsersSearchResult(
                false, "unauthorized", "Authentication required.",
                []));
        }

        string trimmed = query.Trim();

        if (trimmed.Length is < 1 or > 100)
        {
            return Task.FromResult(new Contracts.UsersSearchResult(
                false, "invalid_query", "Search query is required.",
                []));
        }

        var matches = SearchableUsers
            .Where(kv =>
                kv.Key.Contains(trimmed, StringComparison.OrdinalIgnoreCase) ||
                kv.Value.DisplayName.Contains(trimmed, StringComparison.OrdinalIgnoreCase))
            .OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .Take(20)
            .Select(kv => new Contracts.UsersSearchItem(
                kv.Key, kv.Value.DisplayName, kv.Value.AvatarPath))
            .ToList();

        return Task.FromResult(new Contracts.UsersSearchResult(
            true, "ok", "Search completed.", matches));
    }

    // ------------------------------------------------------------------
    // M4-T2: friend-request simulation
    // ------------------------------------------------------------------

    /// <summary>Pending incoming requests the fake "server" holds,
    /// keyed by request id (receiver is always "self").</summary>
    public ConcurrentDictionary<long, (string SenderUsername, string SenderDisplayName, DateTimeOffset CreatedAt)>
        PendingFriendRequests { get; } = new();

    /// <summary>Next id the fake "server" assigns to a new request.</summary>
    public long NextFriendRequestId { get; set; } = 1;

    /// <summary>When true, friend requests fail with "unauthorized".</summary>
    public bool FailFriendRequests { get; set; }

    /// <summary>Error code the fake "server" returns for sends when
    /// non-null (e.g. "duplicate_pending", "cooldown").</summary>
    public string? FriendRequestErrorCode { get; set; }

    public Task<Contracts.FriendsResult> SendFriendRequestAsync(
        string username,
        CancellationToken cancellationToken = default)
    {
        if (FailFriendRequests)
        {
            return Task.FromResult(new Contracts.FriendsResult(
                false, "unauthorized", "Authentication required.", []));
        }

        if (FriendRequestErrorCode is not null)
        {
            return Task.FromResult(new Contracts.FriendsResult(
                false, FriendRequestErrorCode,
                "Friend request rejected.", []));
        }

        long id = NextFriendRequestId++;
        PendingFriendRequests[id] = (username, username, DateTimeOffset.UtcNow);

        return Task.FromResult(new Contracts.FriendsResult(
            true, "ok", "Friend request sent.", []));
    }

    public Task<Contracts.FriendsResult> ListIncomingFriendRequestsAsync(
        CancellationToken cancellationToken = default)
    {
        if (FailFriendRequests)
        {
            return Task.FromResult(new Contracts.FriendsResult(
                false, "unauthorized", "Authentication required.", []));
        }

        var items = PendingFriendRequests
            .OrderBy(kv => kv.Key)
            .Select(kv => new Contracts.FriendsRequestItem(
                kv.Key, kv.Value.SenderUsername,
                kv.Value.SenderDisplayName, kv.Value.CreatedAt))
            .ToList();

        return Task.FromResult(new Contracts.FriendsResult(
            true, "ok",
            $"You have {items.Count} pending request(s).", items));
    }

    public Task<Contracts.FriendsResult> ListOutgoingFriendRequestsAsync(
        CancellationToken cancellationToken = default)
    {
        if (FailFriendRequests)
        {
            return Task.FromResult(new Contracts.FriendsResult(
                false, "unauthorized", "Authentication required.", []));
        }

        // The fake's pending map models the caller's INBOX; the
        // outbox is empty unless a test populates it explicitly.
        return Task.FromResult(new Contracts.FriendsResult(
            true, "ok", "You have 0 pending sent request(s).", []));
    }

    public Task<Contracts.FriendsResult> RespondToFriendRequestAsync(
        long requestId,
        string action,
        CancellationToken cancellationToken = default)
    {
        if (FailFriendRequests)
        {
            return Task.FromResult(new Contracts.FriendsResult(
                false, "unauthorized", "Authentication required.", []));
        }

        if (!PendingFriendRequests.ContainsKey(requestId))
        {
            return Task.FromResult(new Contracts.FriendsResult(
                false, "not_found", "Friend request not found.", []));
        }

        if (action == Contracts.FriendRequestActions.Accept)
        {
            PendingFriendRequests.TryRemove(requestId, out _);
            return Task.FromResult(new Contracts.FriendsResult(
                true, "accepted",
                "Friend request accepted. You are now friends.", []));
        }

        if (action == Contracts.FriendRequestActions.Reject)
        {
            PendingFriendRequests.TryRemove(requestId, out _);
            return Task.FromResult(new Contracts.FriendsResult(
                true, "rejected", "Friend request rejected.", []));
        }

        return Task.FromResult(new Contracts.FriendsResult(
            false, "invalid_action",
            "Action must be 'accept' or 'reject'.", []));
    }

    // ------------------------------------------------------------------
    // M4-T3: friend list & remove simulation
    // ------------------------------------------------------------------

    /// <summary>Accepted friends the fake "server" holds, keyed by
    /// username (the caller is always "self").</summary>
    public ConcurrentDictionary<string, (string DisplayName, string? AvatarPath)>
        Friends { get; } = new();

    /// <summary>When true, friend-list/remove requests fail with
    /// "unauthorized".</summary>
    public bool FailFriendList { get; set; }

    /// <summary>When true, remove attempts report "not_found".</summary>
    public bool FailFriendRemove { get; set; }

    public Task<Contracts.FriendsListResult> ListFriendsAsync(
        CancellationToken cancellationToken = default)
    {
        if (FailFriendList)
        {
            return Task.FromResult(new Contracts.FriendsListResult(
                false, "unauthorized", "Authentication required.", []));
        }

        var items = Friends
            .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Select(kv => new Contracts.FriendsListItem(
                kv.Key, kv.Value.DisplayName, kv.Value.AvatarPath))
            .ToList();

        return Task.FromResult(new Contracts.FriendsListResult(
            true, "ok", $"You have {items.Count} friend(s).", items));
    }

    public Task<Contracts.FriendsResult> RemoveFriendAsync(
        string username,
        CancellationToken cancellationToken = default)
    {
        if (FailFriendList)
        {
            return Task.FromResult(new Contracts.FriendsResult(
                false, "unauthorized", "Authentication required.", []));
        }

        if (FailFriendRemove || !Friends.ContainsKey(username))
        {
            return Task.FromResult(new Contracts.FriendsResult(
                false, "not_found", "No friendship with this user.", []));
        }

        Friends.TryRemove(username, out _);

        return Task.FromResult(new Contracts.FriendsResult(
            true, "ok", $"Removed {username} from your friends.", []));
    }

    // ------------------------------------------------------------------
    // M4-T4: blocking simulation
    // ------------------------------------------------------------------

    /// <summary>Users the fake "server" holds as blocked by the
    /// caller ("self"), keyed by username. Directional: only the
    /// caller's own blocks are tracked.</summary>
    public ConcurrentDictionary<string, (string DisplayName, string? AvatarPath)>
        BlockedUsers { get; } = new();

    /// <summary>When true, block/unblock/list requests fail with
    /// "unauthorized".</summary>
    public bool FailBlocks { get; set; }

    /// <summary>When true, unblock attempts report "not_found"
    /// (simulates unblocking a user who is not blocked).</summary>
    public bool FailUnblock { get; set; }

    public Task<Contracts.BlocksResult> BlockUserAsync(
        string username,
        CancellationToken cancellationToken = default)
    {
        if (FailBlocks)
        {
            return Task.FromResult(new Contracts.BlocksResult(
                false, "unauthorized", "Authentication required.", []));
        }

        if (username == "self")
        {
            return Task.FromResult(new Contracts.BlocksResult(
                false, "self_block", "You cannot block yourself.", []));
        }

        // Idempotent: re-blocking an already-blocked user succeeds.
        BlockedUsers[username] = (username, null);

        return Task.FromResult(new Contracts.BlocksResult(
            true, "ok", $"Blocked {username}.", []));
    }

    public Task<Contracts.BlocksResult> UnblockUserAsync(
        string username,
        CancellationToken cancellationToken = default)
    {
        if (FailBlocks)
        {
            return Task.FromResult(new Contracts.BlocksResult(
                false, "unauthorized", "Authentication required.", []));
        }

        if (FailUnblock || !BlockedUsers.ContainsKey(username))
        {
            return Task.FromResult(new Contracts.BlocksResult(
                false, "not_found", "This user is not blocked.", []));
        }

        BlockedUsers.TryRemove(username, out _);

        return Task.FromResult(new Contracts.BlocksResult(
            true, "ok", $"Unblocked {username}.", []));
    }

    public Task<Contracts.BlocksResult> ListBlockedUsersAsync(
        CancellationToken cancellationToken = default)
    {
        if (FailBlocks)
        {
            return Task.FromResult(new Contracts.BlocksResult(
                false, "unauthorized", "Authentication required.", []));
        }

        var items = BlockedUsers
            .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Select(kv => new Contracts.BlockedListItem(
                kv.Key, kv.Value.DisplayName, kv.Value.AvatarPath))
            .ToList();

        return Task.FromResult(new Contracts.BlocksResult(
            true, "ok",
            items.Count == 0
                ? "You have not blocked anyone."
                : $"You have blocked {items.Count} user(s).",
            items));
    }

    // ------------------------------------------------------------------
    // M3-T4: avatar token/upload/download simulation
    // ------------------------------------------------------------------

    /// <summary>When true, avatar token requests fail with "unauthorized".</summary>
    public bool FailAvatarRequests { get; set; }

    /// <summary>When true, avatar transfers are rejected by the "server".</summary>
    public bool FailAvatarTransfer { get; set; }

    /// <summary>Avatar bytes the fake "server" stores, keyed by username.</summary>
    public ConcurrentDictionary<string, byte[]> Avatars { get; } = new();

    public Task<Contracts.UsersAvatarTokenResult> RequestAvatarUploadTokenAsync(
        CancellationToken cancellationToken = default)
    {
        if (FailAvatarRequests)
        {
            return Task.FromResult(new Contracts.UsersAvatarTokenResult(
                false, "unauthorized", "Authentication required.",
                null, null, null, null, null, null));
        }

        return Task.FromResult(new Contracts.UsersAvatarTokenResult(
            true, "ok", "Upload token issued.",
            "fake-upload-token", null, 5001, null, null, null));
    }

    public Task<Contracts.UsersAvatarTokenResult> RequestAvatarDownloadTokenAsync(
        string? username,
        CancellationToken cancellationToken = default)
    {
        if (FailAvatarRequests ||
            !Avatars.ContainsKey(username ?? "self"))
        {
            return Task.FromResult(new Contracts.UsersAvatarTokenResult(
                false, "not_found", "Avatar not found.",
                null, null, null, null, null, null));
        }

        return Task.FromResult(new Contracts.UsersAvatarTokenResult(
            true, "ok", "Download token issued.",
            "fake-download-token", null, 5001,
            "stored-avatar", null, null));
    }

    public Task<bool> UploadAvatarAsync(
        string transferToken,
        string? host,
        int port,
        byte[] content,
        CancellationToken cancellationToken = default)
    {
        if (FailAvatarTransfer)
            return Task.FromResult(false);

        Avatars["self"] = content;
        return Task.FromResult(true);
    }

    public Task<(byte[] Content, string ContentType)?> DownloadAvatarAsync(
        string transferToken,
        string? host,
        int port,
        CancellationToken cancellationToken = default)
    {
        if (FailAvatarTransfer ||
            !Avatars.TryGetValue("self", out byte[]? content))
        {
            return Task.FromResult<(byte[], string)?>(null);
        }

        return Task.FromResult<(byte[], string)?>(
            (content, "image/png"));
    }

    // ------------------------------------------------------------------
    // M6-T2d-1: attachment token simulation
    // ------------------------------------------------------------------

    /// <summary>When true, attachment token requests fail with
    /// "unauthorized".</summary>
    public bool FailAttachmentRequests { get; set; }

    /// <summary>When non-empty, attachment token requests fail with
    /// this error code (simulates authorization denials).</summary>
    public string? AttachmentErrorCode { get; set; }

    /// <summary>Upload token the fake "server" issues, or null to use
    /// the default fake token.</summary>
    public string? AttachmentUploadToken { get; set; }

    /// <summary>Download token the fake "server" issues, or null to
    /// use the default fake token.</summary>
    public string? AttachmentDownloadToken { get; set; }

    public Task<Contracts.FileTokenResult> RequestAttachmentUploadTokenAsync(
        long conversationId,
        string originalFileName,
        long declaredSizeBytes,
        Guid operationId,
        CancellationToken cancellationToken = default)
    {
        if (FailAttachmentRequests)
        {
            return Task.FromResult(new Contracts.FileTokenResult(
                false, "unauthorized", "Authentication required.",
                null, null, null, null, null, null, Guid.Empty));
        }

        if (AttachmentErrorCode is not null)
        {
            return Task.FromResult(new Contracts.FileTokenResult(
                false, AttachmentErrorCode, "Upload not allowed.",
                null, null, null, null, null, conversationId,
                operationId));
        }

        return Task.FromResult(new Contracts.FileTokenResult(
            true, "ok", "Upload token issued.",
            AttachmentUploadToken ?? "fake-attachment-upload-token",
            null, 5001, null, null, conversationId, operationId));
    }

    public Task<Contracts.FileTokenResult> RequestAttachmentDownloadTokenAsync(
        long messageId,
        CancellationToken cancellationToken = default)
    {
        if (FailAttachmentRequests)
        {
            return Task.FromResult(new Contracts.FileTokenResult(
                false, "unauthorized", "Authentication required.",
                null, null, null, null, null, null, Guid.Empty));
        }

        if (AttachmentErrorCode is not null)
        {
            return Task.FromResult(new Contracts.FileTokenResult(
                false, AttachmentErrorCode, "Download not allowed.",
                null, null, null, null, null, null, Guid.Empty));
        }

        return Task.FromResult(new Contracts.FileTokenResult(
            true, "ok", "Download token issued.",
            AttachmentDownloadToken ?? "fake-attachment-download-token",
            null, 5001, null, null, null, Guid.Empty));
    }

    /// <summary>When true, attachment stream transfers fail.</summary>
    public bool FailAttachmentTransfer { get; set; }

    /// <summary>Content type the fake "server" reports on attachment
    /// download.</summary>
    public string AttachmentContentType { get; set; } = "application/octet-stream";

    public Task<bool> UploadAttachmentStreamAsync(
        string transferToken,
        string? host,
        int port,
        Stream source,
        long length,
        CancellationToken cancellationToken = default,
        IProgress<long>? progress = null)
    {
        if (FailAttachmentTransfer)
            return Task.FromResult(false);

        // R7-02: report real byte activity so progress-driven UI logic
        // is exercised against the fake too.
        progress?.Report(length);

        return Task.FromResult(true);
    }

    public async Task<(string ContentType, long BytesWritten)?>
        DownloadAttachmentStreamAsync(
            string transferToken,
            string? host,
            int port,
            Stream target,
            CancellationToken cancellationToken = default)
    {
        if (FailAttachmentTransfer)
            return null;

        byte[] content = "fake-attachment-bytes"u8.ToArray();
        await target.WriteAsync(content, cancellationToken);
        return (AttachmentContentType, content.Length);
    }

    // ------------------------------------------------------------------
    // M6-T3 (NOTI-04): read cursors & unread counts simulation
    // ------------------------------------------------------------------

    /// <summary>When non-empty, mark-read/unread requests fail with
    /// this error code.</summary>
    public string? UnreadErrorCode { get; set; }

    /// <summary>Unread counts the fake "server" reports, keyed by
    /// conversation id.</summary>
    public ConcurrentDictionary<long, long> UnreadCounts { get; } = new();

    /// <summary>Read cursors the fake "server" tracks, keyed by
    /// conversation id (monotonic, like the real server).</summary>
    public ConcurrentDictionary<long, long> ReadCursors { get; } = new();

    public Task<Contracts.UnreadCountResult> MarkConversationReadAsync(
        long conversationId,
        long messageId,
        CancellationToken cancellationToken = default)
    {
        if (UnreadErrorCode is not null)
        {
            return Task.FromResult(new Contracts.UnreadCountResult(
                false, UnreadErrorCode, "Mark-read not allowed.", null));
        }

        // Monotonic advance, mirroring the server rule.
        ReadCursors.AddOrUpdate(
            conversationId,
            messageId,
            (_, existing) => Math.Max(existing, messageId));

        return Task.FromResult(new Contracts.UnreadCountResult(
            true, "ok", "Read cursor updated.", null));
    }

    public Task<Contracts.UnreadCountResult> GetUnreadCountAsync(
        long conversationId,
        CancellationToken cancellationToken = default)
    {
        if (UnreadErrorCode is not null)
        {
            return Task.FromResult(new Contracts.UnreadCountResult(
                false, UnreadErrorCode, "Unread count not allowed.", null));
        }

        long count = UnreadCounts.TryGetValue(conversationId, out long value)
            ? value
            : 0;

        return Task.FromResult(new Contracts.UnreadCountResult(
            true, "ok", "Unread count loaded.", count));
    }

    // ------------------------------------------------------------------
    // M7-01: message reactions simulation
    // ------------------------------------------------------------------

    /// <summary>When non-empty, reaction requests fail with this
    /// error code.</summary>
    public string? ReactionErrorCode { get; set; }

    /// <summary>In-memory reaction rows keyed by (conversationId,
    /// messageId) → (accountId → emoji). Mirrors the server's one
    /// reaction per user per message rule.</summary>
    public ConcurrentDictionary<long, ConcurrentDictionary<long, string>> Reactions { get; } = new();

    /// <summary>Test account id used as the "caller" of reaction
    /// requests (the fake has no authenticated identity).</summary>
    public long FakeViewerAccountId { get; set; } = 1;

    /// <summary>The canonical picker order (mirrors the server).</summary>
    private static readonly string[] ReactionOrder =
        { "👍", "❤️", "😂", "😮", "😢", "😡" };

    public Task<Contracts.ReactionResult> SetReactionAsync(
        long conversationId,
        long messageId,
        string? emoji,
        CancellationToken cancellationToken = default)
    {
        if (ReactionErrorCode is not null)
        {
            return Task.FromResult(new Contracts.ReactionResult(
                false, ReactionErrorCode, "Reaction not allowed.",
                messageId, conversationId, null, null));
        }

        var perMessage = Reactions.GetOrAdd(
            messageId, _ => new ConcurrentDictionary<long, string>());

        if (string.IsNullOrWhiteSpace(emoji))
        {
            perMessage.TryRemove(FakeViewerAccountId, out _);
        }
        else
        {
            perMessage[FakeViewerAccountId] = emoji.Trim();
        }

        var counts = ReactionOrder
            .Select(e => new Contracts.ReactionCountItem(
                e, perMessage.Values.Count(v => v == e)))
            .Where(c => c.Count > 0)
            .ToList();

        string? my = perMessage.TryGetValue(
            FakeViewerAccountId, out string? mine) ? mine : null;

        return Task.FromResult(new Contracts.ReactionResult(
            true, "ok", "Reaction updated.",
            messageId, conversationId, counts, my));
    }

    // ------------------------------------------------------------------
    // M7-02: message deletion simulation
    // ------------------------------------------------------------------

    /// <summary>When non-null, DeleteMessagesAsync fails with this
    /// error code (simulates a server rejection).</summary>
    public string? DeleteErrorCode { get; set; }

    /// <summary>Message ids reported as deleted by
    /// DeleteMessagesAsync (defaults to the requested ids).</summary>
    public IReadOnlyList<long>? DeletedIdsResult { get; set; }

    public Task<Contracts.MessagesDeleteResult> DeleteMessagesAsync(
        long conversationId,
        IReadOnlyList<long> messageIds,
        string mode,
        CancellationToken cancellationToken = default)
    {
        if (DeleteErrorCode is not null)
        {
            return Task.FromResult(new Contracts.MessagesDeleteResult(
                false, DeleteErrorCode, "Deletion rejected.",
                conversationId, mode, Array.Empty<long>()));
        }

        IReadOnlyList<long> deleted = DeletedIdsResult ?? messageIds;
        return Task.FromResult(new Contracts.MessagesDeleteResult(
            true, "ok", "Messages deleted.",
            conversationId, mode, deleted));
    }

    // ------------------------------------------------------------------
    // M4-T5: private messaging simulation
    // ------------------------------------------------------------------

    /// <summary>When true, private send/history requests fail with
    /// "unauthorized".</summary>
    public bool FailPrivateRequests { get; set; }

    /// <summary>Recipient usernames that have blocked the caller —
    /// private.send to them returns "blocked".</summary>
    public ConcurrentDictionary<string, bool> BlockedMe { get; } = new();

    /// <summary>Messages the fake "server" has persisted, keyed by
    /// conversation id (oldest first).</summary>
    public List<Contracts.PrivateMessageItem> PrivateMessages { get; } = new();

    /// <summary>Next message id the fake "server" assigns.</summary>
    public long NextPrivateMessageId { get; set; } = 1;

    /// <summary>Next conversation id the fake "server" assigns.</summary>
    public long NextPrivateConversationId { get; set; } = 1;

    /// <summary>Conversations the fake "server" knows, keyed by
    /// conversation id → (recipient username, messages).</summary>
    public ConcurrentDictionary<long, string> PrivateConversations { get; } = new();

    /// <summary>When non-null, the next private.send pushes this event
    /// to MessageReceived (simulates the online recipient path).</summary>
    public Contracts.PrivateReceivedEvent? SimulatedIncomingPrivate { get; set; }

    public async Task<Contracts.PrivateSendResult> SendPrivateMessageAsync(
        long? conversationId,
        string? recipientUsername,
        Guid operationId,
        string text,
        CancellationToken cancellationToken = default)
    {
        // Record the outgoing frame like the real server would receive it.
        Sent.Add(ChatPayload.Create(
            MessageTypes.PrivateSend,
            new
            {
                conversationId,
                recipientUsername,
                operationId,
                text
            }));

        if (FailPrivateRequests)
        {
            return new Contracts.PrivateSendResult(
                false, "unauthorized", "Authentication required.",
                0, 0, operationId, DateTimeOffset.MinValue);
        }

        if (recipientUsername == "self")
        {
            return new Contracts.PrivateSendResult(
                false, "self_message", "You cannot message yourself.",
                0, 0, operationId, DateTimeOffset.MinValue);
        }

        if (recipientUsername is not null && BlockedMe.ContainsKey(recipientUsername))
        {
            return new Contracts.PrivateSendResult(
                false, "blocked", "The message could not be delivered.",
                0, 0, operationId, DateTimeOffset.MinValue);
        }

        long convId = conversationId ?? NextPrivateConversationId++;

        if (recipientUsername is not null)
        {
            PrivateConversations[convId] = recipientUsername;
        }

        var item = new Contracts.PrivateMessageItem(
            NextPrivateMessageId++, 0, "me", text, DateTimeOffset.UtcNow);
        PrivateMessages.Add(item);

        if (SimulatedIncomingPrivate is not null)
        {
            var evt = SimulatedIncomingPrivate;
            SimulatedIncomingPrivate = null;
            MessageReceived?.Invoke(new ChatMessage
            {
                Type = MessageTypes.PrivateReceived,
                RequestId = string.Empty,
                Payload = JsonSerializer.SerializeToElement(evt)
            });
        }

        return await Task.FromResult(new Contracts.PrivateSendResult(
            true, "ok", "Message sent.",
            item.MessageId, convId, operationId, item.CreatedAtUtc));
    }

    public Task<Contracts.PrivateHistoryResult> GetPrivateHistoryAsync(
        long conversationId,
        long? beforeMessageId,
        int? limit,
        CancellationToken cancellationToken = default)
    {
        if (FailPrivateRequests)
        {
            return Task.FromResult(new Contracts.PrivateHistoryResult(
                false, "unauthorized", "Authentication required.", [], false));
        }

        int fetchLimit = Math.Clamp(limit ?? 50, 1, 50);

        var page = PrivateMessages
            .Where(m => m.MessageId < (beforeMessageId ?? long.MaxValue))
            .OrderByDescending(m => m.MessageId)
            .Take(fetchLimit)
            .OrderBy(m => m.MessageId)
            .ToList();

        bool hasMore = PrivateMessages.Count > 0 &&
            PrivateMessages.Min(m => m.MessageId) <
            (page.Count > 0 ? page[0].MessageId : long.MaxValue);

        return Task.FromResult(new Contracts.PrivateHistoryResult(
            true, "ok", "History loaded.", page, hasMore));
    }

    // M4-T6: conversation list fake. Returns the configured rows (or
    // an unauthorized failure when FailPrivateRequests is set) and
    // records the outgoing frame in Sent like the other methods.
    public List<Contracts.ConversationListItem> ConversationListResult { get; } = new();

    public bool FailConversationsList { get; set; }

    public Task<Contracts.ConversationsListResult> ListConversationsAsync(
        CancellationToken cancellationToken = default)
    {
        ChatMessage request = ChatPayload.Create(
            MessageTypes.ConversationsList, new Contracts.ConversationsListRequest());

        Sent.Add(request);

        if (FailPrivateRequests || FailConversationsList)
        {
            return Task.FromResult(new Contracts.ConversationsListResult(
                false, "unauthorized", "Authentication required.", []));
        }

        return Task.FromResult(new Contracts.ConversationsListResult(
            true, "ok", "Conversations loaded.", ConversationListResult));
    }

    // M5-T1: group creation fake. Returns the configured result (or
    // an unauthorized failure when FailPrivateRequests is set) and
    // records the outgoing frame in Sent like the other methods.
    public Contracts.GroupsCreateResult? GroupCreateResult { get; set; }

    public Task<Contracts.GroupsCreateResult> CreateGroupAsync(
        string name,
        CancellationToken cancellationToken = default)
    {
        ChatMessage request = ChatPayload.Create(
            MessageTypes.GroupsCreate, new Contracts.GroupsCreateRequest(name));

        Sent.Add(request);

        if (FailPrivateRequests)
        {
            return Task.FromResult(new Contracts.GroupsCreateResult(
                false, "unauthorized", "Authentication required.", 0, "", 0));
        }

        return Task.FromResult(GroupCreateResult ??
            new Contracts.GroupsCreateResult(
                true, "ok", "Group created.", 1, name, 1));
    }

    // Round 5: create-with-members fake. Records the selected
    // usernames and returns the configured result.
    public List<string>? LastCreatedMembers { get; private set; }

    public Task<Contracts.GroupsCreateResult> CreateGroupWithMembersAsync(
        string name,
        IReadOnlyList<string> memberUsernames,
        CancellationToken cancellationToken = default)
    {
        ChatMessage request = ChatPayload.Create(
            MessageTypes.GroupsCreate,
            new Contracts.GroupsCreateRequest(name, memberUsernames));

        Sent.Add(request);

        LastCreatedMembers = memberUsernames.ToList();

        if (FailPrivateRequests)
        {
            return Task.FromResult(new Contracts.GroupsCreateResult(
                false, "unauthorized", "Authentication required.", 0, "", 0));
        }

        return Task.FromResult(GroupCreateResult ??
            new Contracts.GroupsCreateResult(
                true, "ok", "Group created.", 1, name, 1));
    }

    // Round 3 UI: per-user conversation hide fake. Records the hidden
    // conversation id and returns the configured result (or an
    // unauthorized failure when FailPrivateRequests is set).
    public Contracts.ConversationsHideResult? ConversationHideResult { get; set; }

    public List<long> HiddenConversationIds { get; } = new();

    public Task<Contracts.ConversationsHideResult> HideConversationAsync(
        long conversationId,
        CancellationToken cancellationToken = default)
    {
        ChatMessage request = ChatPayload.Create(
            MessageTypes.ConversationsHide,
            new Contracts.ConversationsHideRequest(conversationId));

        Sent.Add(request);

        if (FailPrivateRequests)
        {
            return Task.FromResult(new Contracts.ConversationsHideResult(
                false, "unauthorized", "Authentication required."));
        }

        HiddenConversationIds.Add(conversationId);

        return Task.FromResult(ConversationHideResult ??
            new Contracts.ConversationsHideResult(
                true, "ok", "Conversation hidden."));
    }

    // Round 3 UI: active group listing fake. Returns the configured
    // rows (or an unauthorized failure when FailPrivateRequests is
    // set) and records the outgoing frame in Sent.
    public List<Contracts.GroupListItem> GroupListResult { get; } = new();

    public bool FailGroupsList { get; set; }

    public Task<Contracts.GroupsListResult> ListGroupsAsync(
        CancellationToken cancellationToken = default)
    {
        ChatMessage request = ChatPayload.Create(
            MessageTypes.GroupsList, new Contracts.GroupsListRequest());

        Sent.Add(request);

        if (FailPrivateRequests || FailGroupsList)
        {
            return Task.FromResult(new Contracts.GroupsListResult(
                false, "unauthorized", "Authentication required.", []));
        }

        return Task.FromResult(new Contracts.GroupsListResult(
            true, "ok", "Groups loaded.", GroupListResult));
    }

    // Round 4 UI: direct member-add fake. Records the request and
    // returns the configured result (or an unauthorized failure when
    // FailPrivateRequests is set).
    public Contracts.GroupsAddMemberResult? GroupAddMemberResult { get; set; }

    public List<(long ConversationId, string TargetUsername)> AddMemberCalls { get; } =
        new();

    public Task<Contracts.GroupsAddMemberResult> AddGroupMemberAsync(
        long conversationId,
        string targetUsername,
        CancellationToken cancellationToken = default)
    {
        ChatMessage request = ChatPayload.Create(
            MessageTypes.GroupsAddMember,
            new Contracts.GroupsAddMemberRequest(conversationId, targetUsername));

        Sent.Add(request);

        AddMemberCalls.Add((conversationId, targetUsername));

        if (FailPrivateRequests)
        {
            return Task.FromResult(new Contracts.GroupsAddMemberResult(
                false, "unauthorized", "Authentication required.", 0, ""));
        }

        return Task.FromResult(GroupAddMemberResult ??
            new Contracts.GroupsAddMemberResult(
                true, "ok", "Member added.", conversationId, targetUsername));
    }

    // Round 4 UI: active member listing fake. Returns the configured
    // rows (or an unauthorized failure when FailPrivateRequests is
    // set) and records the outgoing frame in Sent.
    public List<Contracts.GroupMemberItem> GroupMembersResult { get; } = new();

    public string GroupMembersGroupName { get; set; } = "Nhóm";

    public bool FailGroupMembers { get; set; }

    public Task<Contracts.GroupsMembersResult> ListGroupMembersAsync(
        long conversationId,
        CancellationToken cancellationToken = default)
    {
        ChatMessage request = ChatPayload.Create(
            MessageTypes.GroupsMembers,
            new Contracts.GroupsMembersRequest(conversationId));

        Sent.Add(request);

        if (FailPrivateRequests || FailGroupMembers)
        {
            return Task.FromResult(new Contracts.GroupsMembersResult(
                false, "unauthorized", "Authentication required.", "", []));
        }

        return Task.FromResult(new Contracts.GroupsMembersResult(
            true, "ok", "Members loaded.", GroupMembersGroupName, GroupMembersResult));
    }

    // M5-T2: group invitation fake. Returns the configured result (or
    // an unauthorized failure when FailPrivateRequests is set) and
    // records the outgoing frame in Sent like the other methods.
    public Contracts.GroupsInvitationResult? GroupInvitationResult { get; set; }

    public bool FailGroupInvitations { get; set; }

    private Contracts.GroupsInvitationResult InvitationResponse(
        string message) =>
        GroupInvitationResult ??
        new Contracts.GroupsInvitationResult(
            true, "ok", message, []);

    public Task<Contracts.GroupsInvitationResult> InviteToGroupAsync(
        long conversationId,
        string targetUsername,
        CancellationToken cancellationToken = default)
    {
        ChatMessage request = ChatPayload.Create(
            MessageTypes.GroupsInvite,
            new Contracts.GroupInviteRequest(conversationId, targetUsername));

        Sent.Add(request);

        if (FailPrivateRequests || FailGroupInvitations)
        {
            return Task.FromResult(new Contracts.GroupsInvitationResult(
                false, "unauthorized", "Authentication required.", []));
        }

        return Task.FromResult(
            InvitationResponse("Invitation sent."));
    }

    public Task<Contracts.GroupsInvitationResult> ListGroupInvitationsAsync(
        CancellationToken cancellationToken = default)
    {
        ChatMessage request = ChatPayload.Create(
            MessageTypes.GroupsListInvitations,
            new Contracts.GroupListInvitationsRequest());

        Sent.Add(request);

        if (FailPrivateRequests || FailGroupInvitations)
        {
            return Task.FromResult(new Contracts.GroupsInvitationResult(
                false, "unauthorized", "Authentication required.", []));
        }

        return Task.FromResult(
            InvitationResponse("You have no group invitations."));
    }

    public Task<Contracts.GroupsInvitationResult> RespondToGroupInvitationAsync(
        long invitationId,
        bool accept,
        CancellationToken cancellationToken = default)
    {
        ChatMessage request = ChatPayload.Create(
            MessageTypes.GroupsRespondInvitation,
            new Contracts.GroupRespondInvitationRequest(invitationId, accept));

        Sent.Add(request);

        if (FailPrivateRequests || FailGroupInvitations)
        {
            return Task.FromResult(new Contracts.GroupsInvitationResult(
                false, "unauthorized", "Authentication required.", []));
        }

        return Task.FromResult(InvitationResponse(
            accept
                ? "Invitation accepted. Waiting for admin approval."
                : "Invitation declined."));
    }

    // M5-T3: admin approval fake. Returns the configured result (or
    // an unauthorized failure when FailPrivateRequests is set) and
    // records the outgoing frame in Sent like the other methods.
    public Contracts.GroupsApprovalResult? GroupApprovalResult { get; set; }

    public bool FailGroupApprovals { get; set; }

    private Contracts.GroupsApprovalResult ApprovalResponse(
        string message) =>
        GroupApprovalResult ??
        new Contracts.GroupsApprovalResult(
            true, "ok", message, []);

    public Task<Contracts.GroupsApprovalResult> ListGroupApprovalsAsync(
        CancellationToken cancellationToken = default)
    {
        ChatMessage request = ChatPayload.Create(
            MessageTypes.GroupsListApprovals,
            new Contracts.GroupListApprovalsRequest());

        Sent.Add(request);

        if (FailPrivateRequests || FailGroupApprovals)
        {
            return Task.FromResult(new Contracts.GroupsApprovalResult(
                false, "unauthorized", "Authentication required.", []));
        }

        return Task.FromResult(
            ApprovalResponse("You have no pending approvals."));
    }

    public Task<Contracts.GroupsApprovalResult> ReviewGroupInvitationAsync(
        long invitationId,
        bool approve,
        bool shareAllHistory,
        CancellationToken cancellationToken = default)
    {
        ChatMessage request = ChatPayload.Create(
            MessageTypes.GroupsReviewInvitation,
            new Contracts.GroupReviewInvitationRequest(
                invitationId, approve, shareAllHistory));

        Sent.Add(request);

        if (FailPrivateRequests || FailGroupApprovals)
        {
            return Task.FromResult(new Contracts.GroupsApprovalResult(
                false, "unauthorized", "Authentication required.", []));
        }

        return Task.FromResult(ApprovalResponse(
            approve
                ? "Invitation approved. The member has been added."
                : "Invitation rejected."));
    }

    // M5-T4: group messaging fake. Returns the configured result (or
    // an unauthorized failure when FailPrivateRequests is set) and
    // records the outgoing frame in Sent like the other methods.
    public Contracts.GroupSendResult? GroupSendResult { get; set; }

    public bool FailGroupSend { get; set; }

    public Task<Contracts.GroupSendResult> SendGroupMessageAsync(
        long conversationId,
        Guid operationId,
        string text,
        CancellationToken cancellationToken = default)
    {
        ChatMessage request = ChatPayload.Create(
            MessageTypes.GroupsSend,
            new Contracts.GroupSendRequest(
                conversationId, operationId, text));

        Sent.Add(request);

        if (FailPrivateRequests || FailGroupSend)
        {
            return Task.FromResult(new Contracts.GroupSendResult(
                false, "unauthorized", "Authentication required.",
                0, 0, operationId, DateTimeOffset.MinValue));
        }

        return Task.FromResult(GroupSendResult ??
            new Contracts.GroupSendResult(
                true, "ok", "Message sent.",
                1, conversationId, operationId, DateTimeOffset.UtcNow));
    }

    // M5-T5: group history fake. Returns the configured rows (or an
    // unauthorized failure when FailPrivateRequests is set) and records
    // the outgoing frame in Sent like the other methods.
    public List<Contracts.GroupMessageItem> GroupMessages { get; } = new();

    public bool FailGroupHistory { get; set; }

    public Task<Contracts.GroupHistoryResult> GetGroupHistoryAsync(
        long conversationId,
        long? beforeMessageId,
        int? limit,
        CancellationToken cancellationToken = default)
    {
        ChatMessage request = ChatPayload.Create(
            MessageTypes.GroupsHistoryGet,
            new Contracts.GroupHistoryRequest(
                conversationId, beforeMessageId, limit));

        Sent.Add(request);

        if (FailPrivateRequests || FailGroupHistory)
        {
            return Task.FromResult(new Contracts.GroupHistoryResult(
                false, "unauthorized", "Authentication required.", [], false));
        }

        int fetchLimit = Math.Clamp(limit ?? 50, 1, 50);

        var page = GroupMessages
            .Where(m => m.MessageId < (beforeMessageId ?? long.MaxValue))
            .OrderByDescending(m => m.MessageId)
            .Take(fetchLimit)
            .OrderBy(m => m.MessageId)
            .ToList();

        bool hasMore = GroupMessages.Count > 0 &&
            GroupMessages.Min(m => m.MessageId) <
            (page.Count > 0 ? page[0].MessageId : long.MaxValue);

        return Task.FromResult(new Contracts.GroupHistoryResult(
            true, "ok", "History loaded.", page, hasMore));
    }

    // M5-T6: group management fakes. Each records the outgoing frame
    // in Sent and returns the configured result (or a generic
    // unauthorized failure when FailPrivateRequests is set).
    public Contracts.GroupManagementResult? NextManagementResult { get; set; }

    public List<(long ConversationId, string? TargetUsername, string? NewRole)>
        ManagementCalls { get; } = new();

    private Contracts.GroupManagementResult DefaultManagementResult() =>
        NextManagementResult ??
        (FailPrivateRequests
            ? new Contracts.GroupManagementResult(
                false, "unauthorized", "Authentication required.")
            : new Contracts.GroupManagementResult(
                true, "ok", "Thao tác thành công."));

    public Task<Contracts.GroupManagementResult> LeaveGroupAsync(
        long conversationId,
        CancellationToken cancellationToken = default)
    {
        ChatMessage request = ChatPayload.Create(
            MessageTypes.GroupsLeave,
            new Contracts.GroupLeaveRequest(conversationId));

        Sent.Add(request);
        ManagementCalls.Add((conversationId, null, null));

        return Task.FromResult(DefaultManagementResult());
    }

    public Task<Contracts.GroupManagementResult> RemoveGroupMemberAsync(
        long conversationId,
        string targetUsername,
        CancellationToken cancellationToken = default)
    {
        ChatMessage request = ChatPayload.Create(
            MessageTypes.GroupsRemoveMember,
            new Contracts.GroupRemoveMemberRequest(conversationId, targetUsername));

        Sent.Add(request);
        ManagementCalls.Add((conversationId, targetUsername, null));

        return Task.FromResult(DefaultManagementResult());
    }

    public Task<Contracts.GroupManagementResult> SetGroupMemberRoleAsync(
        long conversationId,
        string targetUsername,
        string newRole,
        CancellationToken cancellationToken = default)
    {
        ChatMessage request = ChatPayload.Create(
            MessageTypes.GroupsSetRole,
            new Contracts.GroupSetRoleRequest(conversationId, targetUsername, newRole));

        Sent.Add(request);
        ManagementCalls.Add((conversationId, targetUsername, newRole));

        return Task.FromResult(DefaultManagementResult());
    }

    public Task<Contracts.GroupManagementResult> DeleteGroupAsync(
        long conversationId,
        CancellationToken cancellationToken = default)
    {
        ChatMessage request = ChatPayload.Create(
            MessageTypes.GroupsDelete,
            new Contracts.GroupDeleteRequest(conversationId));

        Sent.Add(request);
        ManagementCalls.Add((conversationId, null, null));

        return Task.FromResult(DefaultManagementResult());
    }

    public Task<Contracts.GroupManagementResult> TransferGroupAdminAsync(
        long conversationId,
        string targetUsername,
        bool leaveAfterTransfer = false,
        CancellationToken cancellationToken = default)
    {
        ChatMessage request = ChatPayload.Create(
            MessageTypes.GroupsTransferAdmin,
            new Contracts.GroupsTransferAdminRequest(
                conversationId, targetUsername, leaveAfterTransfer));

        Sent.Add(request);
        ManagementCalls.Add((conversationId, targetUsername, null));

        return Task.FromResult(DefaultManagementResult());
    }

    public Task<Contracts.GroupManagementResult> BanGroupMemberAsync(
        long conversationId,
        string targetUsername,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        ChatMessage request = ChatPayload.Create(
            MessageTypes.GroupsBan,
            new Contracts.GroupsBanRequest(
                conversationId, targetUsername, reason));

        Sent.Add(request);

        return Task.FromResult(DefaultManagementResult());
    }

    public Task<Contracts.GroupManagementResult> UnbanGroupMemberAsync(
        long conversationId,
        string targetUsername,
        CancellationToken cancellationToken = default)
    {
        ChatMessage request = ChatPayload.Create(
            MessageTypes.GroupsUnban,
            new Contracts.GroupsUnbanRequest(conversationId, targetUsername));

        Sent.Add(request);

        return Task.FromResult(DefaultManagementResult());
    }

    public Task<Contracts.GroupsListBansResult> ListGroupBansAsync(
        long conversationId,
        CancellationToken cancellationToken = default)
    {
        ChatMessage request = ChatPayload.Create(
            MessageTypes.GroupsListBans,
            new Contracts.GroupsListBansRequest(conversationId));

        Sent.Add(request);

        return Task.FromResult(new Contracts.GroupsListBansResult(
            true, Contracts.GroupBanStatus.Ok, "Ban list loaded.",
            "", []));
    }

    /// <summary>
    /// Simulates the server pushing a groups.received event to the
    /// MessageReceived subscribers (M5-T4).
    /// </summary>
    public void SimulateIncomingGroupMessage(
        long messageId,
        long conversationId,
        string groupName,
        long senderAccountId,
        string senderUsername,
        string text)
    {
        ChatMessage push = new()
        {
            Type = MessageTypes.GroupsReceived,
            RequestId = string.Empty,
            Payload = JsonSerializer.SerializeToElement(
                new Contracts.GroupReceivedEvent(
                    messageId,
                    conversationId,
                    groupName,
                    senderAccountId,
                    senderUsername,
                    text,
                    DateTimeOffset.UtcNow),
                Chat.Protocol.ChatMessageExtensions.SerializerOptions)
        };

        MessageReceived?.Invoke(push);
    }

    /// <summary>Simulates a connection drop.</summary>
    public void SimulateDisconnect()
    {
        IsConnected = false;
        Disconnected?.Invoke();
        _disconnectSignal.TrySetResult();
    }

    public ValueTask DisposeAsync()
    {
        IsConnected = false;
        return ValueTask.CompletedTask;
    }
}
