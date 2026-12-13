using System.Data.Common;
using Chat.Protocol;
using Chat.Server.Core;
using Chat.Server.Core.Auth;
using Microsoft.Extensions.Logging;

namespace Chat.Server.Handlers;

/// <summary>
/// Handles "private.unread_count_get" (M6-T3, NOTI-04, SDD-017): an
/// authenticated ACTIVE member requests their unread message count
/// for one conversation (PRIVATE or GROUP).
///
/// Business rules:
/// - the caller ALWAYS resolves from the authenticated identity,
///   never from a client-supplied field;
/// - the count covers authorized messages AFTER the caller's read
///   cursor, EXCLUDING the caller's own messages and soft-deleted
///   rows (SDD-017);
/// - for GROUP conversations the ACTIVE membership's
///   history_access_from boundary is applied IN the database query —
///   messages predating the boundary are never counted (matching the
///   authorized history semantics, M5-T3-D02);
/// - a nonexistent/wrong-type/soft-deleted conversation and a
///   non-member/former-member caller share one generic error code
///   (no enumeration of other users' conversations).
///
/// Dispatcher note: one message type per handler (M3-T3 lesson);
/// registered in BOTH DI lists in ServerServiceConfig.
/// </summary>
public class UnreadCountHandler : MessageHandlerBase
{
    private readonly IMessageRepository _messages;
    private readonly IAccountRepository _accounts;

    public override string MessageType => MessageTypes.PrivateUnreadCountGet;

    public UnreadCountHandler(
        IMessageRepository messages,
        IAccountRepository accounts,
        ILogger<UnreadCountHandler> logger)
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

        if (!TryGetPayload<Contracts.UnreadCountRequest>(
                message, out var request,
                nameof(Contracts.UnreadCountRequest.ConversationId)) ||
            request!.ConversationId <= 0)
        {
            SendResult(context, message.RequestId,
                false, Contracts.UnreadStatus.InvalidRequest,
                "A conversation id is required.", null);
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
                "Unread count failed resolving caller {Username}.",
                context.AuthenticatedUsername);

            SendResult(context, message.RequestId,
                false, Contracts.UnreadStatus.Unavailable,
                "Could not load the unread count. Please try again.", null);
            return;
        }

        if (caller is null)
        {
            SendResult(context, message.RequestId,
                false, Contracts.UnreadStatus.Unauthorized,
                "Authentication required.", null);
            return;
        }

        long? unread;

        try
        {
            unread = await _messages.GetUnreadCountAsync(
                request.ConversationId, caller.Id, context.CancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbException)
        {
            Logger.LogError(ex,
                "Unread count failed for caller {Username} in conversation {ConversationId}.",
                context.AuthenticatedUsername, request.ConversationId);

            SendResult(context, message.RequestId,
                false, Contracts.UnreadStatus.Unavailable,
                "Could not load the unread count. Please try again.", null);
            return;
        }

        if (unread is null)
        {
            // No ACTIVE membership (or the conversation is not
            // readable by the caller) — one generic code, no
            // enumeration.
            SendResult(context, message.RequestId,
                false, Contracts.UnreadStatus.NotMember,
                "Only active members can read this conversation.", null);
            return;
        }

        SendResult(context, message.RequestId,
            true, Contracts.UnreadStatus.Ok,
            "Unread count loaded.", unread);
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
