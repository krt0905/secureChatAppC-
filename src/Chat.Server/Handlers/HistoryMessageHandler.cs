using System.Text.Json;
using Chat.Protocol;
using Chat.Server.Core;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Chat.Server.Handlers;

/// <summary>
/// Handles "history.get". Preserves the exact behavior of the legacy
/// inline dispatch in server.cs:
/// - requires authentication
/// - default limit 50, clamped to max 50, must be a positive integer
/// - optional beforeId must be a positive integer
/// - keyset pagination with the repository's limit+1 hasMore probe
///   (M4-T5.2): an exactly-full final page reports hasMore=false
/// - DB failure sends a generic error without leaking details
/// </summary>
public sealed class HistoryMessageHandler : MessageHandlerBase
{
    private const int DefaultLimit = 50;
    private const int MaxLimit = 50;

    private readonly IMessageRepository _messages;

    public override string MessageType => MessageTypes.HistoryGet;

    public HistoryMessageHandler(
        IMessageRepository messages,
        ILogger<HistoryMessageHandler> logger)
        : base(logger)
    {
        _messages = messages;
    }

    public override async Task HandleAsync(IMessageContext context, ChatMessage message)
    {
        if (!context.IsAuthenticated)
        {
            SendError(context, message.RequestId, "Authentication required.");
            return;
        }

        int limit = DefaultLimit;

        if (message.Payload.TryGetProperty("limit", out JsonElement limitElement))
        {
            if (limitElement.ValueKind != JsonValueKind.Number ||
                !limitElement.TryGetInt32(out limit) ||
                limit < 1)
            {
                SendError(
                    context, message.RequestId,
                    "Limit must be a positive integer.");
                return;
            }
        }

        limit = Math.Min(limit, MaxLimit);

        long? beforeId = null;

        if (message.Payload.TryGetProperty("beforeId", out JsonElement beforeElement) &&
            beforeElement.ValueKind != JsonValueKind.Null)
        {
            if (beforeElement.ValueKind != JsonValueKind.Number ||
                !beforeElement.TryGetInt64(out long parsedBeforeId) ||
                parsedBeforeId <= 0)
            {
                SendError(
                    context, message.RequestId,
                    "beforeId must be a positive integer.");
                return;
            }

            beforeId = parsedBeforeId;
        }

        GlobalHistoryPage historyPage;

        try
        {
            historyPage = await _messages.GetHistoryAsync(
                beforeId, limit, context.CancellationToken);
        }
        catch (NpgsqlException ex)
        {
            Logger.LogError(ex, "Loading chat history failed.");

            SendError(
                context, message.RequestId,
                "Could not load chat history. Please try again.");
            return;
        }

        // M4-T5.2: hasMore comes from the repository's limit+1 probe —
        // an exactly-full final page must NOT report hasMore=true.
        bool hasMore = historyPage.HasMore;

        var payload = new
        {
            messages = historyPage.Page.Select(item => new
            {
                messageId = item.Id,
                sender = item.Sender,
                text = item.Text,
                sentAtUtc = item.CreatedAt
            }).ToArray(),
            hasMore
        };

        if (!context.TrySend(ChatMessageExtensions.Create(
                MessageTypes.HistoryResult, message.RequestId, payload)))
        {
            Logger.LogWarning("Could not queue history response.");
        }
    }
}
