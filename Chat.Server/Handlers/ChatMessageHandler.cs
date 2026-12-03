using Chat.Protocol;
using Chat.Server.Core;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Chat.Server.Handlers;

/// <summary>
/// Handles "chat.send". Preserves the exact behavior of the legacy
/// inline dispatch in server.cs:
/// - requires authentication (checked by the connection loop before dispatch)
/// - validates text: required, 1..4000 chars after trimming check
/// - save to PostgreSQL first, then broadcast (save-then-forward)
/// - DB failure sends a generic error without leaking details
/// </summary>
public sealed class ChatMessageHandler : MessageHandlerBase
{
    private readonly IMessageRepository _messages;
    private readonly ChatHub _hub;

    public override string MessageType => MessageTypes.ChatSend;

    public ChatMessageHandler(
        IMessageRepository messages,
        ChatHub hub,
        ILogger<ChatMessageHandler> logger)
        : base(logger)
    {
        _messages = messages;
        _hub = hub;
    }

    public override async Task HandleAsync(IMessageContext context, ChatMessage message)
    {
        if (!context.IsAuthenticated)
        {
            SendError(context, message.RequestId, "Authentication required.");
            return;
        }

        if (!TryGetPayload<Contracts.ChatSend>(
                message, out var request, nameof(Contracts.ChatSend.Text)) ||
            request!.Text is null)
        {
            SendError(context, message.RequestId, "Text is required.");
            return;
        }

        string text = request.Text;

        if (string.IsNullOrWhiteSpace(text) || text.Length > 4000)
        {
            SendError(
                context, message.RequestId,
                "Message must contain 1 to 4000 characters.");
            return;
        }

        string sender = context.AuthenticatedUsername!;

        SavedMessage? savedMessage;

        try
        {
            savedMessage = await _messages.SaveAsync(
                sender, text, context.CancellationToken);
        }
        catch (NpgsqlException ex)
        {
            // Không ghi nội dung tin nhắn hoặc thông tin bí mật vào log.
            Logger.LogError(ex,
                "Saving chat message failed for user {Username}.", sender);

            SendError(
                context, message.RequestId,
                "Could not save message. Please try again.");
            return;
        }

        if (savedMessage is null)
        {
            SendError(
                context, message.RequestId,
                "Could not find the sender account.");
            return;
        }

        // Chỉ broadcast sau khi PostgreSQL đã lưu thành công.
        _hub.Broadcast(ChatMessageExtensions.Create(
            MessageTypes.ChatReceive,
            message.RequestId,
            new ReceivedBody(
                savedMessage.Id,
                savedMessage.Sender,
                savedMessage.Text,
                savedMessage.CreatedAt)));

        Logger.LogInformation(
            "Saved message {MessageId} from {Username}.",
            savedMessage.Id, sender);
    }

    // Anonymous-object shape preserved for byte-identical wire JSON.
    private sealed record ReceivedBody(
        long MessageId, string Sender, string Text, DateTimeOffset SentAtUtc);
}
