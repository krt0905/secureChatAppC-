using System.Data.Common;
using Chat.Protocol;
using Chat.Server.Core.Auth;
using Chat.Server.Core.Friends;
using Microsoft.Extensions.Logging;

namespace Chat.Server.Handlers;

/// <summary>
/// Handles "friends.list_incoming" (M4-T2, P0 FRIEND-02 receiver side):
/// returns the CALLER's pending incoming friend requests, oldest
/// first, with public sender data only (username, display name,
/// creation time). There is no way to address another user's inbox —
/// the receiver id always resolves from the authenticated identity.
///
/// Dispatcher note: one message type per handler (M3-T3 lesson);
/// registered in BOTH DI lists in ServerServiceConfig.
/// </summary>
public class FriendListIncomingMessageHandler : MessageHandlerBase
{
    private readonly IFriendRepository _friends;
    private readonly IAccountRepository _accounts;

    public override string MessageType => MessageTypes.FriendsListIncoming;

    public FriendListIncomingMessageHandler(
        IFriendRepository friends,
        IAccountRepository accounts,
        ILogger<FriendListIncomingMessageHandler> logger)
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
                "Listing incoming friend requests failed for {Username}.",
                context.AuthenticatedUsername);

            SendResult(context, message.RequestId,
                false, "unavailable",
                "Could not load friend requests. Please try again.", []);
            return;
        }

        if (receiverId == 0)
        {
            // Authenticated username without an account row should not
            // happen; fail closed rather than listing an empty inbox.
            SendResult(context, message.RequestId,
                false, "unauthorized", "Authentication required.", []);
            return;
        }

        IReadOnlyList<FriendRequestSummary> pending;

        try
        {
            pending = await _friends.ListIncomingAsync(
                receiverId, context.CancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbException)
        {
            Logger.LogError(ex,
                "Listing incoming friend requests failed for {Username}.",
                context.AuthenticatedUsername);

            SendResult(context, message.RequestId,
                false, "unavailable",
                "Could not load friend requests. Please try again.", []);
            return;
        }

        Logger.LogInformation(
            "User {Username} listed {Count} incoming friend request(s).",
            context.AuthenticatedUsername, pending.Count);

        SendResult(context, message.RequestId,
            true, "ok",
            $"You have {pending.Count} pending request(s).",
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
