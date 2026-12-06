using System.Data.Common;
using Chat.Protocol;
using Chat.Server.Core.Auth;
using Chat.Server.Core.Friends;
using Chat.Server.Core.Profiles;
using Microsoft.Extensions.Logging;

namespace Chat.Server.Handlers;

/// <summary>
/// Handles "friends.request" (M4-T2, P0 FRIEND-02): an authenticated
/// user sends a friend request to another account by username.
///
/// Business rules enforced here and in the repository:
/// - self-requests are rejected ("self_request");
/// - a PENDING request between the pair in EITHER direction blocks a
///   new one ("duplicate_pending" / "reverse_pending") — there is no
///   auto-accept of a reverse request (approved decision override);
/// - a rejection by the receiver starts a 24-hour cooldown for the
///   sender ("cooldown");
/// - existing friends cannot re-request ("already_friends");
/// - the receiver's friend_request_visibility setting is honored
///   ("not_allowed"): NOBODY blocks everyone, FRIENDS allows only
///   existing friends (who are blocked anyway), EVERYONE is open.
///
/// Authorization: unauthenticated connections receive "unauthorized"
/// before any data access. The sender id always resolves from the
/// authenticated identity — never from a client-supplied field — so
/// sender_id/receiver_id keep their directional semantics
/// (requirement 9).
///
/// Dispatcher note: one message type per handler (M3-T3 lesson);
/// registered in BOTH DI lists in ServerServiceConfig.
/// </summary>
public class FriendRequestMessageHandler : MessageHandlerBase
{
    /// <summary>Maximum accepted username length after trimming
    /// (matches the accounts.username column bound).</summary>
    public const int MaxUsernameLength = 100;

    private readonly IFriendRepository _friends;
    private readonly IAccountRepository _accounts;
    private readonly IUserProfileRepository _profiles;

    public override string MessageType => MessageTypes.FriendsRequest;

    public FriendRequestMessageHandler(
        IFriendRepository friends,
        IAccountRepository accounts,
        IUserProfileRepository profiles,
        ILogger<FriendRequestMessageHandler> logger)
        : base(logger)
    {
        _friends = friends;
        _accounts = accounts;
        _profiles = profiles;
    }

    public override async Task HandleAsync(
        IMessageContext context,
        ChatMessage message)
    {
        if (!context.IsAuthenticated ||
            string.IsNullOrEmpty(context.AuthenticatedUsername))
        {
            SendResult(context, message.RequestId,
                false, "unauthorized", "Authentication required.", []);
            return;
        }

        if (!TryGetPayload<Contracts.FriendsSendRequest>(
                message, out var request,
                nameof(Contracts.FriendsSendRequest.Username)) ||
            request!.Username is null)
        {
            SendResult(context, message.RequestId,
                false, "invalid_username",
                "Target username is required.", []);
            return;
        }

        string targetUsername = request.Username.Trim();

        if (targetUsername.Length is < 1 or > MaxUsernameLength)
        {
            SendResult(context, message.RequestId,
                false, "invalid_username",
                $"Target username must contain 1 to {MaxUsernameLength} characters.",
                []);
            return;
        }

        // Resolve the target account. Unknown target and missing
        // profile produce the same "not_found" (no enumeration).
        var target = await FindAccountSafeAsync(
            targetUsername, context, message.RequestId);
        if (target is null)
        {
            // Lookup succeeded but the account does not exist — same
            // response as a missing profile (no account enumeration).
            SendResult(context, message.RequestId,
                false, "not_found", "User not found.", []);
            return;
        }

        var sender = await FindAccountSafeAsync(
            context.AuthenticatedUsername!, context, message.RequestId);
        if (sender is null)
        {
            // The authenticated identity has no account row; fail
            // closed rather than proceeding.
            SendResult(context, message.RequestId,
                false, "unauthorized", "Authentication required.", []);
            return;
        }

        // Self-request check uses normalized usernames so a
        // case-variant of the caller's own name is still rejected.
        if (target.Id == sender.Id)
        {
            SendResult(context, message.RequestId,
                false, "self_request",
                "You cannot send a friend request to yourself.", []);
            return;
        }

        // Receiver's privacy setting (SDD §2 user_settings).
        string visibility = await GetVisibilitySafeAsync(
            target.Id, context, message.RequestId);
        if (visibility is null)
            return;

        if (visibility == "NOBODY" ||
            (visibility == "FRIENDS" &&
             !await _friends.AreFriendsAsync(
                 sender.Id, target.Id, context.CancellationToken)))
        {
            SendResult(context, message.RequestId,
                false, "not_allowed",
                "This user does not accept friend requests.", []);
            return;
        }

        FriendRequestSendStatus status;

        try
        {
            status = await _friends.SendRequestAsync(
                sender.Id, target.Id, context.CancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbException)
        {
            Logger.LogError(ex,
                "Friend request from {Sender} to {Target} failed.",
                context.AuthenticatedUsername, targetUsername);

            SendResult(context, message.RequestId,
                false, "unavailable",
                "Could not send the friend request. Please try again.", []);
            return;
        }

        switch (status)
        {
            case FriendRequestSendStatus.Created:
                Logger.LogInformation(
                    "User {Sender} sent a friend request to {Target}.",
                    context.AuthenticatedUsername, target.Username);
                SendResult(context, message.RequestId,
                    true, "ok",
                    "Friend request sent.", []);
                break;
            case FriendRequestSendStatus.TargetNotFound:
                SendResult(context, message.RequestId,
                    false, "not_found", "User not found.", []);
                break;
            case FriendRequestSendStatus.SelfRequest:
                SendResult(context, message.RequestId,
                    false, "self_request",
                    "You cannot send a friend request to yourself.", []);
                break;
            case FriendRequestSendStatus.DuplicatePending:
                SendResult(context, message.RequestId,
                    false, "duplicate_pending",
                    "A friend request is already pending between you and this user.",
                    []);
                break;
            case FriendRequestSendStatus.Cooldown:
                SendResult(context, message.RequestId,
                    false, "cooldown",
                    "The user rejected a previous request. Try again later.",
                    []);
                break;
            case FriendRequestSendStatus.AlreadyFriends:
                SendResult(context, message.RequestId,
                    false, "already_friends",
                    "You are already friends with this user.", []);
                break;
            case FriendRequestSendStatus.NotAllowed:
                SendResult(context, message.RequestId,
                    false, "not_allowed",
                    "This user does not accept friend requests.", []);
                break;
            case FriendRequestSendStatus.ConcurrencyConflict:
            default:
                SendResult(context, message.RequestId,
                    false, "duplicate_pending",
                    "A friend request is already pending between you and this user.",
                    []);
                break;
        }
    }

    private async Task<AccountRecord?> FindAccountSafeAsync(
        string username,
        IMessageContext context,
        string requestId)
    {
        try
        {
            return await _accounts.FindByUsernameAsync(
                username, context.CancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbException)
        {
            Logger.LogError(ex,
                "Friend request account lookup failed for {Username}.",
                username);

            SendResult(context, requestId,
                false, "unavailable",
                "Could not send the friend request. Please try again.", []);
            return null;
        }
    }

    /// <summary>
    /// Reads the target's friend_request_visibility. A missing settings
    /// row defaults to EVERYONE (the column default), so a user who
    /// never opened settings is still reachable.
    /// </summary>
    private async Task<string> GetVisibilitySafeAsync(
        long targetId,
        IMessageContext context,
        string requestId)
    {
        try
        {
            var settings = await _profiles.GetSettingsAsync(
                targetId, context.CancellationToken);

            return settings?.FriendRequestVisibility ?? "EVERYONE";
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbException)
        {
            Logger.LogError(ex,
                "Friend request settings lookup failed for user id {UserId}.",
                targetId);

            SendResult(context, requestId,
                false, "unavailable",
                "Could not send the friend request. Please try again.", []);
            return "";
        }
    }

    private void SendResult(
        IMessageContext context,
        string requestId,
        bool success,
        string errorCode,
        string messageText,
        List<Contracts.FriendsRequestItem> items)
    {
        context.TrySend(ChatMessageExtensions.Create(
            MessageTypes.FriendsResult,
            requestId,
            new Contracts.FriendsResult(
                success, errorCode, messageText, items)));
    }
}
