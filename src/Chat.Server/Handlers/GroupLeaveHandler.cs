using System.Data.Common;
using Chat.Protocol;
using Chat.Server.Core;
using Chat.Server.Core.Auth;
using Chat.Server.Core.Profiles;
using Microsoft.Extensions.Logging;

namespace Chat.Server.Handlers;

/// <summary>
/// Handles "groups.leave" (M5-T6, P0 GROUP-04): an authenticated
/// ACTIVE member leaves the group (left_at = now).
///
/// Business rules (approved decisions, docs/DECISION_OVERRIDES.md):
/// - the caller ALWAYS resolves from the authenticated identity,
///   never from a client-supplied field;
/// - the target must be a live GROUP conversation (type = 'GROUP',
///   deleted_at IS NULL): PRIVATE, nonexistent and soft-deleted
///   conversations are rejected with one generic group_not_found
///   (no enumeration);
/// - the caller must have an ACTIVE membership (left_at IS NULL) —
///   non-members and former members receive the same generic
///   not_member;
/// - O1/O2: the last ACTIVE ADMIN cannot leave while no other ACTIVE
///   ADMIN remains (last_admin);
/// - the revocation commits while holding the per-group delivery
///   gate (corrected Approach A, decision O5): after the COMMIT no
///   NEW "groups.received" enqueue may target the leaver.
///
/// Dispatcher note: one message type per handler (M3-T3 lesson);
/// registered in BOTH DI lists in ServerServiceConfig.
/// </summary>
public class GroupLeaveHandler : MessageHandlerBase
{
    private readonly IGroupRepository _groups;
    private readonly IAccountRepository _accounts;
    private readonly IUserProfileRepository _profiles;
    private readonly GroupEventPublisher _events;

    public override string MessageType => MessageTypes.GroupsLeave;

    public GroupLeaveHandler(
        IGroupRepository groups,
        IAccountRepository accounts,
        IUserProfileRepository profiles,
        GroupEventPublisher events,
        ILogger<GroupLeaveHandler> logger)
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

        if (!TryGetPayload<Contracts.GroupLeaveRequest>(
                message, out var request,
                nameof(Contracts.GroupLeaveRequest.ConversationId)) ||
            request!.ConversationId <= 0)
        {
            SendResult(context, message.RequestId,
                false, Contracts.GroupManagementStatus.InvalidRequest,
                "A conversation id is required.");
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
                "Group leave failed resolving caller {Username}.",
                context.AuthenticatedUsername);

            SendResult(context, message.RequestId,
                false, Contracts.GroupManagementStatus.Unavailable,
                "Could not leave the group. Please try again.");
            return;
        }

        if (caller is null)
        {
            SendResult(context, message.RequestId,
                false, Contracts.GroupManagementStatus.Unauthorized,
                "Authentication required.");
            return;
        }

        GroupManagementOutcome outcome;

        try
        {
            outcome = await _groups.LeaveGroupAsync(
                request.ConversationId, caller.Id, context.CancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbException)
        {
            Logger.LogError(ex,
                "Group leave failed for user {Username} in conversation {ConversationId}.",
                context.AuthenticatedUsername, request.ConversationId);

            SendResult(context, message.RequestId,
                false, Contracts.GroupManagementStatus.Unavailable,
                "Could not leave the group. Please try again.");
            return;
        }

        SendManagementResult(context, message.RequestId, outcome,
            "You have left the group.",
            "Could not leave the group. Please try again.");

        // M6-T3 (O3): notify the remaining ONLINE ACTIVE members after
        // the commit. The leaver is the actor (excluded); the leaver
        // themselves is no longer an active member, so the gate-read
        // member list can never target them.
        if (outcome == GroupManagementOutcome.Success)
        {
            CreatedGroup? group = await _groups.FindGroupByIdAsync(
                request.ConversationId, context.CancellationToken);

            if (group is not null)
            {
                // RULE 15: the system notification renders display
                // names, never login usernames.
                string actorDisplayName = await ResolveDisplayNameAsync(
                    caller.Id, context.CancellationToken);

                // GROUP SYSTEM NOTIFICATIONS: durable SYSTEM row +
                // groups.received push with the real message id.
                string systemText =
                    $"{ResolveDisplayName(actorDisplayName)} đã rời nhóm";

                await _events.PublishAsync(
                    Contracts.GroupEventTypes.MemberLeft,
                    request.ConversationId,
                    group.Name,
                    context.AuthenticatedUsername!,
                    context.AuthenticatedUsername!,
                    cancellationToken: context.CancellationToken,
                    actorDisplayName: actorDisplayName,
                    targetDisplayName: actorDisplayName,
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

    internal static void SendManagementResult(
        IMessageContext context,
        string requestId,
        GroupManagementOutcome outcome,
        string successMessage,
        string failureMessage)
    {
        (bool success, string errorCode, string messageText) = outcome switch
        {
            GroupManagementOutcome.Success =>
                (true, Contracts.GroupManagementStatus.Ok, successMessage),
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
            GroupManagementOutcome.NotActiveMember =>
                (false, Contracts.GroupManagementStatus.NotActiveMember,
                    "That user is not an active member of this group."),
            GroupManagementOutcome.InvalidRole =>
                (false, Contracts.GroupManagementStatus.InvalidRole,
                    "The requested role is not valid."),
            GroupManagementOutcome.LastAdmin =>
                (false, Contracts.GroupManagementStatus.LastAdmin,
                    "The group must keep at least one active admin."),
            GroupManagementOutcome.AdminLimitReached =>
                (false, Contracts.GroupManagementStatus.AdminLimitReached,
                    "The group already has the maximum number of admins."),
            GroupManagementOutcome.InvalidRequest =>
                (false, Contracts.GroupManagementStatus.InvalidRequest,
                    "Invalid ownership transfer request."),
            GroupManagementOutcome.Failed =>
                (false, Contracts.GroupManagementStatus.Unavailable,
                    failureMessage),
            _ => (false, Contracts.GroupManagementStatus.Unavailable,
                failureMessage)
        };

        context.TrySend(ChatMessageExtensions.Create(
            MessageTypes.GroupsManagementResult,
            requestId,
            new Contracts.GroupManagementResult(
                success, errorCode, messageText)));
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
    }}
