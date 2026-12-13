using System.Data.Common;
using Chat.Protocol;
using Chat.Server.Core;
using Chat.Server.Core.Auth;
using Microsoft.Extensions.Logging;

namespace Chat.Server.Handlers;

/// <summary>
/// Handles "private.mark_read" (M6-T3, NOTI-04, SDD-017): an
/// authenticated ACTIVE member advances their read cursor for one
/// conversation (PRIVATE or GROUP).
///
/// Business rules:
/// - the caller ALWAYS resolves from the authenticated identity,
///   never from a client-supplied field;
/// - the cursor advances MONOTONICALLY: the stored
///   last_read_message_id never regresses (the monotonic condition is
///   evaluated atomically in the repository's UPDATE, so concurrent
///   mark-read requests serialize safely — the highest id wins);
/// - only ACTIVE members may advance a cursor: a client can never
///   mark a conversation read that it does not actively belong to
///   (non-members and former members receive not_member);
/// - a nonexistent/wrong-type/soft-deleted conversation receives one
///   generic conversation_not_found (no enumeration);
/// - the ACK carries no unread value (the client re-queries with
///   private.unread_count_get when it needs one).
///
/// Dispatcher note: one message type per handler (M3-T3 lesson);
/// registered in BOTH DI lists in ServerServiceConfig.
/// </summary>
public class MarkReadHandler : MessageHandlerBase
{
    private readonly IMessageRepository _messages;
    private readonly IAccountRepository _accounts;

    public override string MessageType => MessageTypes.PrivateMarkRead;

    public MarkReadHandler(
        IMessageRepository messages,
        IAccountRepository accounts,
        ILogger<MarkReadHandler> logger)
        : base(logger)
    {
        _messages = messages;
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
                false, Contracts.UnreadStatus.Unauthorized,
                "Authentication required.", null);
            return;
        }

        if (!TryGetPayload<Contracts.MarkReadRequest>(
                message, out var request,
                nameof(Contracts.MarkReadRequest.ConversationId),
                nameof(Contracts.MarkReadRequest.MessageId)) ||
            request!.ConversationId <= 0 ||
            request.MessageId <= 0)
        {
            SendResult(context, message.RequestId,
                false, Contracts.UnreadStatus.InvalidRequest,
                "A conversation id and a message id are required.", null);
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
                "Mark-read failed resolving caller {Username}.",
                context.AuthenticatedUsername);

            SendResult(context, message.RequestId,
                false, Contracts.UnreadStatus.Unavailable,
                "Could not mark the conversation read. Please try again.", null);
            return;
        }

        if (caller is null)
        {
            SendResult(context, message.RequestId,
                false, Contracts.UnreadStatus.Unauthorized,
                "Authentication required.", null);
            return;
        }

        MarkReadStatus status;

        try
        {
            status = await _messages.MarkConversationReadAsync(
                request.ConversationId, caller.Id, request.MessageId,
                context.CancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbException)
        {
            Logger.LogError(ex,
                "Mark-read failed for caller {Username} in conversation {ConversationId}.",
                context.AuthenticatedUsername, request.ConversationId);

            SendResult(context, message.RequestId,
                false, Contracts.UnreadStatus.Unavailable,
                "Could not mark the conversation read. Please try again.", null);
            return;
        }

        switch (status)
        {
            case MarkReadStatus.ConversationNotFound:
                SendResult(context, message.RequestId,
                    false, Contracts.UnreadStatus.ConversationNotFound,
                    "Conversation not found.", null);
                return;

            case MarkReadStatus.NotMember:
                SendResult(context, message.RequestId,
                    false, Contracts.UnreadStatus.NotMember,
                    "Only active members can mark a conversation read.", null);
                return;

            case MarkReadStatus.Failed:
                SendResult(context, message.RequestId,
                    false, Contracts.UnreadStatus.Unavailable,
                    "Could not mark the conversation read. Please try again.", null);
                return;
        }

        SendResult(context, message.RequestId,
            true, Contracts.UnreadStatus.Ok,
            "Read cursor updated.", null);
    }

    private void SendResult(
        IMessageContext context,
        string requestId,
        bool success,
        string errorCode,
        string messageText,
        long? unreadCount)
    {
        context.TrySend(ChatMessageExtensions.Create(
            MessageTypes.PrivateUnreadCountResult,
            requestId,
            new Contracts.UnreadCountResult(
                success, errorCode, messageText, unreadCount)));
    }
}
