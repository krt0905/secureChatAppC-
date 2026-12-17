using System.Data.Common;
using Chat.Protocol;
using Chat.Server.Core;
using Chat.Server.Core.Auth;
using Chat.Server.Core.Groups;
using Chat.Server.Core.Profiles;
using Microsoft.Extensions.Logging;

namespace Chat.Server.Handlers;

/// <summary>
/// Handles "groups.review_invitation" (M5-T3, P0 GROUP-01 workflow):
/// an authenticated ACTIVE ADMIN approves or rejects a
/// WAITING_APPROVAL group invitation.
///
/// Business rules:
/// - only AUTHENTICATED users may review — the admin id ALWAYS
///   resolves from the authenticated identity, never from a
///   client-supplied field;
/// - ONLY an ACTIVE ADMIN of the invitation's group may review:
///   MEMBER, former member (left_at != NULL) and admins of other
///   groups all receive the same generic not_admin (no enumeration);
///   multiple ADMINs have equal permissions; no OWNER role exists;
/// - allowed transitions ONLY: WAITING_APPROVAL → APPROVED (creates
///   the target's MEMBER membership atomically, max 50 active
///   members enforced) and WAITING_APPROVAL → REJECTED (reviewer
///   metadata set, share_all_history forced false, NO membership);
///   all other transitions are rejected as invalid_state;
/// - decision M5-T3-D01: the invitation remains reviewable even if
///   its original inviter has since left the group;
/// - decision M5-T3-D02: on approval with share_all_history the new
///   membership's history_access_from = group created_at, otherwise
///   the membership's joined_at; rejoining users always get a NEW
///   membership interval;
/// - the invitation row is preserved as history (never deleted).
///
/// Dispatcher note: one message type per handler (M3-T3 lesson);
/// registered in BOTH DI lists in ServerServiceConfig.
/// </summary>
public class GroupReviewInvitationHandler : MessageHandlerBase
{
    private readonly IGroupInvitationRepository _invitations;
    private readonly IAccountRepository _accounts;
    private readonly IUserProfileRepository _profiles;
    private readonly GroupEventPublisher _events;

    public override string MessageType => MessageTypes.GroupsReviewInvitation;

    public GroupReviewInvitationHandler(
        IGroupInvitationRepository invitations,
        IAccountRepository accounts,
        IUserProfileRepository profiles,
        GroupEventPublisher events,
        ILogger<GroupReviewInvitationHandler> logger)
        : base(logger)
    {
        _invitations = invitations;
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
                false, Contracts.GroupApprovalStatus.Unauthorized,
                "Authentication required.", []);
            return;
        }

        if (!TryGetPayload<Contracts.GroupReviewInvitationRequest>(
                message, out var request,
                nameof(Contracts.GroupReviewInvitationRequest.InvitationId),
                nameof(Contracts.GroupReviewInvitationRequest.Approve),
                nameof(Contracts.GroupReviewInvitationRequest.ShareAllHistory)) ||
            request!.InvitationId <= 0)
        {
            SendResult(context, message.RequestId,
                false, Contracts.GroupApprovalStatus.InvalidRequest,
                "An invitation id and an approve flag are required.", []);
            return;
        }

        // Resolve the admin's account id from the authenticated
        // identity (never from a client-supplied field).
        AccountRecord? admin;
        try
        {
            admin = await _accounts.FindByUsernameAsync(
                context.AuthenticatedUsername!, context.CancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbException)
        {
            Logger.LogError(ex,
                "Group invitation review failed resolving {Username}.",
                context.AuthenticatedUsername);

            SendResult(context, message.RequestId,
                false, Contracts.GroupApprovalStatus.Unavailable,
                "Could not process the review. Please try again.", []);
            return;
        }

        if (admin is null)
        {
            SendResult(context, message.RequestId,
                false, Contracts.GroupApprovalStatus.Unauthorized,
                "Authentication required.", []);
            return;
        }

        GroupApprovalStatus status;

        try
        {
            status = await _invitations.ReviewInvitationAsync(
                request.InvitationId, admin.Id, request.Approve,
                request.ShareAllHistory, context.CancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbException)
        {
            Logger.LogError(ex,
                "Group invitation review ({Approve}) for invitation {InvitationId} by {Username} failed.",
                request.Approve, request.InvitationId,
                context.AuthenticatedUsername);

            SendResult(context, message.RequestId,
                false, Contracts.GroupApprovalStatus.Unavailable,
                "Could not process the review. Please try again.", []);
            return;
        }

        switch (status)
        {
            case GroupApprovalStatus.Success:
                Logger.LogInformation(
                    "Admin {Username} {Action} group invitation {InvitationId}.",
                    context.AuthenticatedUsername,
                    request.Approve ? "approved" : "rejected",
                    request.InvitationId);

                SendResult(context, message.RequestId,
                    true, Contracts.GroupApprovalStatus.Ok,
                    request.Approve
                        ? "Invitation approved. The member has been added."
                        : "Invitation rejected.",
                    []);

                // M6-T3 (O3): on approval the target's membership was
                // created in the same committed transaction — notify
                // the ONLINE ACTIVE members (including the new member)
                // after the commit. Rejections never notify.
                if (request.Approve)
                {
                    GroupInvitationDetail? detail =
                        await _invitations.FindInvitationDetailAsync(
                            request.InvitationId, context.CancellationToken);

                    if (detail is not null)
                    {
                        // RULE 15: resolve display names for the
                        // durable system notification (never login
                        // usernames). A missing profile degrades to an
                        // empty display name — the neutral fallback
                        // applies client-side; delivery is never
                        // blocked by this lookup.
                        string actorDisplayName = await ResolveDisplayNameAsync(
                            admin.Id, context.CancellationToken);

                        // GroupInvitationDetail carries only the target
                        // USERNAME — resolve the stable account id
                        // server-side for the display-name lookup and
                        // the SYSTEM row's sender identity.
                        AccountRecord? targetAccount = await _accounts.FindByUsernameAsync(
                            detail.TargetUsername, context.CancellationToken);

                        string targetDisplayName = targetAccount is null
                            ? ""
                            : await ResolveDisplayNameAsync(
                                targetAccount.Id, context.CancellationToken);

                        // GROUP SYSTEM NOTIFICATIONS: durable SYSTEM
                        // row + groups.received push with the real
                        // message id.
                        string systemText =
                            $"{ResolveName(actorDisplayName)} đã thêm {ResolveName(targetDisplayName)} vào nhóm";

                        await _events.PublishAsync(
                            Contracts.GroupEventTypes.MemberAdded,
                            detail.ConversationId,
                            detail.GroupName,
                            context.AuthenticatedUsername!,
                            detail.TargetUsername,
                            cancellationToken: context.CancellationToken,
                            actorDisplayName: actorDisplayName,
                            targetDisplayName: targetDisplayName,
                            actorAccountId: admin.Id,
                            systemText: systemText);
                    }
                }

                break;

            case GroupApprovalStatus.NotFound:
                SendResult(context, message.RequestId,
                    false, Contracts.GroupApprovalStatus.InvitationNotFound,
                    "Invitation not found.", []);
                break;

            case GroupApprovalStatus.NotAdmin:
                SendResult(context, message.RequestId,
                    false, Contracts.GroupApprovalStatus.NotAdmin,
                    "Only an active admin of this group can review invitations.", []);
                break;

            case GroupApprovalStatus.InvalidState:
                SendResult(context, message.RequestId,
                    false, Contracts.GroupApprovalStatus.InvalidState,
                    "This invitation has already been processed.", []);
                break;

            case GroupApprovalStatus.GroupNotFound:
                SendResult(context, message.RequestId,
                    false, Contracts.GroupApprovalStatus.GroupNotFound,
                    "Group not found.", []);
                break;

            case GroupApprovalStatus.AlreadyMember:
                SendResult(context, message.RequestId,
                    false, Contracts.GroupApprovalStatus.AlreadyMember,
                    "This user is already a member of the group.", []);
                break;

            case GroupApprovalStatus.GroupFull:
                SendResult(context, message.RequestId,
                    false, Contracts.GroupApprovalStatus.GroupFull,
                    $"The group is full ({GroupRules.MaxMembers} members maximum).", []);
                break;

            case GroupApprovalStatus.Failed:
            default:
                SendResult(context, message.RequestId,
                    false, Contracts.GroupApprovalStatus.Unavailable,
                    "Could not process the review. Please try again.", []);
                break;
        }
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

    /// <summary>Neutral fallback for the formatted system text — an
    /// empty display name becomes "Người dùng", never a login
    /// username (RULE 15). Provided by MessageHandlerBase.</summary>
    private static string ResolveName(string? displayName)
        => ResolveDisplayName(displayName);
}
