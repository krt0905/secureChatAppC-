using Chat.Protocol;
using Chat.Server.Core.Auth;
using Microsoft.Extensions.Logging;

namespace Chat.Server.Handlers;

/// <summary>
/// Handles "auth.register" by delegating to <see cref="AuthMessageHandler"/>
/// so both auth message types share one implementation.
/// </summary>
public sealed class RegisterMessageHandler : MessageHandlerBase
{
    private readonly AuthMessageHandler _inner;

    public override string MessageType => MessageTypes.AuthRegister;

    public RegisterMessageHandler(
        AuthMessageHandler inner,
        ILogger<RegisterMessageHandler> logger)
        : base(logger)
    {
        _inner = inner;
    }

    public override Task HandleAsync(IMessageContext context, ChatMessage message) =>
        _inner.HandleAsync(context, message);
}
