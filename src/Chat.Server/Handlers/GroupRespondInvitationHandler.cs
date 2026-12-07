using System.Data.Common;
using Chat.Protocol;
using Chat.Server.Core;
using Chat.Server.Core.Auth;
using Chat.Server.Core.Groups;
using Microsoft.Extensions.Logging;

namespace Chat.Server.Handlers;

/// <summary>
/// Handles "groups.respond_invitation" (M5-T2, P0 GROUP-01
/// workflow): the invited target accepts or declines an INVITED
/// group invitation.
///
/// Business rules:
/// - only AUTHENTICATED users may respond (BR-01) — the responder id
///   ALWAYS resolves from the authenticated identity;
/// - ONLY the invited target may respond (BR-10/BR-11); any other
///   caller receives invitation_not_found (no enumeration);
/// - allowed transitions ONLY (BR-12, §6 state machine):
///     INVITED → WAITING_APPROVAL  (accept)
///     INVITED → DECLINED          (decline)
///   DECLINED/WAITING_APPROVAL/APPROVED/REJECTED/CANCELLED rows can
///   never be answered again — invalid transitions are rejected,
///   never silently accepted;
/// - responded_at is set from server time; reviewed_by and
///   reviewed_at stay NULL (BR-10 — admin review is M5-T3, BR-14);
/// - NO conversation_members row is created (BR-15 — membership
///   creation belongs to M5-T3 after admin approval);
/// - the invitation row is preserved as history (BR-13).
///
/// Dispatcher note: one message type per handler (M3-T3 lesson);
/// registered in BOTH DI lists in ServerServiceConfig.
/// </summary>
public class GroupRespondInvitationHandler : MessageHandlerBase
{
    private readonly IGroupInvitationRepository _invitations;
    private readonly IAccountRepository _accounts;

    public override string MessageType => MessageTypes.GroupsRespondInvitation;

    public GroupRespondInvitationHandler(
        IGroupInvitationRepository invitations,
        IAccountRepository accounts,
        ILogger<GroupRespondInvitationHandler> logger)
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

        if (!TryGetPayload<Contracts.GroupRespondInvitationRequest>(
                message, out var request,
                nameof(Contracts.GroupRespondInvitationRequest.InvitationId),
                nameof(Contracts.GroupRespondInvitationRequest.Accept)) ||
            request!.InvitationId <= 0)
        {
            SendResult(context, message.RequestId,
                false, Contracts.GroupInvitationStatus.InvalidRequest,
                "An invitation id and an accept flag are required.", []);
            return;
        }

        // Resolve the responder's account id from the authenticated
        // identity (never from a client-supplied field).
        AccountRecord? responder;
        try
        {
            responder = await _accounts.FindByUsernameAsync(
                context.AuthenticatedUsername!, context.CancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbException)
        {
            Logger.LogError(ex,
                "Group invitation response failed resolving {Username}.",
                context.AuthenticatedUsername);

            SendResult(context, message.RequestId,
                false, Contracts.GroupInvitationStatus.Unavailable,
                "Could not process the response. Please try again.", []);
            return;
        }

        if (responder is null)
        {
            SendResult(context, message.RequestId,
                false, Contracts.GroupInvitationStatus.Unauthorized,
                "Authentication required.", []);
            return;
        }

        GroupInvitationRespondStatus status;

        try
        {
            status = await _invitations.RespondToInvitationAsync(
                request.InvitationId, responder.Id, request.Accept,
                context.CancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbException)
        {
            Logger.LogError(ex,
                "Group invitation response ({Accept}) for invitation {InvitationId} by {Username} failed.",
                request.Accept, request.InvitationId,
                context.AuthenticatedUsername);

            SendResult(context, message.RequestId,
                false, Contracts.GroupInvitationStatus.Unavailable,
                "Could not process the response. Please try again.", []);
            return;
        }

        switch (status)
        {
            case GroupInvitationRespondStatus.Success:
                Logger.LogInformation(
                    "User {Username} {Action} group invitation {InvitationId}.",
                    context.AuthenticatedUsername,
                    request.Accept ? "accepted" : "declined",
                    request.InvitationId);

                SendResult(context, message.RequestId,
                    true, Contracts.GroupInvitationStatus.Ok,
                    request.Accept
                        ? "Invitation accepted. Waiting for admin approval."
                        : "Invitation declined.",
                    []);
                break;

            case GroupInvitationRespondStatus.NotFound:
                SendResult(context, message.RequestId,
                    false, Contracts.GroupInvitationStatus.InvitationNotFound,
                    "Invitation not found.", []);
                break;

            case GroupInvitationRespondStatus.InvalidState:
                SendResult(context, message.RequestId,
                    false, Contracts.GroupInvitationStatus.InvalidState,
                    "This invitation has already been processed.", []);
                break;

            case GroupInvitationRespondStatus.GroupNotFound:
                SendResult(context, message.RequestId,
                    false, Contracts.GroupInvitationStatus.GroupNotFound,
                    "Group not found.", []);
                break;

            case GroupInvitationRespondStatus.Failed:
            default:
                SendResult(context, message.RequestId,
                    false, Contracts.GroupInvitationStatus.Unavailable,
                    "Could not process the response. Please try again.", []);
                break;
        }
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
