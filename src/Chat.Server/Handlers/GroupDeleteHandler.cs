using System.Data.Common;
using Chat.Protocol;
using Chat.Server.Core;
using Chat.Server.Core.Auth;
using Microsoft.Extensions.Logging;

namespace Chat.Server.Handlers;

/// <summary>
/// Handles "groups.delete" (M5-T6, P0 GROUP-04): an ACTIVE ADMIN
/// soft-deletes the GROUP (deleted_at = now).
///
/// Business rules (approved decisions, docs/DECISION_OVERRIDES.md):
/// - the caller ALWAYS resolves from the authenticated identity,
///   never from a client-supplied field;
/// - the target must be a live GROUP conversation (type = 'GROUP',
///   deleted_at IS NULL) — one generic group_not_found otherwise
///   (an already-deleted group is indistinguishable from a missing
///   one — no enumeration);
/// - O6: any ACTIVE ADMIN may delete (WPF confirmation is a client
///   concern; the server enforces the ADMIN authorization);
/// - O4: pending INVITED/WAITING_APPROVAL join requests become
///   CANCELLED atomically with the delete (reviewer metadata stays
///   NULL per CK_group_join_requests_review); terminal requests
///   (DECLINED/APPROVED/REJECTED) and all message history are
///   preserved;
/// - the delete commits while holding the per-group delivery gate
///   (corrected Approach A, decision O5): after the COMMIT no
///   delivery pass can enqueue to any member of this group.
///
/// Dispatcher note: one message type per handler (M3-T3 lesson);
/// registered in BOTH DI lists in ServerServiceConfig.
/// </summary>
public class GroupDeleteHandler : MessageHandlerBase
{
    private readonly IGroupRepository _groups;
    private readonly IAccountRepository _accounts;
    private readonly GroupEventPublisher _events;

    public override string MessageType => MessageTypes.GroupsDelete;

    public GroupDeleteHandler(
        IGroupRepository groups,
        IAccountRepository accounts,
        GroupEventPublisher events,
        ILogger<GroupDeleteHandler> logger)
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

        if (!TryGetPayload<Contracts.GroupDeleteRequest>(
                message, out var request,
                nameof(Contracts.GroupDeleteRequest.ConversationId)) ||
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
                "Group delete failed resolving caller {Username}.",
                context.AuthenticatedUsername);

            SendResult(context, message.RequestId,
                false, Contracts.GroupManagementStatus.Unavailable,
                "Could not delete the group. Please try again.");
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
            outcome = await _groups.DeleteGroupAsync(
                request.ConversationId, caller.Id, context.CancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbException)
        {
            Logger.LogError(ex,
                "Group delete failed for user {Username} in conversation {ConversationId}.",
                context.AuthenticatedUsername, request.ConversationId);

            SendResult(context, message.RequestId,
                false, Contracts.GroupManagementStatus.Unavailable,
                "Could not delete the group. Please try again.");
            return;
        }

        GroupLeaveHandler.SendManagementResult(
            context, message.RequestId, outcome,
            "Group deleted.",
            "Could not delete the group. Please try again.");

        // M6-T3 (O3): notify the (now former) ONLINE members after the
        // soft-delete commit. The group row is already soft-deleted,
        // so the publisher's live-group check would skip the push;
        // deliver directly through the gate using the member list
        // captured BEFORE the delete (the members were authorized
        // until the commit that ended the group).
        if (outcome == GroupManagementOutcome.Success)
        {
            await _events.PublishGroupDeletedAsync(
                request.ConversationId,
                context.AuthenticatedUsername!,
                context.CancellationToken);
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
