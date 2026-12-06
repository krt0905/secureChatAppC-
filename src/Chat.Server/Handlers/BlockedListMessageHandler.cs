using System.Data.Common;
using Chat.Protocol;
using Chat.Server.Core.Auth;
using Chat.Server.Core.Friends;
using Microsoft.Extensions.Logging;

namespace Chat.Server.Handlers;

/// <summary>
/// Handles "blocks.list" (M4-T4, P0 BLOCK-03): an authenticated user
/// lists the users they have blocked.
///
/// Business rules:
/// - the blocker id ALWAYS resolves from the authenticated identity,
///   never from a client-supplied field — there is no way to address
///   another user's block list;
/// - blocking is directional: only rows where the caller is the
///   blocker are returned; a user cannot discover who blocked them;
/// - public data only (username, display name, avatar reference).
///
/// Dispatcher note: one message type per handler (M3-T3 lesson);
/// registered in BOTH DI lists in ServerServiceConfig.
/// </summary>
public class BlockedListMessageHandler : MessageHandlerBase
{
    private readonly IFriendRepository _friends;
    private readonly IAccountRepository _accounts;

    public override string MessageType => MessageTypes.BlocksList;

    public BlockedListMessageHandler(
        IFriendRepository friends,
        IAccountRepository accounts,
        ILogger<BlockedListMessageHandler> logger)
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
        long blockerId;
        try
        {
            var account = await _accounts.FindByUsernameAsync(
                context.AuthenticatedUsername!, context.CancellationToken);

            blockerId = account?.Id ?? 0;
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbException)
        {
            Logger.LogError(ex,
                "Block list failed resolving {Username}.",
                context.AuthenticatedUsername);

            SendResult(context, message.RequestId,
                false, "unavailable",
                "Could not load the block list. Please try again.", []);
            return;
        }

        if (blockerId == 0)
        {
            SendResult(context, message.RequestId,
                false, "unauthorized", "Authentication required.", []);
            return;
        }

        IReadOnlyList<BlockedUserSummary> blocked;

        try
        {
            blocked = await _friends.ListBlockedUsersAsync(
                blockerId, context.CancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbException)
        {
            Logger.LogError(ex,
                "Block list for {Username} failed.",
                context.AuthenticatedUsername);

            SendResult(context, message.RequestId,
                false, "unavailable",
                "Could not load the block list. Please try again.", []);
            return;
        }

        var items = blocked
            .Select(b => new Contracts.BlockedListItem(
                b.Username, b.DisplayName, b.AvatarPath))
            .ToList();

        Logger.LogInformation(
            "User {Username} listed {Count} blocked user(s).",
            context.AuthenticatedUsername, items.Count);

        SendResult(context, message.RequestId,
            true, "ok",
            items.Count == 0
                ? "You have not blocked anyone."
                : $"You have blocked {items.Count} user(s).",
            items);
    }

    private void SendResult(
        IMessageContext context,
        string requestId,
        bool success,
        string errorCode,
        string messageText,
        List<Contracts.BlockedListItem> blocked)
    {
        context.TrySend(ChatMessageExtensions.Create(
            MessageTypes.BlocksResult,
            requestId,
            new Contracts.BlocksResult(
                success, errorCode, messageText, blocked)));
    }
}
