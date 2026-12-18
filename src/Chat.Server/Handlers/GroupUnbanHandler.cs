using System.Data.Common;
using Chat.Protocol;
using Chat.Server.Core;
using Chat.Server.Core.Auth;
using Microsoft.Extensions.Logging;

namespace Chat.Server.Handlers;

/// <summary>
/// Handles "groups.unban" (approved ban decision): an ACTIVE ADMIN
/// lifts an ACTIVE ban on a user in one live GROUP by username.
///
/// Business rules:
/// - the caller ALWAYS resolves from the authenticated identity;
/// - the caller must be an ACTIVE ADMIN of a live GROUP;
/// - the target must have an ACTIVE ban (not_banned otherwise);
/// - unbanning sets unbanned_at / unbanned_by and preserves the ban
///   history row; the target is NOT re-added as a member — a fresh
///   add/invite is required afterwards.
///
/// Dispatcher note: one message type per handler (M3-T3 lesson);
/// registered in BOTH DI lists in ServerServiceConfig.
/// </summary>
public class GroupUnbanHandler : MessageHandlerBase
{
    private readonly IGroupRepository _groups;
    private readonly IAccountRepository _accounts;

    public override string MessageType => MessageTypes.GroupsUnban;

    public GroupUnbanHandler(
        IGroupRepository groups,
        IAccountRepository accounts,
        ILogger<GroupUnbanHandler> logger)
        : base(logger)
    {
        _groups = groups;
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
                false, Contracts.GroupManagementStatus.Unauthorized,
                "Authentication required.");
            return;
        }

        if (!TryGetPayload<Contracts.GroupsUnbanRequest>(
                message, out var request,
                nameof(Contracts.GroupsUnbanRequest.ConversationId),
                nameof(Contracts.GroupsUnbanRequest.TargetUsername)) ||
            request!.ConversationId <= 0 ||
            string.IsNullOrWhiteSpace(request.TargetUsername))
        {
            SendResult(context, message.RequestId,
                false, Contracts.GroupManagementStatus.InvalidRequest,
                "A conversation id and a target username are required.");
            return;
        }

        AccountRecord? caller;

        try
        {
            caller = await _accounts.FindByUsernameAsync(
                context.AuthenticatedUsername!, context.CancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbException)
        {
            Logger.LogError(ex,
                "Group unban failed resolving caller {Username}.",
                context.AuthenticatedUsername);

            SendResult(context, message.RequestId,
                false, Contracts.GroupManagementStatus.Unavailable,
                "Could not unban the user. Please try again.");
            return;
        }

        if (caller is null)
        {
            SendResult(context, message.RequestId,
                false, Contracts.GroupManagementStatus.Unauthorized,
                "Authentication required.");
            return;
        }

        AccountRecord? target;

        try
        {
            target = await _accounts.FindByUsernameAsync(
                request.TargetUsername, context.CancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbException)
        {
            Logger.LogError(ex,
                "Group unban failed resolving target {TargetUsername}.",
                request.TargetUsername);

            SendResult(context, message.RequestId,
                false, Contracts.GroupManagementStatus.Unavailable,
                "Could not unban the user. Please try again.");
            return;
        }

        if (target is null)
        {
            SendResult(context, message.RequestId,
                false, Contracts.GroupManagementStatus.TargetNotFound,
                "That user does not exist.");
            return;
        }

        GroupManagementOutcome outcome;

        try
        {
            outcome = await _groups.UnbanMemberAsync(
                request.ConversationId, caller.Id, target.Id,
                context.CancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbException)
        {
            Logger.LogError(ex,
                "Group unban failed for caller {Username} targeting {TargetUsername} in conversation {ConversationId}.",
                context.AuthenticatedUsername, request.TargetUsername,
                request.ConversationId);

            SendResult(context, message.RequestId,
                false, Contracts.GroupManagementStatus.Unavailable,
                "Could not unban the user. Please try again.");
            return;
        }

        SendOutcomeResult(context, message.RequestId, outcome,
            "Ban lifted.",
            "Could not unban the user. Please try again.");
    }

    private void SendResult(
        IMessageContext context,
        string requestId,
        bool success,
        string errorCode,
        string messageText)
    {
        context.TrySend(ChatMessageExtensions.Create(
            MessageTypes.GroupsBanResult,
            requestId,
            new Contracts.GroupManagementResult(
                success, errorCode, messageText)));
    }

    private void SendOutcomeResult(
        IMessageContext context,
        string requestId,
        GroupManagementOutcome outcome,
        string successMessage,
        string failureMessage)
    {
        (bool success, string errorCode, string messageText) = outcome switch
        {
            GroupManagementOutcome.Success =>
                (true, Contracts.GroupBanStatus.Ok, successMessage),
            GroupManagementOutcome.GroupNotFound =>
                (false, Contracts.GroupManagementStatus.GroupNotFound,
                    "Group not found."),
            GroupManagementOutcome.NotMember =>
                (false, Contracts.GroupManagementStatus.NotMember,
                    "You are not an active member of this group."),
            GroupManagementOutcome.NotAdmin =>
                (false, Contracts.GroupManagementStatus.NotAdmin,
                    "Only group admins can perform this action."),
            GroupManagementOutcome.TargetNotFound =>
                (false, Contracts.GroupManagementStatus.TargetNotFound,
                    "That user does not exist."),
            GroupManagementOutcome.InvalidRequest =>
                (false, Contracts.GroupBanStatus.NotBanned,
                    "That user is not banned from this group."),
            GroupManagementOutcome.Failed =>
                (false, Contracts.GroupManagementStatus.Unavailable,
                    failureMessage),
            _ => (false, Contracts.GroupManagementStatus.Unavailable,
                failureMessage)
        };

        context.TrySend(ChatMessageExtensions.Create(
            MessageTypes.GroupsBanResult,
            requestId,
            new Contracts.GroupManagementResult(
                success, errorCode, messageText)));
    }
}
