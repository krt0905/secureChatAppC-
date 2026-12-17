using Chat.Protocol;
using Microsoft.Extensions.Logging;

namespace Chat.Server.Handlers;

/// <summary>
/// A single protocol message handler. Implementations must be safe to
/// invoke concurrently for different sessions.
/// </summary>
public interface IMessageHandler
{
    /// <summary>Protocol message type this handler serves (e.g. "chat.send").</summary>
    string MessageType { get; }

    Task HandleAsync(IMessageContext context, ChatMessage message);
}

/// <summary>
/// Base class providing logging and typed payload access with
/// required-field validation (see <see cref="Required"/>).
/// </summary>
public abstract class MessageHandlerBase : IMessageHandler
{
    protected MessageHandlerBase(ILogger logger)
    {
        Logger = logger;
    }

    protected ILogger Logger { get; }

    public abstract string MessageType { get; }

    public abstract Task HandleAsync(IMessageContext context, ChatMessage message);

    /// <summary>GROUP SYSTEM NOTIFICATIONS: neutral fallback for the
    /// server-formatted system notification text — an empty display
    /// name becomes "Người dùng", never a login username (RULE 15).
    /// Shared by the group-management handlers that build the durable
    /// SYSTEM message content.</summary>
    protected static string ResolveDisplayName(string? displayName)
        => string.IsNullOrWhiteSpace(displayName)
            ? "Người dùng"
            : displayName.Trim();

    /// <summary>
    /// Deserializes the envelope payload into <typeparamref name="T"/>
    /// and validates that every listed property is non-null.
    /// Returns false (after sending an error response) when the payload
    /// is absent, malformed, or missing a required field.
    /// </summary>
    /// <remarks>
    /// .NET 8 System.Text.Json binds missing JSON properties to defaults
    /// for record positional parameters without throwing, so required
    /// fields must be validated explicitly here.
    /// </remarks>
    protected bool TryGetPayload<T>(
        ChatMessage message,
        out T? payload,
        params string[] required)
        where T : class
    {
        payload = message.TryGetPayload<T>(out var value) ? value : null;

        if (payload is null)
            return false;

        foreach (string property in required)
        {
            object? actual = typeof(T).GetProperty(property)?.GetValue(payload);

            if (actual is null)
                return false;
        }

        return true;
    }

    /// <summary>Sends an "error" envelope back to the sender.</summary>
    protected void SendError(
        IMessageContext context,
        string requestId,
        string message)
    {
        context.TrySend(ChatMessageExtensions.Create(
            MessageTypes.Error, requestId, new ErrorBody(message)));
    }

    private sealed record ErrorBody(string Message);
}
