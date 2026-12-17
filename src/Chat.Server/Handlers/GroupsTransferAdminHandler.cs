using System.Data.Common;
using Chat.Protocol;
using Chat.Server.Core;
using Chat.Server.Core.Auth;
using Chat.Server.Core.Profiles;
using Microsoft.Extensions.Logging;

namespace Chat.Server.Handlers;

/// <summary>
/// Handles "groups.transfer_admin" (single-ADMIN ownership model):
/// the current ACTIVE ADMIN transfers ownership to an ACTIVE MEMBER.
///
/// Approved rules implemented here:
/// - RULE 7: only the current ADMIN may transfer ownership; the
///   successor must be an ACTIVE MEMBER and cannot be the caller;
/// - RULE 8: old ADMIN → MEMBER and successor → ADMIN happen in ONE
///   transaction (atomic; exactly one ACTIVE ADMIN remains);
/// - RULE 9: with LeaveAfterTransfer the old ADMIN also leaves in
///   the SAME transaction (transfer-and-leave — no intermediate
///   ownerless state);
/// - the caller ALWAYS resolves from the authenticated identity and
///   the successor from the normalized username — client-supplied
///   ids are never trusted;
/// - the repository enforces the whole invariant set under the
///   conversation row FOR UPDATE lock (concurrent transfers
///   serialize; multiple ADMINs can never be created);
/// - M6-T3 (O3): a role_changed groups.event is published to the
///   ONLINE ACTIVE members after the commit, carrying DISPLAY NAMES
///   (RULE 15) — login usernames are never rendered by clients.
///
/// Dispatcher note: one message type per handler (M3-T3 lesson);
/// registered in BOTH DI lists in ServerServiceConfig.
/// </summary>
public class GroupsTransferAdminHandler : MessageHandlerBase
{
    private readonly IGroupRepository _groups;
    private readonly IAccountRepository _accounts;
    private readonly IUserProfileRepository _profiles;
    private readonly GroupEventPublisher _events;

    public override string MessageType => MessageTypes.GroupsTransferAdmin;

    public GroupsTransferAdminHandler(
        IGroupRepository groups,
        IAccountRepository accounts,
        IUserProfileRepository profiles,
        GroupEventPublisher events,
        ILogger<GroupsTransferAdminHandler> logger)
        : base(logger)
    {
        _groups = groups;
        _accounts = accounts;
        _profiles = profiles;
        _events = events;
    }

    public override async Task HandleAsync(
        IMessageContext context,
        ChatMessage message)
    {
        if (!context.IsAuthenticated ||
            string.IsNullOrEmpty(context.AuthenticatedUsername))
        {
            SendResult(context, message.RequestId,
                false, Contracts.GroupManagementStatus.Unauthorized,
                "Authentication required.");
            return;
        }

        if (!TryGetPayload<Contracts.GroupsTransferAdminRequest>(
                message, out var request,
                nameof(Contracts.GroupsTransferAdminRequest.ConversationId),
                nameof(Contracts.GroupsTransferAdminRequest.TargetUsername)) ||
            request!.ConversationId <= 0 ||
            string.IsNullOrWhiteSpace(request.TargetUsername))
        {
            SendResult(context, message.RequestId,
                false, Contracts.GroupManagementStatus.InvalidRequest,
                "A conversation id and a target username are required.");
            return;
        }

        // Resolve the caller's account id from the authenticated
        // identity (never from a client-supplied field).
        AccountRecord? caller;

        try
        {
            caller = await _accounts.FindByUsernameAsync(
                context.AuthenticatedUsername!, context.CancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbException)
        {
            Logger.LogError(ex,
                "Group transfer-admin failed resolving caller {Username}.",
                context.AuthenticatedUsername);

            SendResult(context, message.RequestId,
                false, Contracts.GroupManagementStatus.Unavailable,
                "Could not transfer ownership. Please try again.");
            return;
        }

        if (caller is null)
        {
            SendResult(context, message.RequestId,
                false, Contracts.GroupManagementStatus.Unauthorized,
                "Authentication required.");
            return;
        }

        // Resolve the successor by username server-side.
        AccountRecord? successor;

        try
        {
            successor = await _accounts.FindByUsernameAsync(
                request.TargetUsername, context.CancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbException)
        {
            Logger.LogError(ex,
                "Group transfer-admin failed resolving successor {TargetUsername}.",
                request.TargetUsername);

            SendResult(context, message.RequestId,
                false, Contracts.GroupManagementStatus.Unavailable,
                "Could not transfer ownership. Please try again.");
            return;
        }

        if (successor is null)
        {
            SendResult(context, message.RequestId,
                false, Contracts.GroupManagementStatus.TargetNotFound,
                "That user does not exist.");
            return;
        }

        GroupManagementOutcome outcome;

        try
        {
            outcome = await _groups.TransferAdminAsync(
                request.ConversationId, caller.Id, successor.Id,
                request.LeaveAfterTransfer, context.CancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbException)
        {
            Logger.LogError(ex,
                "Group transfer-admin failed for caller {Username} to {TargetUsername} in conversation {ConversationId}.",
                context.AuthenticatedUsername, request.TargetUsername,
                request.ConversationId);

            SendResult(context, message.RequestId,
                false, Contracts.GroupManagementStatus.Unavailable,
                "Could not transfer ownership. Please try again.");
            return;
        }

        GroupLeaveHandler.SendManagementResult(
            context, message.RequestId, outcome,
            request.LeaveAfterTransfer
                ? "Ownership transferred. You have left the group."
                : "Ownership transferred.",
            "Could not transfer ownership. Please try again.");

        // M6-T3 (O3): notify the ONLINE ACTIVE members after the
        // commit. Display names are resolved for the system
        // notification (RULE 15); a missing profile degrades to an
        // empty display name — the client falls back to a neutral
        // label and delivery is never blocked by this lookup.
        if (outcome == GroupManagementOutcome.Success)
        {
            CreatedGroup? group = await _groups.FindGroupByIdAsync(
                request.ConversationId, context.CancellationToken);

            if (group is not null)
            {
                string actorDisplayName = await ResolveDisplayNameAsync(
                    caller.Id, context.CancellationToken);
                string targetDisplayName = await ResolveDisplayNameAsync(
                    successor.Id, context.CancellationToken);

                // GROUP SYSTEM NOTIFICATIONS: durable SYSTEM row +
                // groups.received push with the real message id.
                string systemText =
                    $"{ResolveDisplayName(actorDisplayName)} đã chuyển quyền Admin cho {ResolveDisplayName(targetDisplayName)}";

                await _events.PublishAsync(
                    Contracts.GroupEventTypes.RoleChanged,
                    request.ConversationId,
                    group.Name,
                    context.AuthenticatedUsername!,
                    request.TargetUsername.Trim(),
                    "ADMIN",
                    context.CancellationToken,
                    actorDisplayName,
                    targetDisplayName,
                    actorAccountId: caller.Id,
                    systemText: systemText);
            }
        }
    }

    private async Task<string> ResolveDisplayNameAsync(
        long accountId,
        CancellationToken cancellationToken)
    {
        try
        {
            return (await _profiles.GetByUserIdAsync(
                accountId, cancellationToken))?.DisplayName ?? "";
        }
        catch (Exception ex) when (
            ex is InvalidOperationException or DbException)
        {
            return "";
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
            MessageTypes.GroupsManagementResult,
            requestId,
            new Contracts.GroupManagementResult(
                success, errorCode, messageText)));
    }
}
