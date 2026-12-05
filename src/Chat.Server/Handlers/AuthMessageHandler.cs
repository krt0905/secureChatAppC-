using Chat.Protocol;
using Chat.Server.Core.Auth;
using Microsoft.Extensions.Logging;

namespace Chat.Server.Handlers;

/// <summary>
/// Handles "auth.register" and "auth.login". Preserves the exact
/// behavior of the legacy inline dispatch in server.cs:
/// - rejects when the connection is already authenticated
/// - validates credentials shape before touching the database
/// - on login success: binds identity to session, joins hub,
///   sends presence.list + presence.changed
///
/// M3-T2 additions:
/// - login attempts are rate limited server-side (LoginRateLimiter);
///   a locked username receives a rate_limited auth.result before any
///   credential work happens, and the response never reveals whether
///   the username exists.
/// - a successful login registers the session in the SessionManager
///   (Replace) so the disconnect cleanup in server.cs can detect and
///   publish offline presence for the account.
/// </summary>
public class AuthMessageHandler : MessageHandlerBase
{
    private readonly AuthenticationService _auth;
    private readonly ChatHub _hub;
    private readonly SessionManager _sessions;
    private readonly LoginRateLimiter _rateLimiter;

    public override string MessageType => MessageTypes.AuthLogin;

    public AuthMessageHandler(
        AuthenticationService auth,
        ChatHub hub,
        SessionManager sessions,
        LoginRateLimiter rateLimiter,
        ILogger<AuthMessageHandler> logger)
        : base(logger)
    {
        _auth = auth;
        _hub = hub;
        _sessions = sessions;
        _rateLimiter = rateLimiter;
    }

    public override async Task HandleAsync(IMessageContext context, ChatMessage message)
    {
        if (context.IsAuthenticated)
        {
            SendAuthResult(
                context, message.RequestId,
                false, "already_authenticated",
                "This connection is already authenticated.");
            return;
        }

        if (!TryGetPayload<Contracts.AuthRequest>(
                message, out var request, nameof(Contracts.AuthRequest.Username), nameof(Contracts.AuthRequest.Password)) ||
            string.IsNullOrEmpty(request!.Username) ||
            string.IsNullOrEmpty(request.Password))
        {
            SendAuthResult(
                context, message.RequestId,
                false, "invalid_request",
                "Invalid authentication request.");
            return;
        }

        if (message.Type == MessageTypes.AuthRegister)
        {
            AuthResult result = await _auth.RegisterAsync(
                new RegisterRequest(request.Username, request.Password),
                context.CancellationToken);

            SendAuthResult(
                context, message.RequestId,
                result.Success, result.Code, result.Message,
                result.Username);
            return;
        }

        // M3-T2: server-side rate limiting. Checked before any
        // credential validation or database access. The rejection is
        // identical for existing and unknown usernames, so the limiter
        // never leaks account existence.
        TimeSpan? remainingLock = _rateLimiter.GetRemainingLock(request.Username);
        if (remainingLock is not null)
        {
            Logger.LogWarning(
                "Login rate limit hit for {Username}; {Seconds}s remaining.",
                request.Username.Trim(), (int)remainingLock.Value.TotalSeconds);

            SendAuthResult(
                context, message.RequestId,
                false, "rate_limited",
                "Too many failed login attempts. Try again later.");
            return;
        }

        var login = await _auth.LoginAsync(
            new LoginRequest(request.Username, request.Password),
            context.CancellationToken);

        if (!login.Result.Success || login.CanonicalUsername is null)
        {
            _rateLimiter.RecordFailure(request.Username);

            SendAuthResult(
                context, message.RequestId,
                false, "invalid_credentials",
                "Invalid username or password.");
            return;
        }

        string canonicalUsername = login.CanonicalUsername;

        if (!context.TrySetAuthenticated(canonicalUsername))
        {
            SendAuthResult(
                context, message.RequestId,
                false, "authentication_failed",
                "Unable to authenticate this connection.");
            return;
        }

        // AUTH-09: đăng nhập mới THAY THẾ phiên cũ thay vì từ chối.
        // TryJoin trả về phiên cũ (nếu có) để thu hồi và đóng.
        IChatSession session = ResolveSession(context);
        IChatSession previousSession = _hub.TryJoin(session, canonicalUsername);

        // M3-T2 (Part A): register the session in the SessionManager as
        // well. Login previously updated only the hub, so the disconnect
        // cleanup in server.cs (which requires SessionManager.IsActive)
        // never published offline presence for a dropped connection.
        // Replace is reference-equality guarded, so a stale disconnect
        // can never evict a newer replacement session.
        _sessions.Replace(session, canonicalUsername);

        if (previousSession is not null)
        {
            RevokeSession(previousSession, canonicalUsername);
        }

        // M3-T2 (Part B): a successful login clears the failed-attempt
        // counter for this account.
        _rateLimiter.RecordSuccess(canonicalUsername);

        SendAuthResult(
            context, message.RequestId,
            true, "authenticated", "Login successful.",
            canonicalUsername);

        Logger.LogInformation(
            "User {Username} authenticated.", canonicalUsername);

        context.TrySend(ChatMessageExtensions.Create(
            MessageTypes.PresenceList, "",
            new PresenceBody(_hub.GetOnlineUsers())));

        _hub.Broadcast(ChatMessageExtensions.Create(
            MessageTypes.PresenceChanged, "",
            new PresenceChangedBody(canonicalUsername, true)));
    }

    /// <summary>
    /// Revokes a replaced session: clears its authenticated identity
    /// (so the old connection can no longer perform authenticated
    /// operations), notifies the client, then closes the transport.
    /// Presence stays consistent: the account remains online under the
    /// new session, so no offline broadcast is emitted here.
    /// </summary>
    private void RevokeSession(IChatSession session, string username)
    {
        session.ClearAuthenticated();

        session.TrySend(ChatMessageExtensions.Create(
            MessageTypes.ChatSystem, "",
            new ReplacedBody(
                "Your account signed in from another connection.")));

        session.CompleteSending();
        session.Dispose();

        Logger.LogInformation(
            "Previous session for {Username} revoked by a new login.",
            username);
    }

    internal static void SendAuthResult(
        IMessageContext context,
        string requestId,
        bool success,
        string code,
        string message,
        string? username = null)
    {
        context.TrySend(ChatMessageExtensions.Create(
            MessageTypes.AuthResult,
            requestId,
            new AuthResultBody(success, code, message, username)));
    }

    /// <summary>
    /// Resolves the underlying session for hub registration. The hub
    /// tracks live connections, which only exist in the production
    /// context. Protected virtual so tests can supply an in-memory
    /// session — the handler only needs an <see cref="IChatSession"/>
    /// reference for hub/session-manager bookkeeping (same seam as
    /// LogoutMessageHandler).
    /// </summary>
    protected virtual IChatSession ResolveSession(IMessageContext context) =>
        context is MessageContext production
            ? production.Session
            : throw new InvalidOperationException(
                "Hub join requires a production MessageContext.");

    // Anonymous-object shapes preserved for byte-identical wire JSON.
    private sealed record PresenceBody(string[] Users);
    private sealed record PresenceChangedBody(string Username, bool Online);
    private sealed record AuthResultBody(
        bool Success, string Code, string Message, string? Username);
    private sealed record ReplacedBody(string Text);
}
