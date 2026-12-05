using Chat.Protocol;

namespace Chat.Client.Core;

/// <summary>
/// Transport-agnostic response to an authentication request
/// (auth.login / auth.register → auth.result).
/// </summary>
public sealed record AuthResponse(
    bool Success,
    string Code,
    string Message,
    string? Username);

/// <summary>
/// Client-side chat transport abstraction (SAD §3: presentation layer
/// depends on abstractions, not on TcpClient/SslStream).
///
/// Implementations own the connection lifecycle: connect, framed
/// send/receive, and disposal. Exactly one internal receive loop reads
/// from the transport; incoming messages surface through
/// <see cref="MessageReceived"/> and connection loss through
/// <see cref="Disconnected"/>.
/// </summary>
public interface IChatTransport : IAsyncDisposable
{
    /// <summary>Raised for every non-auth server message.</summary>
    event Action<ChatMessage>? MessageReceived;

    /// <summary>Raised once when the connection is lost.</summary>
    event Action? Disconnected;

    /// <summary>True while the transport has a live connection.</summary>
    bool IsConnected { get; }

    /// <summary>
    /// Opens the connection and starts the receive loop.
    /// </summary>
    Task ConnectAsync(
        string host,
        int port = 5000,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends an authentication request and awaits the matching
    /// auth.result (15 s timeout).
    /// </summary>
    Task<AuthResponse> AuthenticateAsync(
        string requestType,
        string username,
        string password,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends auth.logout and awaits the matching auth.result
    /// (15 s timeout). The response is correlated by RequestId.
    /// </summary>
    Task<AuthResponse> LogoutAsync(
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends users.get_profile and awaits the correlated
    /// users.profile_result (15 s timeout). M3-T3.
    /// </summary>
    Task<Contracts.UsersProfileResult> GetProfileAsync(
        string? username,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends users.update_profile (display name) and awaits the
    /// correlated users.profile_result (15 s timeout). M3-T3.
    /// </summary>
    Task<Contracts.UsersProfileResult> UpdateDisplayNameAsync(
        string displayName,
        CancellationToken cancellationToken = default);

    /// <summary>Sends a framed message to the server.</summary>
    Task SendAsync(
        ChatMessage message,
        CancellationToken cancellationToken = default);
}
