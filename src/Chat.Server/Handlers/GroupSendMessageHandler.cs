using System.Data.Common;
using Chat.Protocol;
using Chat.Server.Core;
using Chat.Server.Core.Auth;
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
/// - save → ACK → forward: the message is persisted BEFORE the
///   sender is ACKed and before any "groups.received" push. An
///   idempotent retry (WasDuplicate) is ACKed but NEVER forwarded
///   again — recipients already got the original push;
/// - delivery is recipient-specific: only ONLINE ACTIVE members
///   except the sender receive the push (no global broadcast);
///   offline members recover via authorized group history (M5-T5).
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
    private readonly SessionManager _sessions;

    public override string MessageType => MessageTypes.GroupsSend;

    public GroupSendMessageHandler(
        IGroupRepository groups,
        IMessageRepository messages,
        IAccountRepository accounts,
        SessionManager sessions,
        ILogger<GroupSendMessageHandler> logger)
        : base(logger)
    {
        _groups = groups;
        _messages = messages;
        _accounts = accounts;
        _sessions = sessions;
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

        // The target must be a live GROUP conversation (not PRIVATE,
        // not soft-deleted) AND the sender an ACTIVE member. One
        // generic code per failure class, no enumeration.
        CreatedGroup? group;
        string? memberRole;

        try
        {
            group = await _groups.FindGroupByIdAsync(
                request.ConversationId, context.CancellationToken);

            memberRole = group is null
                ? null
                : await _groups.GetActiveMemberRoleAsync(
                    request.ConversationId, sender.Id,
                    context.CancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbException)
        {
            Logger.LogError(ex,
                "Group send failed checking conversation {ConversationId}.",
                request.ConversationId);

            SendResult(context, message.RequestId,
                false, Contracts.GroupMessageStatus.Unavailable,
                "Could not send the message. Please try again.");
            return;
        }

        if (group is null)
        {
            SendResult(context, message.RequestId,
                false, Contracts.GroupMessageStatus.GroupNotFound,
                "Group not found.");
            return;
        }

        if (memberRole is null)
        {
            SendResult(context, message.RequestId,
                false, Contracts.GroupMessageStatus.NotMember,
                "Only active group members can send messages.");
            return;
        }

        // Persist FIRST (save → ACK → forward). Idempotent on
        // (sender, operationId): a retry returns the original row.
        SavedPrivateMessage? saved;

        try
        {
            saved = await _messages.SavePrivateAsync(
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

        if (saved is null)
        {
            SendResult(context, message.RequestId,
                false, Contracts.GroupMessageStatus.Unauthorized,
                "Authentication required.");
            return;
        }

        // An operationId identifies exactly one logical operation.
        // A retry that reused it for a DIFFERENT message (different
        // text or conversation) is rejected — never ACKed with the
        // original row's success.
        if (saved.IsConflict)
        {
            SendResult(context, message.RequestId,
                false, Contracts.GroupMessageStatus.OperationConflict,
                "This operationId was already used for a different message.");
            return;
        }

        // ACK the sender with the persisted ids.
        SendResult(context, message.RequestId,
            true, Contracts.GroupMessageStatus.Ok,
            saved.WasDuplicate ? "Message already delivered." : "Message sent.",
            saved.Id,
            saved.ConversationId,
            request.OperationId,
            saved.CreatedAt);

        // Forward to each ONLINE ACTIVE member except the sender
        // (recipient-specific delivery, never a global broadcast).
        // An idempotent retry (WasDuplicate) must NOT push a second
        // "groups.received" event — members already got the original
        // forward. Offline members recover via authorized history.
        if (!saved.WasDuplicate)
        {
            IReadOnlyList<string> memberUsernames;

            try
            {
                memberUsernames = await _groups.GetActiveMemberUsernamesAsync(
                    request.ConversationId, context.CancellationToken);
            }
            catch (Exception ex) when (ex is InvalidOperationException or DbException)
            {
                // The message IS persisted and the sender ACKed; a
                // delivery-list failure must not fail the operation.
                Logger.LogError(ex,
                    "Group message {MessageId} persisted but member resolution failed for conversation {ConversationId}.",
                    saved.Id, request.ConversationId);
                return;
            }

            var push = ChatMessageExtensions.Create(
                MessageTypes.GroupsReceived,
                string.Empty,
                new Contracts.GroupReceivedEvent(
                    saved.Id,
                    saved.ConversationId,
                    group.Name,
                    sender.Id,
                    context.AuthenticatedUsername!,
                    saved.Text,
                    saved.CreatedAt));

            int delivered = 0;

            foreach (string username in memberUsernames)
            {
                // Skip the sender: the ACK already updates their UI.
                if (string.Equals(
                        username, context.AuthenticatedUsername,
                        StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                IChatSession? memberSession = _sessions.Get(username);

                if (memberSession is not null && memberSession.TrySend(push))
                {
                    delivered++;
                }
            }

            Logger.LogInformation(
                "Saved group message {MessageId} from {Username} in conversation {ConversationId}; pushed to {Delivered} online member(s).",
                saved.Id, context.AuthenticatedUsername,
                request.ConversationId, delivered);
        }
        else
        {
            Logger.LogInformation(
                "Idempotent group send retry {MessageId} from {Username} in conversation {ConversationId} — no re-forward.",
                saved.Id, context.AuthenticatedUsername,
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
