using System.Data.Common;
using Chat.Protocol;
using Chat.Server.Core;
using Chat.Server.Core.Auth;
using Microsoft.Extensions.Logging;

namespace Chat.Server.Handlers;

/// <summary>
/// Handles "groups.set_role" (M5-T6, P0 GROUP-04): an ACTIVE ADMIN
/// promotes a MEMBER to ADMIN or demotes an ADMIN to MEMBER.
///
/// Business rules (approved decisions, docs/DECISION_OVERRIDES.md):
/// - the caller ALWAYS resolves from the authenticated identity,
///   never from a client-supplied field;
/// - the target must be a live GROUP conversation (type = 'GROUP',
///   deleted_at IS NULL) — one generic group_not_found otherwise;
/// - the caller must be an ACTIVE ADMIN (O2: equal ADMINs may
///   promote/demote each other);
/// - O7: promotion is capped at 3 ACTIVE ADMINs
///   (admin_limit_reached);
/// - O1/O2: demotion (including self-demotion) requires more than 1
///   remaining ACTIVE ADMIN (last_admin);
/// - only the role column changes — joined_at, left_at,
///   history_access_from and last_read_message_id are preserved;
/// - the revocation commits while holding the per-group delivery
///   gate (corrected Approach A, decision O5).
///
/// Dispatcher note: one message type per handler (M3-T3 lesson);
/// registered in BOTH DI lists in ServerServiceConfig.
/// </summary>
public class GroupSetRoleHandler : MessageHandlerBase
{
    private readonly IGroupRepository _groups;
    private readonly IAccountRepository _accounts;
    private readonly GroupEventPublisher _events;

    public override string MessageType => MessageTypes.GroupsSetRole;

    public GroupSetRoleHandler(
        IGroupRepository groups,
        IAccountRepository accounts,
        GroupEventPublisher events,
        ILogger<GroupSetRoleHandler> logger)
        : base(logger)
    {
        _groups = groups;
        _accounts = accounts;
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

        if (!TryGetPayload<Contracts.GroupSetRoleRequest>(
                message, out var request,
                nameof(Contracts.GroupSetRoleRequest.ConversationId),
                nameof(Contracts.GroupSetRoleRequest.TargetUsername),
                nameof(Contracts.GroupSetRoleRequest.NewRole)) ||
            request!.ConversationId <= 0 ||
            string.IsNullOrWhiteSpace(request.TargetUsername) ||
            string.IsNullOrWhiteSpace(request.NewRole))
        {
            SendResult(context, message.RequestId,
                false, Contracts.GroupManagementStatus.InvalidRequest,
                "A conversation id, a target username and a role are required.");
            return;
        }

        // Normalize the role: ADMIN/MEMBER only (case-insensitive on
        // the wire, canonical uppercase in the database).
        string newRole = request.NewRole.Trim().ToUpperInvariant();

        if (newRole != "ADMIN" && newRole != "MEMBER")
        {
            SendResult(context, message.RequestId,
                false, Contracts.GroupManagementStatus.InvalidRole,
                "The requested role is not valid.");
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
                "Group set-role failed resolving caller {Username}.",
                context.AuthenticatedUsername);

            SendResult(context, message.RequestId,
                false, Contracts.GroupManagementStatus.Unavailable,
                "Could not change the role. Please try again.");
            return;
        }

        if (caller is null)
        {
            SendResult(context, message.RequestId,
                false, Contracts.GroupManagementStatus.Unauthorized,
                "Authentication required.");
            return;
        }

        // Resolve the target by username server-side.
        AccountRecord? target;

        try
        {
            target = await _accounts.FindByUsernameAsync(
                request.TargetUsername, context.CancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbException)
        {
            Logger.LogError(ex,
                "Group set-role failed resolving target {TargetUsername}.",
                request.TargetUsername);

            SendResult(context, message.RequestId,
                false, Contracts.GroupManagementStatus.Unavailable,
                "Could not change the role. Please try again.");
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
            outcome = await _groups.SetMemberRoleAsync(
                request.ConversationId, caller.Id, target.Id, newRole,
                context.CancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbException)
        {
            Logger.LogError(ex,
                "Group set-role failed for caller {Username} targeting {TargetUsername} in conversation {ConversationId}.",
                context.AuthenticatedUsername, request.TargetUsername,
                request.ConversationId);

            SendResult(context, message.RequestId,
                false, Contracts.GroupManagementStatus.Unavailable,
                "Could not change the role. Please try again.");
            return;
        }

        GroupLeaveHandler.SendManagementResult(
            context, message.RequestId, outcome,
            "Role updated.",
            "Could not change the role. Please try again.");

        // M6-T3 (O3): notify the ONLINE ACTIVE members (including the
        // retargeted member) after the commit.
        if (outcome == GroupManagementOutcome.Success)
        {
            CreatedGroup? group = await _groups.FindGroupByIdAsync(
                request.ConversationId, context.CancellationToken);

            if (group is not null)
            {
                await _events.PublishAsync(
                    Contracts.GroupEventTypes.RoleChanged,
                    request.ConversationId,
                    group.Name,
                    context.AuthenticatedUsername!,
                    request.TargetUsername.Trim(),
                    newRole,
                    context.CancellationToken);
            }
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
    }}
