using System.Data.Common;
using Chat.Protocol;
using Chat.Server.Core;
using Chat.Server.Core.Auth;
using Chat.Server.Core.Profiles;
using Microsoft.Extensions.Logging;

namespace Chat.Server.Handlers;

/// <summary>
/// Handles "groups.ban" (approved ban decision): an ACTIVE ADMIN bans
/// a user from one live GROUP by username (optional reason, max 500
/// chars after trimming).
///
/// Business rules (approved decisions, docs/DECISION_OVERRIDES.md):
/// - the caller ALWAYS resolves from the authenticated identity,
///   never from a client-supplied field;
/// - the target must be a live GROUP conversation (type = 'GROUP',
///   deleted_at IS NULL) — one generic group_not_found otherwise;
/// - the caller must be an ACTIVE ADMIN (not_admin for ACTIVE
///   MEMBERs, not_member for non-members/former members);
/// - self-ban is rejected (invalid_request) — leave the group
///   instead (O1);
/// - another ACTIVE ADMIN cannot be banned (admin_ban_not_allowed) —
///   the single-ADMIN ownership model must keep the group
///   administrable;
/// - an already-ACTIVE ban is rejected (already_banned);
/// - the ban INSERT and the target's membership end (left_at = now)
///   are written in ONE transaction under the per-group delivery
///   gate (O5) — a banned user is never left as an ACTIVE member;
/// - a banned user cannot be re-added or re-join while the ban is
///   active (enforced in the add-member / invitation-approval /
///   join-request paths via IsBannedAsync).
///
/// Dispatcher note: one message type per handler (M3-T3 lesson);
/// registered in BOTH DI lists in ServerServiceConfig.
/// </summary>
public class GroupBanHandler : MessageHandlerBase
{
    private readonly IGroupRepository _groups;
    private readonly IAccountRepository _accounts;
    private readonly IUserProfileRepository _profiles;
    private readonly GroupEventPublisher _events;

    public override string MessageType => MessageTypes.GroupsBan;

    public GroupBanHandler(
        IGroupRepository groups,
        IAccountRepository accounts,
        IUserProfileRepository profiles,
        GroupEventPublisher events,
        ILogger<GroupBanHandler> logger)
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

        if (!TryGetPayload<Contracts.GroupsBanRequest>(
                message, out var request,
                nameof(Contracts.GroupsBanRequest.ConversationId),
                nameof(Contracts.GroupsBanRequest.TargetUsername)) ||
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
                "Group ban failed resolving caller {Username}.",
                context.AuthenticatedUsername);

            SendResult(context, message.RequestId,
                false, Contracts.GroupManagementStatus.Unavailable,
                "Could not ban the user. Please try again.");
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
                "Group ban failed resolving target {TargetUsername}.",
                request.TargetUsername);

            SendResult(context, message.RequestId,
                false, Contracts.GroupManagementStatus.Unavailable,
                "Could not ban the user. Please try again.");
            return;
        }

        if (target is null)
        {
            SendResult(context, message.RequestId,
                false, Contracts.GroupManagementStatus.TargetNotFound,
                "That user does not exist.");
            return;
        }

        if (target.Id == caller.Id)
        {
            SendResult(context, message.RequestId,
                false, Contracts.GroupManagementStatus.InvalidRequest,
                "You cannot ban yourself. Leave the group instead.");
            return;
        }

        GroupManagementOutcome outcome;

        try
        {
            outcome = await _groups.BanMemberAsync(
                request.ConversationId, caller.Id, target.Id,
                request.Reason, context.CancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbException)
        {
            Logger.LogError(ex,
                "Group ban failed for caller {Username} targeting {TargetUsername} in conversation {ConversationId}.",
                context.AuthenticatedUsername, request.TargetUsername,
                request.ConversationId);

            SendResult(context, message.RequestId,
                false, Contracts.GroupManagementStatus.Unavailable,
                "Could not ban the user. Please try again.");
            return;
        }

        SendOutcomeResult(context, message.RequestId, outcome,
            "User banned from the group.",
            "Could not ban the user. Please try again.");

        // O3/O5: notify the remaining ONLINE ACTIVE members after the
        // commit. The banned member is NEVER notified — the member
        // list is read inside the delivery gate AFTER the revocation
        // commit, so they are already excluded (O5).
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
                    $"{ResolveDisplayName(actorDisplayName)} đã chặn {ResolveDisplayName(targetDisplayName)} khỏi nhóm";

                await _events.PublishAsync(
                    Contracts.GroupEventTypes.MemberBanned,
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

    internal void SendOutcomeResult(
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
                (false, Contracts.GroupManagementStatus.InvalidRequest,
                    "Invalid ban request."),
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

    private string ResolveDisplayName(string displayName) =>
        string.IsNullOrWhiteSpace(displayName) ? "Người dùng" : displayName;
}
