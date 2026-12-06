using System.Data.Common;
using Chat.Protocol;
using Chat.Server.Core.Auth;
using Chat.Server.Core.Friends;
using Microsoft.Extensions.Logging;

namespace Chat.Server.Handlers;

/// <summary>
/// Handles "friends.remove" (M4-T3, P0 FRIEND-05): an authenticated
/// user removes an existing friendship, addressed by the friend's
/// username.
///
/// Business rules:
/// - only a PARTICIPANT in the friendship may remove it; the caller id
///   always resolves from the authenticated identity, never from a
///   client-supplied field;
/// - a non-participant (or unknown username, or non-friend) receives
///   "not_found" — the same response, so friendships cannot be
///   enumerated;
/// - removing deletes ONLY the friendship row: neither account, nor
///   message history, nor block state is touched (rules 8/9);
/// - direct messaging remains possible without friendship (rule 9) —
///   no block state is created here.
///
/// Dispatcher note: one message type per handler (M3-T3 lesson);
/// registered in BOTH DI lists in ServerServiceConfig.
/// </summary>
public class FriendRemoveMessageHandler : MessageHandlerBase
{
    /// <summary>Maximum accepted username length after trimming
    /// (matches the accounts.username column bound).</summary>
    public const int MaxUsernameLength = 100;

    private readonly IFriendRepository _friends;
    private readonly IAccountRepository _accounts;

    public override string MessageType => MessageTypes.FriendsRemove;

    public FriendRemoveMessageHandler(
        IFriendRepository friends,
        IAccountRepository accounts,
        ILogger<FriendRemoveMessageHandler> logger)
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
                false, "unauthorized", "Authentication required.");
            return;
        }

        if (!TryGetPayload<Contracts.FriendsRemoveRequest>(
                message, out var request,
                nameof(Contracts.FriendsRemoveRequest.Username)) ||
            request!.Username is null)
        {
            SendResult(context, message.RequestId,
                false, "invalid_username",
                "Friend username is required.");
            return;
        }

        string friendUsername = request.Username.Trim();

        if (friendUsername.Length is < 1 or > MaxUsernameLength)
        {
            SendResult(context, message.RequestId,
                false, "invalid_username",
                $"Friend username must contain 1 to {MaxUsernameLength} characters.");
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
                "Friend remove failed resolving {Username}.",
                context.AuthenticatedUsername);

            SendResult(context, message.RequestId,
                false, "unavailable",
                "Could not remove the friend. Please try again.");
            return;
        }

        if (userId == 0)
        {
            SendResult(context, message.RequestId,
                false, "unauthorized", "Authentication required.");
            return;
        }

        // Resolve the friend's account. Unknown username and
        // non-friend produce the same "not_found" (no enumeration).
        long friendId;
        try
        {
            var friend = await _accounts.FindByUsernameAsync(
                friendUsername, context.CancellationToken);

            friendId = friend?.Id ?? 0;
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbException)
        {
            Logger.LogError(ex,
                "Friend remove account lookup failed for {Friend}.",
                friendUsername);

            SendResult(context, message.RequestId,
                false, "unavailable",
                "Could not remove the friend. Please try again.");
            return;
        }

        if (friendId == 0 || friendId == userId)
        {
            SendResult(context, message.RequestId,
                false, "not_found", "No friendship with this user.");
            return;
        }

        bool removed;

        try
        {
            removed = await _friends.RemoveFriendAsync(
                userId, friendId, context.CancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbException)
        {
            Logger.LogError(ex,
                "Friend remove by {Username} of {Friend} failed.",
                context.AuthenticatedUsername, friendUsername);

            SendResult(context, message.RequestId,
                false, "unavailable",
                "Could not remove the friend. Please try again.");
            return;
        }

        if (!removed)
        {
            // Not friends (or the caller is not a participant) — the
            // same response in both cases, so friendships cannot be
            // probed by id/username.
            SendResult(context, message.RequestId,
                false, "not_found", "No friendship with this user.");
            return;
        }

        Logger.LogInformation(
            "User {Username} removed friend {Friend}.",
            context.AuthenticatedUsername, friendUsername);

        SendResult(context, message.RequestId,
            true, "ok",
            $"Removed {friendUsername} from your friends.");
    }

    private void SendResult(
        IMessageContext context,
        string requestId,
        bool success,
        string errorCode,
        string messageText)
    {
        context.TrySend(ChatMessageExtensions.Create(
            MessageTypes.FriendsResult,
            requestId,
            new Contracts.FriendsResult(
                success, errorCode, messageText, [])));
    }
}
