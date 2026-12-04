using Chat.Protocol;

namespace Chat.Server;

/// <summary>
/// Transport-agnostic view of a connected client session (SAD §4:
/// core components depend on abstractions, not TcpClient/SslStream).
/// Implemented by <see cref="ClientSession"/>; tests use an in-memory
/// fake — no sockets, no TLS handshake.
/// </summary>
public interface IChatSession : IDisposable
{
    /// <summary>Unique connection identifier.</summary>
    string Id { get; }

    /// <summary>
    /// Account name bound by the server after successful login.
    /// Empty until the session joins the hub.
    /// </summary>
    string Username { get; }

    /// <summary>
    /// Binds the authenticated account name to this session.
    /// Called by server-side session bookkeeping (hub join) only.
    /// </summary>
    void BindUsername(string username);

    /// <summary>Authenticated username, or null when unauthenticated.</summary>
    string? AuthenticatedUsername { get; }

    /// <summary>True when the connection has completed authentication.</summary>
    bool IsAuthenticated { get; }

    /// <summary>Binds the authenticated identity. Returns false when already bound.</summary>
    bool TrySetAuthenticated(string username);

    /// <summary>
    /// Revokes the bound identity. A revoked session can no longer
    /// perform authenticated operations.
    /// </summary>
    void ClearAuthenticated();

    /// <summary>Queues an envelope for delivery. Returns false when the session can no longer accept messages.</summary>
    bool TrySend(ChatMessage message);

    /// <summary>Signals the send loop to finish gracefully.</summary>
    void CompleteSending();
}
