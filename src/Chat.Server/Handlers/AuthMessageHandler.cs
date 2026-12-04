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
/// </summary>
public sealed class AuthMessageHandler : MessageHandlerBase
{
    private readonly AuthenticationService _auth;
    private readonly ChatHub _hub;

    public override string MessageType => MessageTypes.AuthLogin;

    public AuthMessageHandler(
        AuthenticationService auth,
        ChatHub hub,
        ILogger<AuthMessageHandler> logger)
        : base(logger)
    {
        _auth = auth;
        _hub = hub;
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

        var login = await _auth.LoginAsync(
            new LoginRequest(request.Username, request.Password),
            context.CancellationToken);

        if (!login.Result.Success || login.CanonicalUsername is null)
        {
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
        IChatSession previousSession =
            _hub.TryJoin(ResolveSession(context), canonicalUsername);

        if (previousSession is not null)
        {
            RevokeSession(previousSession, canonicalUsername);
        }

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
    /// context; the test fake overrides this path via its own hub.
    /// </summary>
    private static ClientSession ResolveSession(IMessageContext context) =>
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
