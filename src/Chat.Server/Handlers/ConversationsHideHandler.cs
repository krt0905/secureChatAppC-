using System.Data.Common;
using Chat.Protocol;
using Chat.Server.Core;
using Chat.Server.Core.Auth;
using Microsoft.Extensions.Logging;

namespace Chat.Server.Handlers;

/// <summary>
/// Handles "conversations.hide" (Round 3 UI): an authenticated user
/// hides ONE conversation from their OWN sidebar.
///
/// Business rules:
/// - the caller's account id ALWAYS resolves from the authenticated
///   identity, never from a client-supplied field;
/// - the hide is PER-USER: the conversation row, its members, its
///   message history and its attachments are never touched, and
///   other participants are completely unaffected;
/// - the caller must be an ACTIVE member of a live conversation —
///   hiding a conversation you are not part of returns NotFound and
///   never creates a hide row;
/// - idempotent: hiding an already-hidden conversation refreshes the
///   hidden_at timestamp and still reports success;
/// - the conversation reappears in the caller's list when a NEW
///   message arrives (hidden_at &lt; newest message created_at).
///
/// Dispatcher note: one message type per handler (M3-T3 lesson);
/// registered in BOTH DI lists in ServerServiceConfig.
/// </summary>
public class ConversationsHideHandler : MessageHandlerBase
{
    private readonly IConversationRepository _conversations;
    private readonly IAccountRepository _accounts;

    public override string MessageType => MessageTypes.ConversationsHide;

    public ConversationsHideHandler(
        IConversationRepository conversations,
        IAccountRepository accounts,
        ILogger<ConversationsHideHandler> logger)
        : base(logger)
    {
        _conversations = conversations;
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
                false, Contracts.ConversationHideStatus.Unauthorized,
                "Authentication required.");
            return;
        }

        Contracts.ConversationsHideRequest? request;
        try
        {
            request = message.GetPayload<Contracts.ConversationsHideRequest>();
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex,
                "Malformed conversations.hide payload from {Username}.",
                context.AuthenticatedUsername);

            SendResult(context, message.RequestId,
                false, Contracts.ConversationHideStatus.InvalidRequest,
                "Invalid request payload.");
            return;
        }

        if (request is null || request.ConversationId <= 0)
        {
            SendResult(context, message.RequestId,
                false, Contracts.ConversationHideStatus.InvalidRequest,
                "A valid conversation id is required.");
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
                "Conversation hide failed resolving caller {Username}.",
                context.AuthenticatedUsername);

            SendResult(context, message.RequestId,
                false, Contracts.ConversationHideStatus.Unavailable,
                "Could not hide the conversation. Please try again.");
            return;
        }

        if (caller is null)
        {
            SendResult(context, message.RequestId,
                false, Contracts.ConversationHideStatus.Unauthorized,
                "Authentication required.");
            return;
        }

        bool hidden;

        try
        {
            hidden = await _conversations.HideConversationAsync(
                request.ConversationId, caller.Id, context.CancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbException)
        {
            Logger.LogError(ex,
                "Conversation hide failed for {Username} (conversation {ConversationId}).",
                context.AuthenticatedUsername, request.ConversationId);

            SendResult(context, message.RequestId,
                false, Contracts.ConversationHideStatus.Unavailable,
                "Could not hide the conversation. Please try again.");
            return;
        }

        if (!hidden)
        {
            // Not a member / conversation gone: nothing was persisted.
            SendResult(context, message.RequestId,
                false, Contracts.ConversationHideStatus.NotFound,
                "Conversation not found.");
            return;
        }

        Logger.LogInformation(
            "User {Username} hid conversation {ConversationId}.",
            context.AuthenticatedUsername, request.ConversationId);

        SendResult(context, message.RequestId,
            true, Contracts.ConversationHideStatus.Ok,
            "Conversation hidden.");
    }

    private void SendResult(
        IMessageContext context,
        string requestId,
        bool success,
        string errorCode,
        string messageText)
    {
        context.TrySend(ChatMessageExtensions.Create(
            MessageTypes.ConversationsHideResult,
            requestId,
            new Contracts.ConversationsHideResult(
                success, errorCode, messageText)));
    }
}
