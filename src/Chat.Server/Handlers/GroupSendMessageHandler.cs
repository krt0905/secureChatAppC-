using System.Data.Common;
using Chat.Protocol;
using Chat.Server.Core;
using Chat.Server.Core.Auth;
using Chat.Server.Core.Profiles;
using Microsoft.Extensions.Logging;

namespace Chat.Server.Handlers;

/// <summary>
/// Handles "groups.send" (M5-T4, P0 GROUP-02): an authenticated ACTIVE
/// member of a live GROUP sends a text message into the group.
///
/// Business rules (approved decisions, docs/DECISION_OVERRIDES.md):
/// - only AUTHENTICATED users may send — the sender id ALWAYS
///   resolves from the authenticated identity, never from a
///   client-supplied field;
/// - the target must be a live GROUP conversation (type = 'GROUP',
///   deleted_at IS NULL): PRIVATE, nonexistent and soft-deleted
///   conversations are rejected with one generic group_not_found
///   (no enumeration);
/// - only ACTIVE members (left_at IS NULL) may send — former members
///   and non-members receive the same generic not_member;
/// - text-only messaging: 1..4000 characters (approved decision,
///   same bound as private and global chat);
/// - persistence is idempotent on (sender, operationId) — a retry
///   returns the original message (UX_messages_sender_operation);
///   reusing an operationId for a DIFFERENT message (different text
///   or conversation) is rejected with operation_conflict;
/// - S4 (M5-T6): authorization and persistence are ONE transaction —
///   FOR SHARE lock on the GROUP conversation row, ACTIVE-membership
///   validation, idempotent persist, COMMIT (the authorization
///   linearization point). The membership check is SKIPPED on the
///   WasDuplicate retry path (idempotency of the pre-revocation
///   authorization wins);
/// - save → ACK → forward: the message is persisted BEFORE the
///   sender is ACKed and before any "groups.received" push. An
///   idempotent retry (WasDuplicate) is ACKed but NEVER forwarded
///   again — recipients already got the original push;
/// - delivery is recipient-specific: only ONLINE ACTIVE members
///   except the sender receive the push (no global broadcast);
///   the member-list read and the enqueues run INSIDE the per-group
///   delivery gate (corrected Approach A, decision O5) so a
///   concurrent revocation cannot commit between the member read
///   and the enqueues; offline members recover via authorized group
///   history (M5-T5).
///
/// Dispatcher note: one message type per handler (M3-T3 lesson);
/// registered in BOTH DI lists in ServerServiceConfig.
/// </summary>
public class GroupSendMessageHandler : MessageHandlerBase
{
    /// <summary>Maximum accepted message length (approved decision:
    /// 4000 chars, same bound as private and global chat).</summary>
    public const int MaxTextLength = 4000;

    private readonly IGroupRepository _groups;
    private readonly IMessageRepository _messages;
    private readonly IAccountRepository _accounts;
    private readonly IUserProfileRepository _profiles;
    private readonly SessionManager _sessions;
    private readonly IGroupDeliveryCoordinator _delivery;

    public override string MessageType => MessageTypes.GroupsSend;

    public GroupSendMessageHandler(
        IGroupRepository groups,
        IMessageRepository messages,
        IAccountRepository accounts,
        IUserProfileRepository profiles,
        SessionManager sessions,
        IGroupDeliveryCoordinator delivery,
        ILogger<GroupSendMessageHandler> logger)
        : base(logger)
    {
        _groups = groups;
        _messages = messages;
        _accounts = accounts;
        _profiles = profiles;
        _sessions = sessions;
        _delivery = delivery;
    }

    public override async Task HandleAsync(
        IMessageContext context,
        ChatMessage message)
    {
        if (!context.IsAuthenticated ||
            string.IsNullOrEmpty(context.AuthenticatedUsername))
        {
            SendResult(context, message.RequestId,
                false, Contracts.GroupMessageStatus.Unauthorized,
                "Authentication required.");
            return;
        }

        if (!TryGetPayload<Contracts.GroupSendRequest>(
                message, out var request,
                nameof(Contracts.GroupSendRequest.ConversationId),
                nameof(Contracts.GroupSendRequest.OperationId),
                nameof(Contracts.GroupSendRequest.Text)) ||
            request!.Text is null ||
            request.ConversationId <= 0)
        {
            SendResult(context, message.RequestId,
                false, Contracts.GroupMessageStatus.InvalidRequest,
                "A conversation id, an operationId and text are required.");
            return;
        }

        if (request.OperationId == Guid.Empty)
        {
            SendResult(context, message.RequestId,
                false, Contracts.GroupMessageStatus.InvalidRequest,
                "OperationId must be a non-empty GUID.");
            return;
        }

        string text = request.Text;

        if (string.IsNullOrWhiteSpace(text) || text.Length > MaxTextLength)
        {
            SendResult(context, message.RequestId,
                false, Contracts.GroupMessageStatus.InvalidText,
                $"Message must contain 1 to {MaxTextLength} characters.");
            return;
        }

        // Resolve the sender's account id from the authenticated
        // identity (never from a client-supplied field).
        AccountRecord? sender;
        try
        {
            sender = await _accounts.FindByUsernameAsync(
                context.AuthenticatedUsername!, context.CancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbException)
        {
            Logger.LogError(ex,
                "Group send failed resolving sender {Username}.",
                context.AuthenticatedUsername);

            SendResult(context, message.RequestId,
                false, Contracts.GroupMessageStatus.Unavailable,
                "Could not send the message. Please try again.");
            return;
        }

        if (sender is null)
        {
            SendResult(context, message.RequestId,
                false, Contracts.GroupMessageStatus.Unauthorized,
                "Authentication required.");
            return;
        }

        // S4 (M5-T6, approved decision): authorization and persistence
        // are ONE transaction in the repository — FOR SHARE lock on
        // the GROUP conversation row → idempotency fast path (the
        // membership check is SKIPPED on the duplicate path: a
        // pre-revocation authorized message stays ACKable) → ACTIVE
        // membership validation → persist → COMMIT. COMMIT is the
        // authorization linearization point: a concurrent revocation
        // (FOR UPDATE) blocks until in-flight sends commit, and a
        // committed revocation makes the membership check fail.
        // The previous unlocked FindGroupByIdAsync +
        // GetActiveMemberRoleAsync pre-check is gone — it could race
        // a revocation between check and persist.
        //
        // The group NAME for the push event is resolved separately
        // (unlocked read is fine — names are immutable in P0); it is
        // fetched only on the delivery path, after the ACK.
        GroupSendAuthorization saved;

        try
        {
            saved = await _messages.SaveGroupMessageAsync(
                request.ConversationId,
                sender.Id,
                request.OperationId,
                text,
                context.CancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbException)
        {
            Logger.LogError(ex,
                "Saving group message failed for user {Username} in conversation {ConversationId}.",
                context.AuthenticatedUsername, request.ConversationId);

            SendResult(context, message.RequestId,
                false, Contracts.GroupMessageStatus.Unavailable,
                "Could not save the message. Please try again.");
            return;
        }

        switch (saved.Status)
        {
            case GroupSendAuthorizationStatus.GroupNotFound:
                SendResult(context, message.RequestId,
                    false, Contracts.GroupMessageStatus.GroupNotFound,
                    "Group not found.");
                return;

            case GroupSendAuthorizationStatus.NotMember:
                SendResult(context, message.RequestId,
                    false, Contracts.GroupMessageStatus.NotMember,
                    "Only active group members can send messages.");
                return;

            case GroupSendAuthorizationStatus.SenderNotFound:
            case GroupSendAuthorizationStatus.Failed:
                Logger.LogError(
                    "Group send authorization failed ({Status}) for user {Username} in conversation {ConversationId}.",
                    saved.Status, context.AuthenticatedUsername,
                    request.ConversationId);

                SendResult(context, message.RequestId,
                    false, Contracts.GroupMessageStatus.Unavailable,
                    "Could not save the message. Please try again.");
                return;
        }

        // An operationId identifies exactly one logical operation.
        // A retry that reused it for a DIFFERENT message (different
        // text or conversation) is rejected — never ACKed with the
        // original row's success.
        if (saved.Status == GroupSendAuthorizationStatus.OperationConflict)
        {
            SendResult(context, message.RequestId,
                false, Contracts.GroupMessageStatus.OperationConflict,
                "This operationId was already used for a different message.");
            return;
        }

        SavedPrivateMessage persisted = saved.Message!;

        // ACK the sender with the persisted ids.
        SendResult(context, message.RequestId,
            true, Contracts.GroupMessageStatus.Ok,
            persisted.WasDuplicate ? "Message already delivered." : "Message sent.",
            persisted.Id,
            persisted.ConversationId,
            request.OperationId,
            persisted.CreatedAt);

        // Forward to each ONLINE ACTIVE member except the sender
        // (recipient-specific delivery, never a global broadcast).
        // An idempotent retry (WasDuplicate) must NOT push a second
        // "groups.received" event — members already got the original
        // forward. Offline members recover via authorized history.
        //
        // M5-T6 (corrected Approach A): the member-list read and the
        // enqueue loop run INSIDE the per-group delivery gate, so a
        // concurrent revocation cannot commit between the member
        // read and the enqueues (O5: after the revocation COMMIT, no
        // NEW enqueue targets the revoked member). TrySend only
        // enqueues into a bounded channel — no socket I/O under the
        // gate (lock ordering: DB lock → gate → outbound channel).
        if (!persisted.WasDuplicate)
        {
            try
            {
                // Resolve the group name for the push event (unlocked
                // read — names are immutable in P0). A null result
                // here means the group was soft-deleted between the
                // ACK and delivery; the push is skipped (O5).
                CreatedGroup? group = await _groups.FindGroupByIdAsync(
                    request.ConversationId, context.CancellationToken);

                if (group is null)
                {
                    Logger.LogInformation(
                        "Group message {MessageId} persisted but conversation {ConversationId} was deleted before delivery — no push.",
                        persisted.Id, request.ConversationId);
                    return;
                }

                string groupName = group.Name;

                // Username privacy (P0): resolve the sender's display
                // name for the push event. A missing profile (or a
                // transient read failure) degrades to an empty display
                // name — the client falls back to a neutral label;
                // delivery is never blocked by this lookup.
                string senderDisplayName = "";

                try
                {
                    senderDisplayName =
                        (await _profiles.GetByUserIdAsync(
                            sender.Id, context.CancellationToken))?.DisplayName ?? "";
                }
                catch (Exception ex) when (
                    ex is InvalidOperationException or DbException)
                {
                    Logger.LogWarning(ex,
                        "Could not resolve display name for sender {Username}.",
                        context.AuthenticatedUsername);
                }

                int delivered = await _delivery.WithDeliveryGateAsync(
                    request.ConversationId,
                    async () =>
                    {
                        IReadOnlyList<string> memberUsernames =
                            await _groups.GetActiveMemberUsernamesAsync(
                                request.ConversationId,
                                context.CancellationToken);

                        var push = ChatMessageExtensions.Create(
                            MessageTypes.GroupsReceived,
                            string.Empty,
                            new Contracts.GroupReceivedEvent(
                                persisted.Id,
                                persisted.ConversationId,
                                groupName,
                                sender.Id,
                                context.AuthenticatedUsername!,
                                persisted.Text,
                                persisted.CreatedAt,
                                "TEXT",
                                senderDisplayName));

                        int count = 0;

                        foreach (string username in memberUsernames)
                        {
                            // Skip the sender: the ACK already
                            // updates their UI.
                            if (string.Equals(
                                    username, context.AuthenticatedUsername,
                                    StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }

                            IChatSession? memberSession = _sessions.Get(username);

                            if (memberSession is not null &&
                                memberSession.TrySend(push))
                            {
                                count++;
                            }
                        }

                        return count;
                    },
                    context.CancellationToken);

                Logger.LogInformation(
                    "Saved group message {MessageId} from {Username} in conversation {ConversationId}; pushed to {Delivered} online member(s).",
                    persisted.Id, context.AuthenticatedUsername,
                    request.ConversationId, delivered);
            }
            catch (Exception ex) when (ex is InvalidOperationException or DbException)
            {
                // The message IS persisted and the sender ACKed; a
                // delivery failure must not fail the operation.
                Logger.LogError(ex,
                    "Group message {MessageId} persisted but delivery failed for conversation {ConversationId}.",
                    persisted.Id, request.ConversationId);
            }
        }
        else
        {
            Logger.LogInformation(
                "Idempotent group send retry {MessageId} from {Username} in conversation {ConversationId} — no re-forward.",
                persisted.Id, context.AuthenticatedUsername,
                request.ConversationId);
        }
    }

    private void SendResult(
        IMessageContext context,
        string requestId,
        bool success,
        string errorCode,
        string messageText,
        long messageId = 0,
        long conversationId = 0,
        Guid operationId = default,
        DateTimeOffset createdAt = default)
    {
        context.TrySend(ChatMessageExtensions.Create(
            MessageTypes.GroupsSendResult,
            requestId,
            new Contracts.GroupSendResult(
                success,
                errorCode,
                messageText,
                messageId,
                conversationId,
                operationId,
                createdAt)));
    }
}
