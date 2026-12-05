using System.Text.Json;
using Chat.Protocol;
using Chat.Server;
using Chat.Server.Core;
using Chat.Server.Core.Auth;
using Chat.Server.Handlers;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Chat.Server.Tests;

/// <summary>
/// M3-T2 tests:
/// Part A — session consistency: a successful login must register the
///   session in the SessionManager (not only the hub), so the disconnect
///   cleanup in server.cs can publish offline presence; replacement and
///   logout semantics stay reference-equality guarded.
/// Part B — login rate limiting at the handler level: threshold
///   rejection with a consistent rate_limited code, counter reset on
///   success, and no user enumeration (unknown usernames limited the
///   same way).
///
/// Pure in-memory: no TCP, no SslStream, no TLS handshake, no
/// PostgreSQL. Uses FakeMessageContext and repository fakes.
///
/// NOTE on session resolution: AuthMessageHandler.ResolveSession
/// requires a production MessageContext (it needs the real session for
/// hub/session-manager registration). These tests therefore build a
/// real MessageContext around a FakeChatSession via a test subclass —
/// see <see cref="TestableAuthMessageHandler"/>.
/// </summary>
public class AuthRateLimitAndSessionTests : IDisposable
{
    private readonly ServiceProvider _provider;
    private readonly FakeAccountRepository _fakeAccounts;
    private readonly ChatHub _hub;
    private readonly SessionManager _sessions;
    private readonly LoginRateLimiter _rateLimiter;

    public AuthRateLimitAndSessionTests()
    {
        _fakeAccounts = new FakeAccountRepository();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IAccountRepository>(_fakeAccounts);
        services.AddSingleton<IMessageRepository>(new FakeMessageRepository());
        services.AddSingleton<PasswordHasher>();
        services.AddSingleton<AuthenticationService>();
        services.AddSingleton<ChatHub>();
        services.AddSingleton<SessionManager>();
        services.AddSingleton<LoginRateLimiter>();
        services.AddSingleton<AuthMessageHandler>();

        _provider = services.BuildServiceProvider();
        _hub = _provider.GetRequiredService<ChatHub>();
        _sessions = _provider.GetRequiredService<SessionManager>();
        _rateLimiter = _provider.GetRequiredService<LoginRateLimiter>();
    }

    public void Dispose() => _provider.Dispose();

    private AuthMessageHandler CreateHandler(IChatSession session)
    {
        return new SessionAwareAuthHandler(
            _provider.GetRequiredService<AuthenticationService>(),
            _hub,
            _sessions,
            _rateLimiter,
            _provider.GetRequiredService<
                Microsoft.Extensions.Logging.ILogger<AuthMessageHandler>>(),
            session);
    }

    private static ChatMessage CreateLoginEnvelope(
        string username, string password, string requestId = "req-1") =>
        new()
        {
            Version = ProtocolVersion.V1,
            Type = MessageTypes.AuthLogin,
            RequestId = requestId,
            Payload = JsonSerializer.SerializeToElement(
                new { username, password })
        };

    /// <summary>
    /// IMessageContext fake that mirrors the authenticated identity to
    /// the underlying session, exactly like the production
    /// MessageContext does. Needed because the handler binds the
    /// identity via the context; a plain FakeMessageContext would leave
    /// the session unauthenticated and make session-state assertions
    /// meaningless.
    /// </summary>
    private sealed class SessionBoundContext : IMessageContext
    {
        private readonly IChatSession _session;
        private string? _username;

        public SessionBoundContext(IChatSession session) => _session = session;

        public List<ChatMessage> Sent { get; } = new();

        public string? AuthenticatedUsername => _username;

        public bool IsAuthenticated => _username is not null;

        public bool TrySetAuthenticated(string username)
        {
            if (_username is not null)
                return false;

            if (!_session.TrySetAuthenticated(username))
                return false;

            _username = username;
            return true;
        }

        public void ClearAuthenticated()
        {
            _username = null;
            _session.ClearAuthenticated();
        }

        public bool TrySend(ChatMessage message)
        {
            Sent.Add(message);
            return true;
        }

        public CancellationToken CancellationToken => CancellationToken.None;
    }

    /// <summary>
    /// Test seam: overrides the protected session resolution to return
    /// an in-memory session instead of requiring a production
    /// MessageContext.
    /// </summary>
    private sealed class SessionAwareAuthHandler : AuthMessageHandler
    {
        private readonly IChatSession _session;

        public SessionAwareAuthHandler(
            AuthenticationService auth, ChatHub hub, SessionManager sessions,
            LoginRateLimiter rateLimiter,
            Microsoft.Extensions.Logging.ILogger<AuthMessageHandler> logger,
            IChatSession session)
            : base(auth, hub, sessions, rateLimiter, logger)
        {
            _session = session;
        }

        protected override IChatSession ResolveSession(IMessageContext context) =>
            _session;
    }

    // ------------------------------------------------------------------

    [Fact]
    public async Task Login_BelowThreshold_StillValidatesCredentials()
    {
        // Unknown account: 4 failures stay below the threshold, so the
        // response is still invalid_credentials (not rate_limited).
        _fakeAccounts.ExistingAccount = null;
        var session = new FakeChatSession("s1");
        var handler = CreateHandler(session);

        for (int i = 0; i < LoginRateLimiter.MaxFailedAttempts - 1; i++)
        {
            var context = new FakeMessageContext();
            await handler.HandleAsync(
                context, CreateLoginEnvelope("ghost", "longpassword1", $"req-{i}"));

            ChatMessage response = Assert.Single(context.Sent);
            Assert.Equal(
                "invalid_credentials",
                response.Payload.GetProperty("code").GetString());
        }

        Assert.False(_rateLimiter.IsLockedOut("ghost"));
    }

    [Fact]
    public async Task Login_ThresholdReached_ReturnsRateLimited()
    {
        _fakeAccounts.ExistingAccount = null;
        var session = new FakeChatSession("s1");
        var handler = CreateHandler(session);

        for (int i = 0; i < LoginRateLimiter.MaxFailedAttempts; i++)
        {
            var context = new FakeMessageContext();
            await handler.HandleAsync(
                context, CreateLoginEnvelope("ghost", "longpassword1", $"req-{i}"));
        }

        // The next attempt is rejected before any credential work.
        var blocked = new FakeMessageContext();
        await handler.HandleAsync(
            blocked, CreateLoginEnvelope("ghost", "longpassword1", "req-blocked"));

        ChatMessage response = Assert.Single(blocked.Sent);
        Assert.Equal(MessageTypes.AuthResult, response.Type);
        Assert.False(response.Payload.GetProperty("success").GetBoolean());
        Assert.Equal("rate_limited", response.Payload.GetProperty("code").GetString());
        Assert.Equal("req-blocked", response.RequestId);
        // No username in the rejection payload — no enumeration.
        Assert.Equal(JsonValueKind.Null,
            response.Payload.TryGetProperty("username", out JsonElement usernameElement)
                ? usernameElement.ValueKind
                : JsonValueKind.Undefined);
    }

    [Fact]
    public async Task Login_UnknownUsername_LimitedSameAsExisting()
    {
        // Existing account with a wrong password vs unknown account:
        // both must reach the limiter identically.
        var hasher = new PasswordHasher();
        var hashed = hasher.HashPassword("correctpassword1");
        _fakeAccounts.ExistingAccount = new AccountRecord(
            Id: 1, Username: "alice", NormalizedUsername: "ALICE",
            PasswordHash: hashed.Hash, PasswordSalt: hashed.Salt,
            PasswordIterations: hashed.Iterations);

        var session = new FakeChatSession("s1");
        var handler = CreateHandler(session);

        for (int i = 0; i < LoginRateLimiter.MaxFailedAttempts; i++)
        {
            await handler.HandleAsync(
                new FakeMessageContext(),
                CreateLoginEnvelope("alice", "wrongpassword1", $"req-a-{i}"));
        }

        for (int i = 0; i < LoginRateLimiter.MaxFailedAttempts; i++)
        {
            await handler.HandleAsync(
                new FakeMessageContext(),
                CreateLoginEnvelope("ghost", "longpassword1", $"req-g-{i}"));
        }

        Assert.True(_rateLimiter.IsLockedOut("alice"));
        Assert.True(_rateLimiter.IsLockedOut("ghost"));
    }

    [Fact]
    public async Task Login_Success_ClearsFailedAttemptCounter()
    {
        var hasher = new PasswordHasher();
        var hashed = hasher.HashPassword("correctpassword1");
        _fakeAccounts.ExistingAccount = new AccountRecord(
            Id: 1, Username: "alice", NormalizedUsername: "ALICE",
            PasswordHash: hashed.Hash, PasswordSalt: hashed.Salt,
            PasswordIterations: hashed.Iterations);

        var session = new FakeChatSession("s1");
        var handler = CreateHandler(session);

        // 4 failures, then a success — the counter must reset.
        for (int i = 0; i < LoginRateLimiter.MaxFailedAttempts - 1; i++)
        {
            await handler.HandleAsync(
                new FakeMessageContext(),
                CreateLoginEnvelope("alice", "wrongpassword1", $"req-f-{i}"));
        }

        var successContext = new FakeMessageContext();
        await handler.HandleAsync(
            successContext,
            CreateLoginEnvelope("alice", "correctpassword1", "req-ok"));
        ChatMessage authResult = Assert.Single(
            successContext.Sent, m => m.Type == MessageTypes.AuthResult);
        Assert.Equal("authenticated", authResult.Payload.GetProperty("code").GetString());

        // A fresh run of failures is now required before lockout.
        for (int i = 0; i < LoginRateLimiter.MaxFailedAttempts - 1; i++)
        {
            await handler.HandleAsync(
                new FakeMessageContext(),
                CreateLoginEnvelope("alice", "wrongpassword1", $"req-g-{i}"));
        }
        Assert.False(_rateLimiter.IsLockedOut("alice"));
    }

    // ------------------------------------------------------------------
    // Part A: session consistency on login
    // ------------------------------------------------------------------

    [Fact]
    public async Task Login_Success_RegistersSessionInSessionManager()
    {
        // Regression: login previously updated only the hub, so the
        // disconnect cleanup (which requires SessionManager.IsActive)
        // never published offline presence.
        var hasher = new PasswordHasher();
        var hashed = hasher.HashPassword("correctpassword1");
        _fakeAccounts.ExistingAccount = new AccountRecord(
            Id: 1, Username: "alice", NormalizedUsername: "ALICE",
            PasswordHash: hashed.Hash, PasswordSalt: hashed.Salt,
            PasswordIterations: hashed.Iterations);

        var session = new FakeChatSession("s1");
        var handler = CreateHandler(session);

        await handler.HandleAsync(
            new SessionBoundContext(session),
            CreateLoginEnvelope("alice", "correctpassword1"));

        Assert.True(_sessions.IsActive(session, "alice"));
        Assert.Same(session, _sessions.Get("alice"));
        Assert.Contains("alice", _hub.GetOnlineUsers());
    }

    [Fact]
    public async Task Login_Replacement_RevokesOldSession_AndKeepsNewInSessionManager()
    {
        var hasher = new PasswordHasher();
        var hashed = hasher.HashPassword("correctpassword1");
        _fakeAccounts.ExistingAccount = new AccountRecord(
            Id: 1, Username: "alice", NormalizedUsername: "ALICE",
            PasswordHash: hashed.Hash, PasswordSalt: hashed.Salt,
            PasswordIterations: hashed.Iterations);

        var oldSession = new FakeChatSession("s-old");
        var handler = CreateHandler(oldSession);
        await handler.HandleAsync(
            new SessionBoundContext(oldSession),
            CreateLoginEnvelope("alice", "correctpassword1", "req-first"));

        // Second login from a new connection replaces the first.
        var newSession = new FakeChatSession("s-new");
        var newHandler = CreateHandler(newSession);
        await newHandler.HandleAsync(
            new SessionBoundContext(newSession),
            CreateLoginEnvelope("alice", "correctpassword1", "req-second"));

        // Old session revoked and closed; new session is the single
        // active session in BOTH the hub and the SessionManager.
        Assert.False(oldSession.IsAuthenticated);
        Assert.True(oldSession.Disposed);
        Assert.True(newSession.IsAuthenticated);
        Assert.Same(newSession, _sessions.Get("alice"));
        Assert.Equal(1, _sessions.Count);
        Assert.Equal(new[] { "alice" }, _hub.GetOnlineUsers());

        // The old connection was notified (the presence.changed broadcast
        // for the new login also reaches it before disposal).
        ChatMessage notice = Assert.Single(
            oldSession.Sent, m => m.Type == MessageTypes.ChatSystem);
        Assert.Equal(
            "Your account signed in from another connection.",
            notice.Payload.GetProperty("text").GetString());
    }

    [Fact]
    public async Task Login_Replacement_StaleDisconnect_CannotRevokeNewSession()
    {
        var hasher = new PasswordHasher();
        var hashed = hasher.HashPassword("correctpassword1");
        _fakeAccounts.ExistingAccount = new AccountRecord(
            Id: 1, Username: "alice", NormalizedUsername: "ALICE",
            PasswordHash: hashed.Hash, PasswordSalt: hashed.Salt,
            PasswordIterations: hashed.Iterations);

        var oldSession = new FakeChatSession("s-old");
        await CreateHandler(oldSession).HandleAsync(
            new SessionBoundContext(oldSession),
            CreateLoginEnvelope("alice", "correctpassword1", "req-first"));

        var newSession = new FakeChatSession("s-new");
        await CreateHandler(newSession).HandleAsync(
            new SessionBoundContext(newSession),
            CreateLoginEnvelope("alice", "correctpassword1", "req-second"));

        // Simulate the stale disconnect cleanup from server.cs: it only
        // acts when the disconnecting session is still the active one.
        string username = oldSession.AuthenticatedUsername ?? "alice";
        bool staleCleanupApplies =
            _sessions.IsActive(oldSession, username) && _hub.Leave(oldSession);

        Assert.False(staleCleanupApplies);
        Assert.Same(newSession, _sessions.Get("alice"));
        Assert.Contains("alice", _hub.GetOnlineUsers());
    }

    [Fact]
    public async Task Login_ThenLogout_SessionRemovedFromBothRegistries()
    {
        var hasher = new PasswordHasher();
        var hashed = hasher.HashPassword("correctpassword1");
        _fakeAccounts.ExistingAccount = new AccountRecord(
            Id: 1, Username: "alice", NormalizedUsername: "ALICE",
            PasswordHash: hashed.Hash, PasswordSalt: hashed.Salt,
            PasswordIterations: hashed.Iterations);

        var session = new FakeChatSession("s1");
        await CreateHandler(session).HandleAsync(
            new SessionBoundContext(session),
            CreateLoginEnvelope("alice", "correctpassword1"));

        var logoutHandler = new TestableLogoutHandler(
            _hub, _sessions,
            _provider.GetRequiredService<
                Microsoft.Extensions.Logging.ILogger<LogoutMessageHandler>>(),
            session);

        var context = new FakeMessageContext();
        Assert.True(context.TrySetAuthenticated("alice"));
        await logoutHandler.HandleAsync(context, new ChatMessage
        {
            Version = ProtocolVersion.V1,
            Type = MessageTypes.AuthLogout,
            RequestId = "req-logout",
            Payload = JsonSerializer.SerializeToElement(new { })
        });

        // With the Part A fix, logout now reports hub=True, sessions=True.
        Assert.Null(_sessions.Get("alice"));
        Assert.DoesNotContain("alice", _hub.GetOnlineUsers());
        Assert.Equal(0, _sessions.Count);
    }

    [Fact]
    public async Task Login_PresenceList_ContainsAllAuthenticatedUsers()
    {
        var hasher = new PasswordHasher();
        var hashed = hasher.HashPassword("correctpassword1");
        _fakeAccounts.ExistingAccount = new AccountRecord(
            Id: 1, Username: "alice", NormalizedUsername: "ALICE",
            PasswordHash: hashed.Hash, PasswordSalt: hashed.Salt,
            PasswordIterations: hashed.Iterations);

        var aliceSession = new FakeChatSession("s-alice");
        await CreateHandler(aliceSession).HandleAsync(
            new SessionBoundContext(aliceSession),
            CreateLoginEnvelope("alice", "correctpassword1", "req-alice"));

        // A second, different account joins the hub directly (its own
        // login flow is covered above); presence must list both.
        var bobSession = new FakeChatSession("s-bob");
        bobSession.BindUsername("bob");
        Assert.Null(_hub.TryJoin(bobSession, "bob"));

        var carolSession = new FakeChatSession("s-carol");
        var carolContext = new SessionBoundContext(carolSession);
        await CreateHandler(carolSession).HandleAsync(
            carolContext,
            CreateLoginEnvelope("alice", "correctpassword1", "req-carol"));

        ChatMessage presenceList = Assert.Single(
            carolContext.Sent, m => m.Type == MessageTypes.PresenceList);
        var users = presenceList.Payload.GetProperty("users").EnumerateArray()
            .Select(u => u.GetString()).ToArray();

        Assert.Contains("alice", users);
        Assert.Contains("bob", users);
        Assert.Equal(2, users.Length);
    }

    private sealed class TestableLogoutHandler : LogoutMessageHandler
    {
        private readonly IChatSession _session;

        public TestableLogoutHandler(
            ChatHub hub, SessionManager sessions,
            Microsoft.Extensions.Logging.ILogger<LogoutMessageHandler> logger,
            IChatSession session)
            : base(hub, sessions, logger)
        {
            _session = session;
        }

        protected override IChatSession ResolveSession(IMessageContext context) =>
            _session;
    }
}
