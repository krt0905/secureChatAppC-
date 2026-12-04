using Chat.Protocol;

namespace Chat.Server.Tests;

/// <summary>
/// Pure in-memory IChatSession fake. No TCP sockets, no SslStream,
/// no TLS handshake, no database. Records sent envelopes and lifecycle
/// transitions so tests can assert on revocation and close behavior.
/// </summary>
internal sealed class FakeChatSession : IChatSession
{
    private string? _authenticatedUsername;

    public FakeChatSession(string id)
    {
        Id = id;
    }

    public string Id { get; }

    public string Username { get; private set; } = "";

    public void BindUsername(string username) => Username = username;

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

    public List<ChatMessage> Sent { get; } = new();

    public bool TrySend(ChatMessage message)
    {
        if (Disposed)
            return false;

        Sent.Add(message);
        return true;
    }

    public bool SendingCompleted { get; private set; }

    public void CompleteSending() => SendingCompleted = true;

    public bool Disposed { get; private set; }

    public void Dispose() => Disposed = true;
}
