using System.Data.Common;
using Chat.Protocol;
using Chat.Server.Core.Auth;
using Chat.Server.Core.Friends;
using Microsoft.Extensions.Logging;

namespace Chat.Server.Handlers;

/// <summary>
/// Handles "friends.list" (M4-T3, P0 FRIEND-01): returns the CALLER's
/// accepted friendships with public data only (username, display name,
/// avatar reference). Friendship is bidirectional — the canonical
/// friendship row is visible to both participants, and each friend
/// appears exactly once.
///
/// Authorization: unauthenticated connections receive "unauthorized"
/// before any data access; the owner id always resolves from the
/// authenticated identity — never from a client-supplied field — so
/// there is no way to read another user's friend list.
///
/// Dispatcher note: one message type per handler (M3-T3 lesson);
/// registered in BOTH DI lists in ServerServiceConfig.
/// </summary>
public class FriendListMessageHandler : MessageHandlerBase
{
    private readonly IFriendRepository _friends;
    private readonly IAccountRepository _accounts;

    public override string MessageType => MessageTypes.FriendsList;

    public FriendListMessageHandler(
        IFriendRepository friends,
        IAccountRepository accounts,
        ILogger<FriendListMessageHandler> logger)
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
        long userId;
        try
        {
            var account = await _accounts.FindByUsernameAsync(
                context.AuthenticatedUsername!, context.CancellationToken);

            userId = account?.Id ?? 0;
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbException)
        {
            Logger.LogError(ex,
                "Listing friends failed resolving {Username}.",
                context.AuthenticatedUsername);

            SendResult(context, message.RequestId,
                false, "unavailable",
                "Could not load the friend list. Please try again.", []);
            return;
        }

        if (userId == 0)
        {
            // Authenticated username without an account row should not
            // happen; fail closed rather than listing an empty list.
            SendResult(context, message.RequestId,
                false, "unauthorized", "Authentication required.", []);
            return;
        }

        IReadOnlyList<FriendSummary> friends;

        try
        {
            friends = await _friends.ListFriendsAsync(
                userId, context.CancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbException)
        {
            Logger.LogError(ex,
                "Listing friends failed for {Username}.",
                context.AuthenticatedUsername);

            SendResult(context, message.RequestId,
                false, "unavailable",
                "Could not load the friend list. Please try again.", []);
            return;
        }

        Logger.LogInformation(
            "User {Username} listed {Count} friend(s).",
            context.AuthenticatedUsername, friends.Count);

        SendResult(context, message.RequestId,
            true, "ok",
            $"You have {friends.Count} friend(s).",
            friends
                .Select(f => new Contracts.FriendsListItem(
                    f.Username, f.DisplayName, f.AvatarPath))
                .ToList());
    }

    private void SendResult(
        IMessageContext context,
        string requestId,
        bool success,
        string errorCode,
        string messageText,
        List<Contracts.FriendsListItem> friends)
    {
        context.TrySend(ChatMessageExtensions.Create(
            MessageTypes.FriendsListResult,
            requestId,
            new Contracts.FriendsListResult(
                success, errorCode, messageText, friends)));
    }
}
