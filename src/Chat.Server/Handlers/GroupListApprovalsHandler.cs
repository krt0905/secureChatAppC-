using System.Data.Common;
using Chat.Protocol;
using Chat.Server.Core;
using Chat.Server.Core.Auth;
using Chat.Server.Core.Groups;
using Microsoft.Extensions.Logging;

namespace Chat.Server.Handlers;

/// <summary>
/// Handles "groups.list_approvals" (M5-T3, P0 GROUP-01 workflow): an
/// authenticated ACTIVE ADMIN lists the WAITING_APPROVAL invitations
/// of the groups they administer.
///
/// Business rules:
/// - only AUTHENTICATED users may list — the admin id ALWAYS
///   resolves from the authenticated identity; the payload is empty
///   and there is no way to address another admin's queue;
/// - only WAITING_APPROVAL invitations of live GROUP conversations
///   where the caller holds an ACTIVE ADMIN membership are listed;
/// - decision M5-T3-D01: an invitation remains listed even if its
///   original inviter has since left the group;
/// - each row carries public data only: group name, invited
///   username, inviter username, creation time — never reviewer
///   metadata or other groups' queues.
///
/// Dispatcher note: one message type per handler (M3-T3 lesson);
/// registered in BOTH DI lists in ServerServiceConfig.
/// </summary>
public class GroupListApprovalsHandler : MessageHandlerBase
{
    private readonly IGroupInvitationRepository _invitations;
    private readonly IAccountRepository _accounts;

    public override string MessageType => MessageTypes.GroupsListApprovals;

    public GroupListApprovalsHandler(
        IGroupInvitationRepository invitations,
        IAccountRepository accounts,
        ILogger<GroupListApprovalsHandler> logger)
        : base(logger)
    {
        _invitations = invitations;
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
                false, Contracts.GroupApprovalStatus.Unauthorized,
                "Authentication required.", []);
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
                "Admin approval list failed resolving caller {Username}.",
                context.AuthenticatedUsername);

            SendResult(context, message.RequestId,
                false, Contracts.GroupApprovalStatus.Unavailable,
                "Could not load approvals. Please try again.", []);
            return;
        }

        if (caller is null)
        {
            SendResult(context, message.RequestId,
                false, Contracts.GroupApprovalStatus.Unauthorized,
                "Authentication required.", []);
            return;
        }

        IReadOnlyList<GroupApprovalSummary> approvals;

        try
        {
            approvals = await _invitations.ListPendingApprovalsAsync(
                caller.Id, context.CancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbException)
        {
            Logger.LogError(ex,
                "Admin approval list failed for {Username}.",
                context.AuthenticatedUsername);

            SendResult(context, message.RequestId,
                false, Contracts.GroupApprovalStatus.Unavailable,
                "Could not load approvals. Please try again.", []);
            return;
        }

        Logger.LogInformation(
            "Admin {Username} listed {Count} pending group approval(s).",
            context.AuthenticatedUsername, approvals.Count);

        SendResult(context, message.RequestId,
            true, Contracts.GroupApprovalStatus.Ok,
            approvals.Count == 0
                ? "You have no pending approvals."
                : $"You have {approvals.Count} pending approval(s).",
            approvals
                .Select(a => new Contracts.GroupApprovalItem(
                    a.InvitationId,
                    a.ConversationId,
                    a.GroupName,
                    a.InvitedUsername,
                    a.InviterUsername,
                    a.CreatedAtUtc,
                    a.InvitedDisplayName,
                    a.InviterDisplayName))
                .ToList());
    }

    private void SendResult(
        IMessageContext context,
        string requestId,
        bool success,
        string errorCode,
        string messageText,
        List<Contracts.GroupApprovalItem> items)
    {
        context.TrySend(ChatMessageExtensions.Create(
            MessageTypes.GroupsApprovalResult,
            requestId,
            new Contracts.GroupsApprovalResult(
                success, errorCode, messageText, items)));
    }
}
