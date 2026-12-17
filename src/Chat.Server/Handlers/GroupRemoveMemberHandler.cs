using System.Data.Common;
using Chat.Protocol;
using Chat.Server.Core;
using Chat.Server.Core.Auth;
using Chat.Server.Core.Profiles;
using Microsoft.Extensions.Logging;

namespace Chat.Server.Handlers;

/// <summary>
/// Handles "groups.remove_member" (M5-T6, P0 GROUP-04): an ACTIVE
/// ADMIN removes another ACTIVE member by username (left_at = now).
///
/// Business rules (approved decisions, docs/DECISION_OVERRIDES.md):
/// - the caller ALWAYS resolves from the authenticated identity,
///   never from a client-supplied field;
/// - the target must be a live GROUP conversation (type = 'GROUP',
///   deleted_at IS NULL) — one generic group_not_found otherwise;
/// - the caller must be an ACTIVE ADMIN (not_admin for ACTIVE
///   MEMBERs, not_member for non-members/former members);
/// - O2: equal ADMINs may remove each other; the last ACTIVE ADMIN
///   is protected (last_admin);
/// - self-removal is NOT this message — it is groups.leave (O1);
/// - the target resolves by username server-side; an unknown
///   username is target_not_found;
/// - the revocation commits while holding the per-group delivery
///   gate (corrected Approach A, decision O5).
///
/// Dispatcher note: one message type per handler (M3-T3 lesson);
/// registered in BOTH DI lists in ServerServiceConfig.
/// </summary>
public class GroupRemoveMemberHandler : MessageHandlerBase
{
    private readonly IGroupRepository _groups;
    private readonly IAccountRepository _accounts;
    private readonly IUserProfileRepository _profiles;
    private readonly GroupEventPublisher _events;

    public override string MessageType => MessageTypes.GroupsRemoveMember;

    public GroupRemoveMemberHandler(
        IGroupRepository groups,
        IAccountRepository accounts,
        IUserProfileRepository profiles,
        GroupEventPublisher events,
        ILogger<GroupRemoveMemberHandler> logger)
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

        if (!TryGetPayload<Contracts.GroupRemoveMemberRequest>(
                message, out var request,
                nameof(Contracts.GroupRemoveMemberRequest.ConversationId),
                nameof(Contracts.GroupRemoveMemberRequest.TargetUsername)) ||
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
                "Group remove failed resolving caller {Username}.",
                context.AuthenticatedUsername);

            SendResult(context, message.RequestId,
                false, Contracts.GroupManagementStatus.Unavailable,
                "Could not remove the member. Please try again.");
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
                "Group remove failed resolving target {TargetUsername}.",
                request.TargetUsername);

            SendResult(context, message.RequestId,
                false, Contracts.GroupManagementStatus.Unavailable,
                "Could not remove the member. Please try again.");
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
            outcome = await _groups.RemoveMemberAsync(
                request.ConversationId, caller.Id, target.Id,
                context.CancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbException)
        {
            Logger.LogError(ex,
                "Group remove failed for caller {Username} targeting {TargetUsername} in conversation {ConversationId}.",
                context.AuthenticatedUsername, request.TargetUsername,
                request.ConversationId);

            SendResult(context, message.RequestId,
                false, Contracts.GroupManagementStatus.Unavailable,
                "Could not remove the member. Please try again.");
            return;
        }

        GroupLeaveHandler.SendManagementResult(
            context, message.RequestId, outcome,
            "Member removed.",
            "Could not remove the member. Please try again.");

        // M6-T3 (O3): notify the remaining ONLINE ACTIVE members after
        // the commit. The removed member is NEVER notified — the
        // member list is read inside the delivery gate AFTER the
        // revocation commit, so they are already excluded (O5).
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
                string targetDisplayName = await ResolveDisplayNameAsync(
                    target.Id, context.CancellationToken);

                // GROUP SYSTEM NOTIFICATIONS: durable SYSTEM row +
                // groups.received push with the real message id.
                string systemText =
                    $"{ResolveDisplayName(actorDisplayName)} đã xóa {ResolveDisplayName(targetDisplayName)} khỏi nhóm";

                await _events.PublishAsync(
                    Contracts.GroupEventTypes.MemberRemoved,
                    request.ConversationId,
                    group.Name,
                    context.AuthenticatedUsername!,
                    request.TargetUsername.Trim(),
                    cancellationToken: context.CancellationToken,
                    actorDisplayName: actorDisplayName,
                    targetDisplayName: targetDisplayName,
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
    }}
