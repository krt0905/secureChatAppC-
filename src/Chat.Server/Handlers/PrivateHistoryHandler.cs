using System.Data.Common;
using Chat.Protocol;
using Chat.Server.Core;
using Chat.Server.Core.Auth;
using Microsoft.Extensions.Logging;

namespace Chat.Server.Handlers;

/// <summary>
/// Handles "private.history_get" (M4-T5, P0 MSG-02): an authenticated
/// participant fetches one page of a PRIVATE conversation's history.
///
/// Business rules:
/// - the caller's account id ALWAYS resolves from the authenticated
///   identity, never from a client-supplied field;
/// - server-side authorization: only an ACTIVE member of the
///   conversation may read it; a non-participant (or a caller naming
///   a conversation that does not exist) receives the same generic
///   "not_found" — no enumeration of other users' conversations;
/// - keyset pagination: beforeMessageId=null returns the NEWEST page;
///   otherwise messages with id &lt; beforeMessageId; limit clamped to
///   1..50 (default 50); the page is ordered oldest → newest;
/// - soft-deleted messages are excluded.
///
/// Dispatcher note: one message type per handler (M3-T3 lesson);
/// registered in BOTH DI lists in ServerServiceConfig.
/// </summary>
public class PrivateHistoryHandler : MessageHandlerBase
{
    /// <summary>Default and maximum page size (approved decision:
    /// keyset pagination, default 50).</summary>
    public const int DefaultLimit = 50;

    private readonly IConversationRepository _conversations;
    private readonly IMessageRepository _messages;
    private readonly IAccountRepository _accounts;

    public override string MessageType => MessageTypes.PrivateHistoryGet;

    public PrivateHistoryHandler(
        IConversationRepository conversations,
        IMessageRepository messages,
        IAccountRepository accounts,
        ILogger<PrivateHistoryHandler> logger)
        : base(logger)
    {
        _conversations = conversations;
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
                false, Contracts.PrivateStatus.Unauthorized,
                "Authentication required.", []);
            return;
        }

        if (!TryGetPayload<Contracts.PrivateHistoryRequest>(
                message, out var request,
                nameof(Contracts.PrivateHistoryRequest.ConversationId)))
        {
            SendResult(context, message.RequestId,
                false, Contracts.PrivateStatus.InvalidRequest,
                "ConversationId is required.", []);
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
                "Private history failed resolving caller {Username}.",
                context.AuthenticatedUsername);

            SendResult(context, message.RequestId,
                false, Contracts.PrivateStatus.Unavailable,
                "Could not load the history. Please try again.", []);
            return;
        }

        if (caller is null)
        {
            SendResult(context, message.RequestId,
                false, Contracts.PrivateStatus.Unauthorized,
                "Authentication required.", []);
            return;
        }

        // Server-side authorization: only an active participant may
        // read the conversation. Non-participant and missing
        // conversation share one generic code (no enumeration).
        bool participant;
        PrivateHistoryPage historyPage;

        try
        {
            participant = await _conversations.IsParticipantAsync(
                request.ConversationId, caller.Id, context.CancellationToken);

            if (!participant)
            {
                SendResult(context, message.RequestId,
                    false, Contracts.PrivateStatus.NotFound,
                    "Conversation not found.", []);
                return;
            }

            // Round 7.4: the caller's per-user history deletion
            // boundary. Messages with Id <= the boundary are NEVER
            // returned to this caller (server-side enforcement — the
            // boundary is applied IN the database query). Null = the
            // caller never deleted the history (or a legacy hide row).
            long? hideBoundary = await _conversations.GetHideBoundaryAsync(
                request.ConversationId, caller.Id, context.CancellationToken);

            historyPage = await _messages.GetPrivateHistoryAsync(
                request.ConversationId,
                request.BeforeMessageId,
                request.Limit ?? DefaultLimit,
                afterMessageId: hideBoundary,
                // M7-02: per-message visibility — messages hidden for
                // THIS viewer are excluded in the query; recalled
                // messages come back as the neutral placeholder.
                viewerAccountId: caller.Id,
                cancellationToken: context.CancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbException)
        {
            Logger.LogError(ex,
                "Private history failed for conversation {ConversationId}.",
                request.ConversationId);

            SendResult(context, message.RequestId,
                false, Contracts.PrivateStatus.Unavailable,
                "Could not load the history. Please try again.", []);
            return;
        }

        // M4-T5.1: hasMore comes from the repository's limit+1 probe,
        // so an exactly-full final page is NOT misreported as having
        // more history.
        List<PrivateMessageRow> page = historyPage.Page;
        bool hasMore = historyPage.HasMore;

        // M7-01: ONE batched reaction lookup for the whole page (never
        // per message). A failure degrades to no summaries — history
        // delivery is never blocked by the reaction strip.
        Dictionary<long, ReactionSummary> reactions;

        try
        {
            reactions = await _messages.GetReactionSummariesAsync(
                page.Select(m => m.Id).ToList(), caller.Id,
                context.CancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbException)
        {
            Logger.LogWarning(ex,
                "Could not load reaction summaries for conversation {ConversationId}.",
                request.ConversationId);
            reactions = [];
        }

        var items = page
            .Select(m =>
            {
                reactions.TryGetValue(m.Id, out var summary);

                return new Contracts.PrivateMessageItem(
                    m.Id,
                    m.SenderAccountId,
                    m.SenderUsername,
                    m.Text,
                    m.CreatedAt,
                    m.MessageType,
                    m.SenderDisplayName,
                    summary?.Counts
                        .Select(c => new Contracts.ReactionCountItem(c.Emoji, c.Count))
                        .ToList(),
                    summary?.ViewerEmoji,
                    // M7-02: recalled rows carry no content and no
                    // reaction summary — the client renders the
                    // neutral placeholder.
                    m.Recalled);
            })
            .ToList();

        SendResult(context, message.RequestId,
            true, Contracts.PrivateStatus.Ok,
            "History loaded.", items, hasMore);
    }

    private void SendResult(
        IMessageContext context,
        string requestId,
        bool success,
        string errorCode,
        string messageText,
        IReadOnlyList<Contracts.PrivateMessageItem> messages,
        bool hasMore = false)
    {
        context.TrySend(ChatMessageExtensions.Create(
            MessageTypes.PrivateHistoryResult,
            requestId,
            new Contracts.PrivateHistoryResult(
                success,
                errorCode,
                messageText,
                messages,
                hasMore)));
    }
}
