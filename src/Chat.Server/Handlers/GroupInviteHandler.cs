using System.Data.Common;
using Chat.Protocol;
using Chat.Server.Core;
using Chat.Server.Core.Auth;
using Chat.Server.Core.Groups;
using Microsoft.Extensions.Logging;

namespace Chat.Server.Handlers;

/// <summary>
/// Handles "groups.invite" (M5-T2, P0 GROUP-01 workflow): an ACTIVE
/// group member invites another user into an active GROUP.
///
/// Business rules (approved decisions, docs/DECISION_OVERRIDES.md):
/// - only AUTHENTICATED users may invite (BR-01) — the inviter id
///   ALWAYS resolves from the authenticated identity, never from a
///   client-supplied field;
/// - BOTH roles may invite — ADMIN and MEMBER (BR-03); a non-member
///   or former member (left_at != NULL) is rejected (BR-02);
/// - invitations target live GROUP conversations only (BR-04):
///   PRIVATE, nonexistent and soft-deleted conversations are
///   rejected;
/// - a user cannot invite themselves — compared by resolved account
///   ids, so a case-variant of the caller's own username is still
///   rejected (BR-05);
/// - the target is resolved server-side from the username using the
///   existing account normalization (trim + uppercase invariant);
///   client-supplied account ids are never trusted (BR-06);
/// - a user who is already an ACTIVE member cannot be invited
///   (BR-07); a past membership does not block;
/// - only one ACTIVE invitation (INVITED or WAITING_APPROVAL) may
///   exist per (conversation, target) — enforced by the database
///   partial unique index UX_group_join_requests_active, which is
///   the final consistency boundary for concurrent invites (BR-08);
/// - direction is preserved: requested_by = inviter,
///   target_user_id = target (BR-09);
/// - the invitation is stored as INVITED; NO membership row is
///   created (BR-15) and admin approval is M5-T3 (BR-14).
///
/// Dispatcher note: one message type per handler (M3-T3 lesson);
/// registered in BOTH DI lists in ServerServiceConfig.
/// </summary>
public class GroupInviteHandler : MessageHandlerBase
{
    private readonly IGroupInvitationRepository _invitations;
    private readonly IAccountRepository _accounts;

    public override string MessageType => MessageTypes.GroupsInvite;

    public GroupInviteHandler(
        IGroupInvitationRepository invitations,
        IAccountRepository accounts,
        ILogger<GroupInviteHandler> logger)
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

        if (!TryGetPayload<Contracts.GroupInviteRequest>(
                message, out var request,
                nameof(Contracts.GroupInviteRequest.ConversationId),
                nameof(Contracts.GroupInviteRequest.TargetUsername)) ||
            request!.TargetUsername is null ||
            request.ConversationId <= 0)
        {
            SendResult(context, message.RequestId,
                false, Contracts.GroupInvitationStatus.InvalidRequest,
                "A conversation id and a target username are required.", []);
            return;
        }

        string targetUsername = request.TargetUsername.Trim();

        if (targetUsername.Length == 0)
        {
            SendResult(context, message.RequestId,
                false, Contracts.GroupInvitationStatus.InvalidRequest,
                "A target username is required.", []);
            return;
        }

        // Resolve BOTH identities from the database using the
        // existing normalization (trim + uppercase invariant). The
        // inviter comes from the authenticated session; the target
        // from the username — never a client-supplied id (BR-05/06).
        AccountRecord? inviter;
        AccountRecord? target;
        try
        {
            inviter = await _accounts.FindByUsernameAsync(
                context.AuthenticatedUsername!, context.CancellationToken);

            target = await _accounts.FindByUsernameAsync(
                targetUsername, context.CancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbException)
        {
            Logger.LogError(ex,
                "Group invite failed resolving accounts for {Username} -> {Target}.",
                context.AuthenticatedUsername, targetUsername);

            SendResult(context, message.RequestId,
                false, Contracts.GroupInvitationStatus.Unavailable,
                "Could not send the invitation. Please try again.", []);
            return;
        }

        if (inviter is null)
        {
            SendResult(context, message.RequestId,
                false, Contracts.GroupInvitationStatus.Unauthorized,
                "Authentication required.", []);
            return;
        }

        if (target is null)
        {
            SendResult(context, message.RequestId,
                false, Contracts.GroupInvitationStatus.TargetNotFound,
                "User not found.", []);
            return;
        }

        // BR-05: compare resolved ids, not username strings.
        if (target.Id == inviter.Id)
        {
            SendResult(context, message.RequestId,
                false, Contracts.GroupInvitationStatus.SelfInvite,
                "You cannot invite yourself.", []);
            return;
        }

        GroupInviteStatus status;

        try
        {
            status = await _invitations.InviteUserAsync(
                request.ConversationId, inviter.Id, target.Id,
                context.CancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbException)
        {
            Logger.LogError(ex,
                "Group invite by {Username} into conversation {ConversationId} failed.",
                context.AuthenticatedUsername, request.ConversationId);

            SendResult(context, message.RequestId,
                false, Contracts.GroupInvitationStatus.Unavailable,
                "Could not send the invitation. Please try again.", []);
            return;
        }

        switch (status)
        {
            case GroupInviteStatus.Created:
                Logger.LogInformation(
                    "User {Username} invited {Target} into conversation {ConversationId}.",
                    context.AuthenticatedUsername, target.Username,
                    request.ConversationId);

                SendResult(context, message.RequestId,
                    true, Contracts.GroupInvitationStatus.Ok,
                    "Invitation sent.", []);
                break;

            case GroupInviteStatus.GroupNotFound:
                SendResult(context, message.RequestId,
                    false, Contracts.GroupInvitationStatus.GroupNotFound,
                    "Group not found.", []);
                break;

            case GroupInviteStatus.NotMember:
                SendResult(context, message.RequestId,
                    false, Contracts.GroupInvitationStatus.NotMember,
                    "Only active group members can invite.", []);
                break;

            case GroupInviteStatus.TargetNotFound:
                SendResult(context, message.RequestId,
                    false, Contracts.GroupInvitationStatus.TargetNotFound,
                    "User not found.", []);
                break;

            case GroupInviteStatus.SelfInvite:
                SendResult(context, message.RequestId,
                    false, Contracts.GroupInvitationStatus.SelfInvite,
                    "You cannot invite yourself.", []);
                break;

            case GroupInviteStatus.AlreadyMember:
                SendResult(context, message.RequestId,
                    false, Contracts.GroupInvitationStatus.AlreadyMember,
                    "This user is already a member of the group.", []);
                break;

            case GroupInviteStatus.DuplicateInvitation:
            case GroupInviteStatus.Failed:
            default:
                SendResult(context, message.RequestId,
                    false, Contracts.GroupInvitationStatus.DuplicateInvitation,
                    "An invitation is already pending for this user.", []);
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
