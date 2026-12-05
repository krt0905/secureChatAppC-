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
/// M3-T1 logout handler tests. Pure in-memory: no TCP, no SslStream,
/// no TLS handshake, no PostgreSQL. Uses FakeMessageContext,
/// FakeChatSession and repository fakes.
///
/// NOTE on session resolution: LogoutMessageHandler.ResolveSession
/// requires a production MessageContext (it needs the real session for
/// hub/session-manager removal). These tests therefore build a real
/// MessageContext around a FakeChatSession via a test subclass —
/// see <see cref="TestableLogoutMessageHandler"/>.
/// </summary>
public class LogoutMessageHandlerTests : IDisposable
{
    private readonly ServiceProvider _provider;
    private readonly FakeAccountRepository _fakeAccounts;
    private readonly FakeMessageRepository _fakeMessages;
    private readonly ChatHub _hub;
    private readonly SessionManager _sessions;

    public LogoutMessageHandlerTests()
    {
        _fakeAccounts = new FakeAccountRepository();
        _fakeMessages = new FakeMessageRepository();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IAccountRepository>(_fakeAccounts);
        services.AddSingleton<IMessageRepository>(_fakeMessages);
        services.AddSingleton<PasswordHasher>();
        services.AddSingleton<AuthenticationService>();
        services.AddSingleton<ChatHub>();
        services.AddSingleton<SessionManager>();
        services.AddSingleton<ChatMessageHandler>();
        services.AddSingleton<LogoutMessageHandler>();

        _provider = services.BuildServiceProvider();
        _hub = _provider.GetRequiredService<ChatHub>();
        _sessions = _provider.GetRequiredService<SessionManager>();
    }

    public void Dispose() => _provider.Dispose();

    private LogoutMessageHandler CreateHandler() =>
        _provider.GetRequiredService<LogoutMessageHandler>();

    private static ChatMessage CreateEnvelope(string requestId = "req-logout-1") =>
        new()
        {
            Version = ProtocolVersion.V1,
            Type = MessageTypes.AuthLogout,
            RequestId = requestId,
            Payload = JsonSerializer.SerializeToElement(new { })
        };

    /// <summary>
    /// Test seam: overrides the protected session resolution to return
    /// an in-memory session instead of requiring a production
    /// MessageContext. The handler only needs an IChatSession reference
    /// for hub/session-manager bookkeeping.
    /// </summary>
    private sealed class TestableLogoutMessageHandler : LogoutMessageHandler
    {
        private readonly IChatSession _session;

        public TestableLogoutMessageHandler(
            ChatHub hub, SessionManager sessions,
            IChatSession session, Microsoft.Extensions.Logging.ILogger<LogoutMessageHandler> logger)
            : base(hub, sessions, logger)
        {
            _session = session;
        }

        protected override IChatSession ResolveSession(IMessageContext context) => _session;
    }

    private LogoutMessageHandler CreateHandler(IChatSession? session = null)
    {
        if (session is null)
            return _provider.GetRequiredService<LogoutMessageHandler>();

        return new TestableLogoutMessageHandler(
            _hub, _sessions, session,
            _provider.GetRequiredService<
                Microsoft.Extensions.Logging.ILogger<LogoutMessageHandler>>());
    }

    // ------------------------------------------------------------------
    // Successful logout
    // ------------------------------------------------------------------

    [Fact]
    public async Task Logout_AuthenticatedSession_SendsLoggedOutResult()
    {
        var session = new FakeChatSession("s1");
        var context = new FakeMessageContext();
        Assert.True(context.TrySetAuthenticated("alice"));

        var handler = CreateHandler(session);
        await handler.HandleAsync(context, CreateEnvelope());

        ChatMessage response = Assert.Single(context.Sent);
        Assert.Equal(MessageTypes.AuthResult, response.Type);
        Assert.Equal("req-logout-1", response.RequestId);
        Assert.True(response.Payload.GetProperty("success").GetBoolean());
        Assert.Equal("logged_out", response.Payload.GetProperty("code").GetString());
        Assert.Equal("alice", response.Payload.GetProperty("username").GetString());
    }

    [Fact]
    public async Task Logout_AuthenticatedSession_ClearsIdentity()
    {
        var session = new FakeChatSession("s1");
        var context = new FakeMessageContext();
        Assert.True(context.TrySetAuthenticated("alice"));

        var handler = CreateHandler(session);
        await handler.HandleAsync(context, CreateEnvelope());

        Assert.False(context.IsAuthenticated);
        Assert.Null(context.AuthenticatedUsername);
    }

    // ------------------------------------------------------------------
    // Unauthenticated logout
    // ------------------------------------------------------------------

    [Fact]
    public async Task Logout_Unauthenticated_SendsError()
    {
        var context = new FakeMessageContext();

        var handler = CreateHandler();
        await handler.HandleAsync(context, CreateEnvelope());

        ChatMessage response = Assert.Single(context.Sent);
        Assert.Equal(MessageTypes.Error, response.Type);
        Assert.Equal("req-logout-1", response.RequestId);
        Assert.Equal(
            "Authentication required.",
            response.Payload.GetProperty("message").GetString());
    }

    // ------------------------------------------------------------------
    // Repeated logout
    // ------------------------------------------------------------------

    [Fact]
    public async Task Logout_RepeatedLogout_SecondIsRejected()
    {
        var session = new FakeChatSession("s1");
        var context = new FakeMessageContext();
        Assert.True(context.TrySetAuthenticated("alice"));

        var handler = CreateHandler(session);

        await handler.HandleAsync(context, CreateEnvelope("req-1"));
        await handler.HandleAsync(context, CreateEnvelope("req-2"));

        Assert.Equal(2, context.Sent.Count);
        Assert.Equal(MessageTypes.AuthResult, context.Sent[0].Type);
        Assert.True(context.Sent[0].Payload.GetProperty("success").GetBoolean());

        Assert.Equal(MessageTypes.Error, context.Sent[1].Type);
        Assert.Equal(
            "Authentication required.",
            context.Sent[1].Payload.GetProperty("message").GetString());
    }

    // ------------------------------------------------------------------
    // Session invalidation: protected requests after logout
    // ------------------------------------------------------------------

    [Fact]
    public async Task Logout_SessionInvalidated_ProtectedRequestsRejected()
    {
        var session = new FakeChatSession("s1");
        var context = new FakeMessageContext();
        Assert.True(context.TrySetAuthenticated("alice"));

        var logout = CreateHandler(session);
        await logout.HandleAsync(context, CreateEnvelope());

        // A chat.send after logout must be rejected by its own handler.
        var chatHandler = _provider.GetRequiredService<ChatMessageHandler>();
        var chatEnvelope = new ChatMessage
        {
            Version = ProtocolVersion.V1,
            Type = MessageTypes.ChatSend,
            RequestId = "req-chat-1",
            Payload = JsonSerializer.SerializeToElement(new { text = "hello" })
        };

        await chatHandler.HandleAsync(context, chatEnvelope);

        ChatMessage error = context.Sent.Last();
        Assert.Equal(MessageTypes.Error, error.Type);
    }

    // ------------------------------------------------------------------
    // Presence consistency
    // ------------------------------------------------------------------

    [Fact]
    public async Task Logout_RemovesSessionFromHub_AndBroadcastsOffline()
    {
        var session = new FakeChatSession("s1");
        session.BindUsername("alice");
        Assert.Null(_hub.TryJoin(session, "alice")); // first join → no previous
        Assert.Contains("alice", _hub.GetOnlineUsers());

        var context = new FakeMessageContext();
        Assert.True(context.TrySetAuthenticated("alice"));

        var handler = CreateHandler(session);
        await handler.HandleAsync(context, CreateEnvelope());

        // Hub no longer lists the user.
        Assert.DoesNotContain("alice", _hub.GetOnlineUsers());

        // An offline presence.changed was broadcast (to remaining
        // sessions; with none left, the broadcast is a no-op but the
        // logout result is still delivered to the requester).
        ChatMessage response = Assert.Single(context.Sent);
        Assert.Equal(MessageTypes.AuthResult, response.Type);
    }

    [Fact]
    public async Task Logout_BroadcastsOfflineToOtherSessions()
    {
        var alice = new FakeChatSession("s-alice");
        alice.BindUsername("alice");
        Assert.Null(_hub.TryJoin(alice, "alice"));

        var bob = new FakeChatSession("s-bob");
        bob.BindUsername("bob");
        Assert.Null(_hub.TryJoin(bob, "bob"));

        var context = new FakeMessageContext();
        Assert.True(context.TrySetAuthenticated("alice"));

        var handler = CreateHandler(alice);
        await handler.HandleAsync(context, CreateEnvelope());

        // Bob must have received presence.changed {alice, online=false}.
        ChatMessage presence = Assert.Single(bob.Sent);
        Assert.Equal(MessageTypes.PresenceChanged, presence.Type);
        Assert.Equal("alice", presence.Payload.GetProperty("username").GetString());
        Assert.False(presence.Payload.GetProperty("online").GetBoolean());
    }

    // ------------------------------------------------------------------
    // Stale session cannot revoke a newer replacement session
    // ------------------------------------------------------------------

    [Fact]
    public async Task Logout_StaleSession_DoesNotRevokeNewerSession()
    {
        // Session A logs in as alice.
        var sessionA = new FakeChatSession("s-A");
        sessionA.BindUsername("alice");
        Assert.Null(_hub.TryJoin(sessionA, "alice"));

        // Session B replaces A (new login, AUTH-09). In production the
        // auth handler sets the identity BEFORE the hub join, so the
        // replacement session is authenticated.
        var sessionB = new FakeChatSession("s-B");
        sessionB.BindUsername("alice");
        Assert.True(sessionB.TrySetAuthenticated("alice"));
        IChatSession? previous = _hub.TryJoin(sessionB, "alice");
        Assert.Same(sessionA, previous);

        // A stale logout arrives on session A's context (A was already
        // revoked by the replacement, so its identity is cleared —
        // simulate the stale request by re-authenticating the fake
        // context to reach the handler body, as a racing request would).
        var staleContext = new FakeMessageContext();
        Assert.True(staleContext.TrySetAuthenticated("alice"));

        var handler = CreateHandler(sessionA);
        await handler.HandleAsync(staleContext, CreateEnvelope());

        // The NEW session B must still be the active one in the hub:
        // alice remains online and session B was not revoked or closed.
        Assert.Contains("alice", _hub.GetOnlineUsers());
        Assert.False(sessionB.Disposed);
        Assert.True(sessionB.IsAuthenticated);

        // The stale context itself was logged out (its own identity
        // cleared), but no offline broadcast was sent for alice because
        // the hub removal was refused (session A is not registered).
        Assert.False(staleContext.IsAuthenticated);
        ChatMessage response = Assert.Single(staleContext.Sent);
        Assert.Equal(MessageTypes.AuthResult, response.Type);
    }

    [Fact]
    public async Task Logout_StaleSession_PresenceStaysOnline()
    {
        var sessionA = new FakeChatSession("s-A");
        sessionA.BindUsername("alice");
        Assert.Null(_hub.TryJoin(sessionA, "alice"));

        var bob = new FakeChatSession("s-bob");
        bob.BindUsername("bob");
        Assert.Null(_hub.TryJoin(bob, "bob"));

        var sessionB = new FakeChatSession("s-B");
        sessionB.BindUsername("alice");
        Assert.Same(sessionA, _hub.TryJoin(sessionB, "alice"));

        var staleContext = new FakeMessageContext();
        Assert.True(staleContext.TrySetAuthenticated("alice"));

        var handler = CreateHandler(sessionA);
        await handler.HandleAsync(staleContext, CreateEnvelope());

        // Bob must NOT receive an offline broadcast for alice — she is
        // still online under session B.
        Assert.Empty(bob.Sent);
        Assert.Contains("alice", _hub.GetOnlineUsers());
    }

    // ------------------------------------------------------------------
    // SessionManager consistency
    // ------------------------------------------------------------------

    [Fact]
    public async Task Logout_RemovesSessionFromSessionManager()
    {
        var session = new FakeChatSession("s1");
        session.BindUsername("alice");
        _sessions.Replace(session, "alice");
        Assert.True(_sessions.IsActive(session, "alice"));

        var context = new FakeMessageContext();
        Assert.True(context.TrySetAuthenticated("alice"));

        var handler = CreateHandler(session);
        await handler.HandleAsync(context, CreateEnvelope());

        Assert.False(_sessions.IsActive(session, "alice"));
        Assert.Null(_sessions.Get("alice"));
    }

    [Fact]
    public async Task Logout_StaleSession_SessionManagerKeepsNewerSession()
    {
        var sessionA = new FakeChatSession("s-A");
        _sessions.Replace(sessionA, "alice");

        var sessionB = new FakeChatSession("s-B");
        _sessions.Replace(sessionB, "alice");

        var staleContext = new FakeMessageContext();
        Assert.True(staleContext.TrySetAuthenticated("alice"));

        var handler = CreateHandler(sessionA);
        await handler.HandleAsync(staleContext, CreateEnvelope());

        // Session B remains the active registered session.
        Assert.True(_sessions.IsActive(sessionB, "alice"));
        Assert.False(_sessions.IsActive(sessionA, "alice"));
    }

    // ------------------------------------------------------------------
    // RequestId correlation
    // ------------------------------------------------------------------

    [Fact]
    public async Task Logout_EchoesRequestId()
    {
        var session = new FakeChatSession("s1");
        var context = new FakeMessageContext();
        Assert.True(context.TrySetAuthenticated("alice"));

        var handler = CreateHandler(session);
        await handler.HandleAsync(context, CreateEnvelope("req-abc-123"));

        ChatMessage response = Assert.Single(context.Sent);
        Assert.Equal("req-abc-123", response.RequestId);
    }

    [Fact]
    public async Task Logout_Unauthenticated_EchoesRequestIdInError()
    {
        var context = new FakeMessageContext();

        var handler = CreateHandler();
        await handler.HandleAsync(context, CreateEnvelope("req-err-42"));

        ChatMessage response = Assert.Single(context.Sent);
        Assert.Equal("req-err-42", response.RequestId);
    }
}
