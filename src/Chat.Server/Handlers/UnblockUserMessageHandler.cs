using System.Data.Common;
using Chat.Protocol;
using Chat.Server.Core.Auth;
using Chat.Server.Core.Friends;
using Microsoft.Extensions.Logging;

namespace Chat.Server.Handlers;

/// <summary>
/// Handles "blocks.remove" (M4-T4, P0 BLOCK-02): an authenticated
/// user unblocks a previously blocked user, addressed by username.
///
/// Business rules:
/// - the blocker id ALWAYS resolves from the authenticated identity,
///   never from a client-supplied field;
/// - ONLY the blocker may unblock: the repository lookup is
///   directional (blocker → blocked), so a non-blocker's attempt
///   finds no row and receives "not_found" — the same response as an
///   unknown username, so block lists cannot be enumerated;
/// - unblocking is idempotent-safe: a non-existent block is reported
///   as "not_found", never as an error;
/// - unblocking never deletes accounts, profiles, messages or
///   conversation history (rule 5);
/// - unblocking does not restore a friendship (rule 4 is one-way:
///   block removed it; re-friending requires a new friend request).
///
/// Dispatcher note: one message type per handler (M3-T3 lesson);
/// registered in BOTH DI lists in ServerServiceConfig.
/// </summary>
public class UnblockUserMessageHandler : MessageHandlerBase
{
    /// <summary>Maximum accepted username length after trimming
    /// (matches the accounts.username column bound).</summary>
    public const int MaxUsernameLength = 100;

    private readonly IFriendRepository _friends;
    private readonly IAccountRepository _accounts;

    public override string MessageType => MessageTypes.BlocksRemove;

    public UnblockUserMessageHandler(
        IFriendRepository friends,
        IAccountRepository accounts,
        ILogger<UnblockUserMessageHandler> logger)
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

        if (!TryGetPayload<Contracts.BlocksRemoveRequest>(
                message, out var request,
                nameof(Contracts.BlocksRemoveRequest.Username)) ||
            request!.Username is null)
        {
            SendResult(context, message.RequestId,
                false, "invalid_username",
                "Username is required.");
            return;
        }

        string targetUsername = request.Username.Trim();

        if (targetUsername.Length is < 1 or > MaxUsernameLength)
        {
            SendResult(context, message.RequestId,
                false, "invalid_username",
                $"Username must contain 1 to {MaxUsernameLength} characters.");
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
                "Unblock failed resolving {Username}.",
                context.AuthenticatedUsername);

            SendResult(context, message.RequestId,
                false, "unavailable",
                "Could not unblock the user. Please try again.");
            return;
        }

        if (blockerId == 0)
        {
            SendResult(context, message.RequestId,
                false, "unauthorized", "Authentication required.");
            return;
        }

        // Resolve the target account. Unknown username and
        // not-blocked produce the same "not_found" (no enumeration).
        long blockedId;
        try
        {
            var target = await _accounts.FindByUsernameAsync(
                targetUsername, context.CancellationToken);

            blockedId = target?.Id ?? 0;
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbException)
        {
            Logger.LogError(ex,
                "Unblock account lookup failed for {Target}.",
                targetUsername);

            SendResult(context, message.RequestId,
                false, "unavailable",
                "Could not unblock the user. Please try again.");
            return;
        }

        if (blockedId == 0)
        {
            SendResult(context, message.RequestId,
                false, "not_found", "This user is not blocked.");
            return;
        }

        UnblockUserStatus status;

        try
        {
            status = await _friends.UnblockUserAsync(
                blockerId, blockedId, context.CancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbException)
        {
            Logger.LogError(ex,
                "Unblock by {Username} of {Target} failed.",
                context.AuthenticatedUsername, targetUsername);

            SendResult(context, message.RequestId,
                false, "unavailable",
                "Could not unblock the user. Please try again.");
            return;
        }

        if (status != UnblockUserStatus.Success)
        {
            // Not blocked (or the caller is not the blocker) — the
            // same response in both cases, so block state cannot be
            // probed by username.
            SendResult(context, message.RequestId,
                false, "not_found", "This user is not blocked.");
            return;
        }

        Logger.LogInformation(
            "User {Username} unblocked {Target}.",
            context.AuthenticatedUsername, targetUsername);

        SendResult(context, message.RequestId,
            true, "ok",
            $"Unblocked {targetUsername}.");
    }

    private void SendResult(
        IMessageContext context,
        string requestId,
        bool success,
        string errorCode,
        string messageText)
    {
        context.TrySend(ChatMessageExtensions.Create(
            MessageTypes.BlocksResult,
            requestId,
            new Contracts.BlocksResult(
                success, errorCode, messageText, [])));
    }
}
