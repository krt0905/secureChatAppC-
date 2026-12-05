using Chat.Protocol;
using Chat.Server.Core.Auth;
using Microsoft.Extensions.Logging;

namespace Chat.Server.Handlers;

/// <summary>
/// Handles "auth.logout" (SRS AUTH-03, SDD §AuthenticationService).
///
/// Semantics:
/// - Requires an authenticated session; unauthenticated or repeated
///   logout requests are rejected with an error envelope.
/// - Revokes ONLY the current session: clears the bound identity,
///   removes the session from the hub and the SessionManager, and
///   broadcasts presence.changed {username, online=false}.
/// - A stale session can never revoke a newer replacement session:
///   removal from both dictionaries is guarded by reference-equality
///   checks (SessionManager.Remove / ChatHub.Leave), so when a newer
///   login has replaced this session the logout is a no-op for
///   presence and the newer session stays active.
/// - The transport connection stays open after logout; the client may
///   log in again on the same connection (mirrors login behavior).
/// </summary>
public class LogoutMessageHandler : MessageHandlerBase
{
    private readonly ChatHub _hub;
    private readonly SessionManager _sessions;

    public override string MessageType => MessageTypes.AuthLogout;

    public LogoutMessageHandler(
        ChatHub hub,
        SessionManager sessions,
        ILogger<LogoutMessageHandler> logger)
        : base(logger)
    {
        _hub = hub;
        _sessions = sessions;
    }

    public override Task HandleAsync(IMessageContext context, ChatMessage message)
    {
        if (!context.IsAuthenticated ||
            string.IsNullOrEmpty(context.AuthenticatedUsername))
        {
            SendError(
                context, message.RequestId,
                "Authentication required.");
            return Task.CompletedTask;
        }

        string username = context.AuthenticatedUsername!;
        IChatSession session = ResolveSession(context);
        // Clear the identity first: from this point the connection can
        // no longer perform authenticated operations, even if the
        // dictionaries below were already updated by a racing login.
        context.ClearAuthenticated();

        // Both removals are reference-equality guarded: they only take
        // effect when THIS session is still the registered one. If a
        // newer login replaced this session, the newer session (and the
        // account's online presence) is left untouched.
        bool removedFromHub = _hub.Leave(session);
        bool removedFromSessions = _sessions.Remove(session, username);

        if (removedFromHub)
        {
            _hub.Broadcast(ChatMessageExtensions.Create(
                MessageTypes.PresenceChanged,
                "",
                new PresenceChangedBody(username, false)));
        }

        Logger.LogInformation(
            "User {Username} logged out (hub={Hub}, sessions={Sessions}).",
            username, removedFromHub, removedFromSessions);

        context.TrySend(ChatMessageExtensions.Create(
            MessageTypes.AuthResult,
            message.RequestId,
            new AuthResultBody(
                true, "logged_out", "Logout successful.", username)));

        return Task.CompletedTask;
    }

    /// <summary>
    /// Resolves the underlying session for hub/session-manager removal.
    /// The dictionaries track live connections, which only exist in the
    /// production context (same pattern as AuthMessageHandler).
    /// Protected virtual so tests can supply an in-memory session —
    /// the handler only needs an <see cref="IChatSession"/> reference
    /// for hub/session-manager bookkeeping.
    /// </summary>
    protected virtual IChatSession ResolveSession(IMessageContext context) =>
        context is MessageContext production
            ? production.Session
            : throw new InvalidOperationException(
                "Logout requires a production MessageContext.");

    // Anonymous-object shapes preserved for byte-identical wire JSON.
    private sealed record PresenceChangedBody(string Username, bool Online);
    private sealed record AuthResultBody(
        bool Success, string Code, string Message, string? Username);
}
