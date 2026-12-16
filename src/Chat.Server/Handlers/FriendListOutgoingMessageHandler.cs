using System.Data.Common;
using Chat.Protocol;
using Chat.Server.Core.Auth;
using Chat.Server.Core.Friends;
using Microsoft.Extensions.Logging;

namespace Chat.Server.Handlers;

/// <summary>
/// Round 6 issue 2: handles "friends.list_outgoing" — returns the
/// CALLER's pending SENT (outgoing) friend requests, oldest first,
/// with public receiver data only (username, display name, creation
/// time). The sender id always resolves from the authenticated
/// identity; there is no way to address another user's outbox.
///
/// The response reuses the existing FriendsResult row shape
/// (FriendsRequestItem): the "Sender*" fields carry the OTHER party
/// (the request receiver here). No cancel action exists yet —
/// FRIEND-05 cancel remains P1 scope and is NOT invented here.
///
/// Dispatcher note: one message type per handler (M3-T3 lesson);
/// registered in BOTH DI lists in ServerServiceConfig.
/// </summary>
public class FriendListOutgoingMessageHandler : MessageHandlerBase
{
    private readonly IFriendRepository _friends;
    private readonly IAccountRepository _accounts;

    public override string MessageType => MessageTypes.FriendsListOutgoing;

    public FriendListOutgoingMessageHandler(
        IFriendRepository friends,
        IAccountRepository accounts,
        ILogger<FriendListOutgoingMessageHandler> logger)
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

        // Resolve the caller's account id from the authenticated
        // identity (never from a client-supplied field).
        long senderId;
        try
        {
            var account = await _accounts.FindByUsernameAsync(
                context.AuthenticatedUsername!, context.CancellationToken);

            senderId = account?.Id ?? 0;
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbException)
        {
            Logger.LogError(ex,
                "Listing outgoing friend requests failed for {Username}.",
                context.AuthenticatedUsername);

            SendResult(context, message.RequestId,
                false, "unavailable",
                "Could not load sent requests. Please try again.", []);
            return;
        }

        if (senderId == 0)
        {
            // Authenticated username without an account row should not
            // happen; fail closed rather than listing an empty outbox.
            SendResult(context, message.RequestId,
                false, "unauthorized", "Authentication required.", []);
            return;
        }

        IReadOnlyList<FriendRequestSummary> pending;

        try
        {
            pending = await _friends.ListOutgoingAsync(
                senderId, context.CancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbException)
        {
            Logger.LogError(ex,
                "Listing outgoing friend requests failed for {Username}.",
                context.AuthenticatedUsername);

            SendResult(context, message.RequestId,
                false, "unavailable",
                "Could not load sent requests. Please try again.", []);
            return;
        }

        Logger.LogInformation(
            "User {Username} listed {Count} outgoing friend request(s).",
            context.AuthenticatedUsername, pending.Count);

        SendResult(context, message.RequestId,
            true, "ok",
            $"You have {pending.Count} pending sent request(s).",
            pending
                .Select(r => new Contracts.FriendsRequestItem(
                    r.RequestId,
                    r.SenderUsername,
                    r.SenderDisplayName,
                    r.CreatedAtUtc))
                .ToList());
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
