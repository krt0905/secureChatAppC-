using Chat.Protocol;

namespace Chat.Server.Handlers;

/// <summary>
/// Abstraction over the per-connection context a handler sees:
/// authenticated identity, response sending and request cancellation.
/// Production implementation wraps <see cref="ClientSession"/>; tests
/// use an in-memory fake — no sockets, no TLS, no database.
/// </summary>
public interface IMessageContext
{
    /// <summary>Authenticated username, or null when unauthenticated.</summary>
    string? AuthenticatedUsername { get; }

    /// <summary>True when the connection has completed authentication.</summary>
    bool IsAuthenticated { get; }

    /// <summary>
    /// Binds the authenticated identity to this connection.
    /// Returns false when an identity is already bound.
    /// Mirrors <see cref="ClientSession.TrySetAuthenticated"/>.
    /// </summary>
    bool TrySetAuthenticated(string username);

    /// <summary>Removes the bound identity (failed hub join).</summary>
    void ClearAuthenticated();

    /// <summary>
    /// Queues an envelope to be sent back on this connection.
    /// Returns false when the connection can no longer accept responses.
    /// </summary>
    bool TrySend(ChatMessage message);

    /// <summary>Cancellation scoped to the connection lifetime.</summary>
    CancellationToken CancellationToken { get; }
}

/// <summary>
/// Production <see cref="IMessageContext"/> backed by a
/// <see cref="ClientSession"/>. The session's authenticated-TLS
/// invariant is unchanged — this type only reads session state and
/// delegates sending to it.
/// </summary>
public sealed class MessageContext : IMessageContext
{
    public MessageContext(
        ClientSession session,
        CancellationToken cancellationToken = default)
    {
        Session = session;
        CancellationToken = cancellationToken;
    }

    public ClientSession Session { get; }

    public string? AuthenticatedUsername => Session.AuthenticatedUsername;

    public bool IsAuthenticated => Session.IsAuthenticated;

    public bool TrySetAuthenticated(string username) =>
        Session.TrySetAuthenticated(username);

    public void ClearAuthenticated() => Session.ClearAuthenticated();

    public bool TrySend(ChatMessage message) => Session.TrySend(message);

    public CancellationToken CancellationToken { get; }
}
