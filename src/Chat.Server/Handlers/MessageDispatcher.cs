using Chat.Protocol;
using Microsoft.Extensions.Logging;

namespace Chat.Server.Handlers;

/// <summary>
/// Registry mapping protocol message types to handlers.
/// Handlers are resolved from DI at registration time.
/// </summary>
public sealed class MessageDispatcher
{
    private readonly Dictionary<string, IMessageHandler> _handlers =
        new(StringComparer.Ordinal);

    private readonly ILogger<MessageDispatcher> _logger;

    public MessageDispatcher(
        IEnumerable<IMessageHandler> handlers,
        ILogger<MessageDispatcher> logger)
    {
        _logger = logger;

        foreach (IMessageHandler handler in handlers)
        {
            if (!_handlers.TryAdd(handler.MessageType, handler))
            {
                throw new InvalidOperationException(
                    $"Duplicate handler registered for message type '{handler.MessageType}'.");
            }
        }
    }

    /// <summary>Number of registered handlers.</summary>
    public int HandlerCount => _handlers.Count;

    /// <summary>Returns the handler for a message type, or null.</summary>
    public IMessageHandler? FindHandler(string messageType) =>
        _handlers.TryGetValue(messageType, out IMessageHandler? handler)
            ? handler
            : null;

    /// <summary>
    /// Dispatches an inbound envelope. Returns false when no handler is
    /// registered for the message type (caller decides fallback).
    /// </summary>
    public async Task<bool> DispatchAsync(IMessageContext context, ChatMessage message)
    {
        if (!ProtocolVersion.IsSupported(message.Version))
        {
            _logger.LogWarning(
                "Rejected message type {Type} with unsupported protocol version {Version}.",
                message.Type, message.Version);

            context.TrySend(ChatMessageExtensions.Create(
                MessageTypes.Error,
                message.RequestId,
                new UnsupportedVersionBody(
                    $"Unsupported protocol version {message.Version}. " +
                    $"Supported versions: {ProtocolVersion.V1} to {ProtocolVersion.MaxSupported}.")));

            return true;
        }

        if (!_handlers.TryGetValue(message.Type, out IMessageHandler? handler))
        {
            _logger.LogDebug(
                "No handler registered for message type '{Type}'.",
                message.Type);

            // M3-T3 final verification bug fix: respond with a clear
            // error instead of silently dropping the envelope, which
            // made clients time out waiting for a reply.
            context.TrySend(ChatMessageExtensions.Create(
                MessageTypes.Error,
                message.RequestId,
                new UnknownMessageTypeBody(
                    $"Unknown message type '{message.Type}'.")));

            return false;
        }

        await handler.HandleAsync(context, message);
        return true;
    }

    private sealed record UnsupportedVersionBody(string Message);

    private sealed record UnknownMessageTypeBody(string Message);
}
