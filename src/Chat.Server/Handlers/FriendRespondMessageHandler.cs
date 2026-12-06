using System.Data.Common;
using Chat.Protocol;
using Chat.Server.Core.Auth;
using Chat.Server.Core.Friends;
using Microsoft.Extensions.Logging;

namespace Chat.Server.Handlers;

/// <summary>
/// Handles "friends.respond" (M4-T2, P0 FRIEND-03/04): the receiver of
/// a PENDING friend request accepts or rejects it.
///
/// Authorization (requirement 5): only the intended receiver may
/// respond. The repository checks request.ReceiverId against the
/// caller's account id resolved from the authenticated identity — a
/// sender (or any third party) attempting to respond receives
/// "forbidden". Sender/receiver ids are never reordered.
///
/// Accept atomicity (requirement 6): the repository updates the
/// request status and inserts the canonical friendship row in ONE
/// database transaction.
///
/// Dispatcher note: one message type per handler (M3-T3 lesson);
/// registered in BOTH DI lists in ServerServiceConfig.
/// </summary>
public class FriendRespondMessageHandler : MessageHandlerBase
{
    private readonly IFriendRepository _friends;
    private readonly IAccountRepository _accounts;

    public override string MessageType => MessageTypes.FriendsRespond;

    public FriendRespondMessageHandler(
        IFriendRepository friends,
        IAccountRepository accounts,
        ILogger<FriendRespondMessageHandler> logger)
        : base(logger)
    {
        _friends = friends;
        _accounts = accounts;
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

        if (!TryGetPayload<Contracts.FriendsRespondRequest>(
                message, out var request,
                nameof(Contracts.FriendsRespondRequest.RequestId),
                nameof(Contracts.FriendsRespondRequest.Action)) ||
            request!.Action is null ||
            request.RequestId <= 0)
        {
            SendResult(context, message.RequestId,
                false, "invalid_action",
                "A request id and an action (accept/reject) are required.", []);
            return;
        }

        string action = request.Action.Trim().ToLowerInvariant();

        if (action != Contracts.FriendRequestActions.Accept &&
            action != Contracts.FriendRequestActions.Reject)
        {
            SendResult(context, message.RequestId,
                false, "invalid_action",
                "Action must be 'accept' or 'reject'.", []);
            return;
        }

        // Resolve the caller's account id from the authenticated
        // identity (never from a client-supplied field).
        long receiverId;
        try
        {
            var account = await _accounts.FindByUsernameAsync(
                context.AuthenticatedUsername!, context.CancellationToken);

            receiverId = account?.Id ?? 0;
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbException)
        {
            Logger.LogError(ex,
                "Friend respond failed resolving {Username}.",
                context.AuthenticatedUsername);

            SendResult(context, message.RequestId,
                false, "unavailable",
                "Could not process the response. Please try again.", []);
            return;
        }

        if (receiverId == 0)
        {
            SendResult(context, message.RequestId,
                false, "unauthorized", "Authentication required.", []);
            return;
        }

        FriendRequestRespondStatus status;

        try
        {
            status = action == Contracts.FriendRequestActions.Accept
                ? await _friends.AcceptRequestAsync(
                    request.RequestId, receiverId, context.CancellationToken)
                : await _friends.RejectRequestAsync(
                    request.RequestId, receiverId, context.CancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbException)
        {
            Logger.LogError(ex,
                "Friend respond ({Action}) for request {RequestId} by {Username} failed.",
                action, request.RequestId, context.AuthenticatedUsername);

            SendResult(context, message.RequestId,
                false, "unavailable",
                "Could not process the response. Please try again.", []);
            return;
        }

        switch (status)
        {
            case FriendRequestRespondStatus.Success:
                Logger.LogInformation(
                    "User {Username} {Action}ed friend request {RequestId}.",
                    context.AuthenticatedUsername, action, request.RequestId);
                SendResult(context, message.RequestId,
                    true,
                    action == Contracts.FriendRequestActions.Accept
                        ? "accepted" : "rejected",
                    action == Contracts.FriendRequestActions.Accept
                        ? "Friend request accepted. You are now friends."
                        : "Friend request rejected.",
                    []);
                break;
            case FriendRequestRespondStatus.NotFound:
                SendResult(context, message.RequestId,
                    false, "not_found", "Friend request not found.", []);
                break;
            case FriendRequestRespondStatus.Forbidden:
                SendResult(context, message.RequestId,
                    false, "forbidden",
                    "Only the recipient of the request may respond to it.", []);
                break;
            case FriendRequestRespondStatus.NotPending:
                SendResult(context, message.RequestId,
                    false, "not_pending",
                    "This request has already been processed.", []);
                break;
            case FriendRequestRespondStatus.AlreadyFriends:
                SendResult(context, message.RequestId,
                    false, "already_friends",
                    "You are already friends with this user.", []);
                break;
            case FriendRequestRespondStatus.InvalidAction:
            case FriendRequestRespondStatus.ConcurrencyConflict:
            default:
                SendResult(context, message.RequestId,
                    false, "unavailable",
                    "Could not process the response. Please try again.", []);
                break;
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
