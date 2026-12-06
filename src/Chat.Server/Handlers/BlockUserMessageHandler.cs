using System.Data.Common;
using Chat.Protocol;
using Chat.Server.Core.Auth;
using Chat.Server.Core.Friends;
using Microsoft.Extensions.Logging;

namespace Chat.Server.Handlers;

/// <summary>
/// Handles "blocks.add" (M4-T4, P0 BLOCK-01): an authenticated user
/// blocks another user, addressed by username.
///
/// Business rules:
/// - the blocker id ALWAYS resolves from the authenticated identity,
///   never from a client-supplied field;
/// - self-block is rejected ("self_block");
/// - blocking is directional: only the blocker → blocked row is
///   created; the reverse direction is a separate, independent block;
/// - blocking removes any existing friendship ATOMICALLY (single
///   database transaction in the repository);
/// - blocking never deletes accounts, profiles, messages or
///   conversation history (rule 5);
/// - blocking does not touch shared groups (rule 7);
/// - idempotent: blocking an already-blocked user succeeds ("ok").
///
/// Dispatcher note: one message type per handler (M3-T3 lesson);
/// registered in BOTH DI lists in ServerServiceConfig.
/// </summary>
public class BlockUserMessageHandler : MessageHandlerBase
{
    /// <summary>Maximum accepted username length after trimming
    /// (matches the accounts.username column bound).</summary>
    public const int MaxUsernameLength = 100;

    private readonly IFriendRepository _friends;
    private readonly IAccountRepository _accounts;

    public override string MessageType => MessageTypes.BlocksAdd;

    public BlockUserMessageHandler(
        IFriendRepository friends,
        IAccountRepository accounts,
        ILogger<BlockUserMessageHandler> logger)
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

        if (!TryGetPayload<Contracts.BlocksAddRequest>(
                message, out var request,
                nameof(Contracts.BlocksAddRequest.Username)) ||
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
                "Block failed resolving {Username}.",
                context.AuthenticatedUsername);

            SendResult(context, message.RequestId,
                false, "unavailable",
                "Could not block the user. Please try again.");
            return;
        }

        if (blockerId == 0)
        {
            SendResult(context, message.RequestId,
                false, "unauthorized", "Authentication required.");
            return;
        }

        // Resolve the target account. Unknown username produces
        // "not_found" (no account enumeration).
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
                "Block account lookup failed for {Target}.",
                targetUsername);

            SendResult(context, message.RequestId,
                false, "unavailable",
                "Could not block the user. Please try again.");
            return;
        }

        if (blockedId == 0)
        {
            SendResult(context, message.RequestId,
                false, "not_found", "No such user.");
            return;
        }

        if (blockedId == blockerId)
        {
            SendResult(context, message.RequestId,
                false, "self_block", "You cannot block yourself.");
            return;
        }

        BlockUserStatus status;

        try
        {
            status = await _friends.BlockUserAsync(
                blockerId, blockedId, context.CancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbException)
        {
            Logger.LogError(ex,
                "Block by {Username} of {Target} failed.",
                context.AuthenticatedUsername, targetUsername);

            SendResult(context, message.RequestId,
                false, "unavailable",
                "Could not block the user. Please try again.");
            return;
        }

        switch (status)
        {
            case BlockUserStatus.Created:
                Logger.LogInformation(
                    "User {Username} blocked {Target}.",
                    context.AuthenticatedUsername, targetUsername);

                SendResult(context, message.RequestId,
                    true, "ok",
                    $"Blocked {targetUsername}.");
                break;

            case BlockUserStatus.SelfBlock:
                SendResult(context, message.RequestId,
                    false, "self_block", "You cannot block yourself.");
                break;

            case BlockUserStatus.TargetNotFound:
            case BlockUserStatus.ConcurrencyConflict:
            default:
                SendResult(context, message.RequestId,
                    false, "not_found", "No such user.");
                break;
        }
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
