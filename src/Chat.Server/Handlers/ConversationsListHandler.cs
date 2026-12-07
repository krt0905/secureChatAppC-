using System.Data.Common;
using Chat.Protocol;
using Chat.Server.Core;
using Chat.Server.Core.Auth;
using Microsoft.Extensions.Logging;

namespace Chat.Server.Handlers;

/// <summary>
/// Handles "conversations.list" (M4-T6, P0 MSG-03): an authenticated
/// user lists their own PRIVATE conversations.
///
/// Business rules:
/// - the caller's account id ALWAYS resolves from the authenticated
///   identity, never from a client-supplied field — the request
///   payload is empty and there is no way to address another user's
///   conversation list;
/// - only conversations where the caller is an ACTIVE participant are
///   returned; other users' conversations are never exposed;
/// - each row carries the OTHER participant's public data (username,
///   display name, avatar reference), the last message preview and
///   the last activity timestamp; conversations without messages
///   still appear (preview/timestamp null);
/// - ordering is by most recent activity, newest first;
/// - blocking does NOT remove conversations from the list (M4-T6
///   rule 9) — only new sends are rejected by the bidirectional
///   block policy;
/// - existing message history is untouched (read-only query).
///
/// Dispatcher note: one message type per handler (M3-T3 lesson);
/// registered in BOTH DI lists in ServerServiceConfig.
/// </summary>
public class ConversationsListHandler : MessageHandlerBase
{
    private readonly IConversationRepository _conversations;
    private readonly IAccountRepository _accounts;

    public override string MessageType => MessageTypes.ConversationsList;

    public ConversationsListHandler(
        IConversationRepository conversations,
        IAccountRepository accounts,
        ILogger<ConversationsListHandler> logger)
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
                false, Contracts.PrivateStatus.Unauthorized,
                "Authentication required.", []);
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
                "Conversation list failed resolving caller {Username}.",
                context.AuthenticatedUsername);

            SendResult(context, message.RequestId,
                false, Contracts.PrivateStatus.Unavailable,
                "Could not load the conversation list. Please try again.", []);
            return;
        }

        if (caller is null)
        {
            SendResult(context, message.RequestId,
                false, Contracts.PrivateStatus.Unauthorized,
                "Authentication required.", []);
            return;
        }

        IReadOnlyList<ConversationSummary> conversations;

        try
        {
            conversations = await _conversations.ListPrivateConversationsAsync(
                caller.Id, context.CancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbException)
        {
            Logger.LogError(ex,
                "Conversation list failed for {Username}.",
                context.AuthenticatedUsername);

            SendResult(context, message.RequestId,
                false, Contracts.PrivateStatus.Unavailable,
                "Could not load the conversation list. Please try again.", []);
            return;
        }

        var items = conversations
            .Select(c => new Contracts.ConversationListItem(
                c.ConversationId,
                c.OtherUsername,
                c.OtherDisplayName,
                c.AvatarPath,
                c.LastMessagePreview,
                c.LastMessageAtUtc))
            .ToList();

        Logger.LogInformation(
            "User {Username} listed {Count} conversation(s).",
            context.AuthenticatedUsername, items.Count);

        SendResult(context, message.RequestId,
            true, Contracts.PrivateStatus.Ok,
            items.Count == 0
                ? "You have no conversations yet."
                : $"You have {items.Count} conversation(s).",
            items);
    }

    private void SendResult(
        IMessageContext context,
        string requestId,
        bool success,
        string errorCode,
        string messageText,
        List<Contracts.ConversationListItem> conversations)
    {
        context.TrySend(ChatMessageExtensions.Create(
            MessageTypes.ConversationsListResult,
            requestId,
            new Contracts.ConversationsListResult(
                success, errorCode, messageText, conversations)));
    }
}
