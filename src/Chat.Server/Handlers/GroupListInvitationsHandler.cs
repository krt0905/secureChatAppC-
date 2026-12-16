using System.Data.Common;
using Chat.Protocol;
using Chat.Server.Core;
using Chat.Server.Core.Auth;
using Chat.Server.Core.Groups;
using Microsoft.Extensions.Logging;

namespace Chat.Server.Handlers;

/// <summary>
/// Handles "groups.list_invitations" (M5-T2, P0 GROUP-01 workflow):
/// an authenticated user lists their own incoming group invitations.
///
/// Business rules:
/// - only AUTHENTICATED users may list (BR-01) — the target id
///   ALWAYS resolves from the authenticated identity; the request
///   payload is empty and there is no way to address another user's
///   invitation inbox (BR-17, no cross-user disclosure);
/// - only ACTIVE invitations (status INVITED) are listed; terminal
///   rows (DECLINED, APPROVED, REJECTED, CANCELLED) remain in the
///   database as history (BR-13) but are not shown;
/// - each row carries public data only: group name, inviter
///   username, creation time and status — never reviewer metadata,
///   settings or message content.
///
/// Dispatcher note: one message type per handler (M3-T3 lesson);
/// registered in BOTH DI lists in ServerServiceConfig.
/// </summary>
public class GroupListInvitationsHandler : MessageHandlerBase
{
    private readonly IGroupInvitationRepository _invitations;
    private readonly IAccountRepository _accounts;

    public override string MessageType => MessageTypes.GroupsListInvitations;

    public GroupListInvitationsHandler(
        IGroupInvitationRepository invitations,
        IAccountRepository accounts,
        ILogger<GroupListInvitationsHandler> logger)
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
                false, Contracts.GroupInvitationStatus.Unauthorized,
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
                "Group invitation list failed resolving caller {Username}.",
                context.AuthenticatedUsername);

            SendResult(context, message.RequestId,
                false, Contracts.GroupInvitationStatus.Unavailable,
                "Could not load invitations. Please try again.", []);
            return;
        }

        if (caller is null)
        {
            SendResult(context, message.RequestId,
                false, Contracts.GroupInvitationStatus.Unauthorized,
                "Authentication required.", []);
            return;
        }

        IReadOnlyList<GroupInvitationSummary> invitations;

        try
        {
            invitations = await _invitations.ListIncomingInvitationsAsync(
                caller.Id, context.CancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbException)
        {
            Logger.LogError(ex,
                "Group invitation list failed for {Username}.",
                context.AuthenticatedUsername);

            SendResult(context, message.RequestId,
                false, Contracts.GroupInvitationStatus.Unavailable,
                "Could not load invitations. Please try again.", []);
            return;
        }

        Logger.LogInformation(
            "User {Username} listed {Count} group invitation(s).",
            context.AuthenticatedUsername, invitations.Count);

        SendResult(context, message.RequestId,
            true, Contracts.GroupInvitationStatus.Ok,
            invitations.Count == 0
                ? "You have no group invitations."
                : $"You have {invitations.Count} group invitation(s).",
            invitations
                .Select(i => new Contracts.GroupInvitationItem(
                    i.InvitationId,
                    i.ConversationId,
                    i.GroupName,
                    i.InviterUsername,
                    i.CreatedAtUtc,
                    i.Status,
                    i.InviterDisplayName))
                .ToList());
    }

    private void SendResult(
        IMessageContext context,
        string requestId,
        bool success,
        string errorCode,
        string messageText,
        List<Contracts.GroupInvitationItem> items)
    {
        context.TrySend(ChatMessageExtensions.Create(
            MessageTypes.GroupsInvitationResult,
            requestId,
            new Contracts.GroupsInvitationResult(
                success, errorCode, messageText, items)));
    }
}
