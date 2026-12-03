using Chat.Protocol;
using Chat.Server;
using Chat.Server.Handlers;

namespace Chat.Server.Tests;

/// <summary>
/// Pure in-memory IMessageContext fake. No TCP sockets, no SslStream,
/// no TLS handshake, no database. Records every sent envelope so tests
/// can assert on responses directly.
/// </summary>
internal sealed class FakeMessageContext : IMessageContext
{
    private string? _authenticatedUsername;

    public List<ChatMessage> Sent { get; } = new();

    public string? AuthenticatedUsername => _authenticatedUsername;

    public bool IsAuthenticated => _authenticatedUsername is not null;

    public bool TrySetAuthenticated(string username)
    {
        if (_authenticatedUsername is not null)
            return false;

        _authenticatedUsername = username;
        return true;
    }

    public void ClearAuthenticated() => _authenticatedUsername = null;

    public bool TrySend(ChatMessage message)
    {
        Sent.Add(message);
        return true;
    }

    public CancellationToken CancellationToken { get; } = CancellationToken.None;

    /// <summary>Returns the single sent message, or null when none.</summary>
    public ChatMessage? SingleSent() => Sent.Count == 1 ? Sent[0] : null;
}
