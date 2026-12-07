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
/// M1-T3 handler unit tests. Pure in-memory: no TCP, no SslStream, no
/// TLS handshake, no PostgreSQL. Uses FakeMessageContext (records sent
/// envelopes) and repository fakes.
/// </summary>
public class MessageHandlerTests : IDisposable
{
    private readonly ServiceProvider _provider;
    private readonly FakeAccountRepository _fakeAccounts;
    private readonly FakeMessageRepository _fakeMessages;

    public MessageHandlerTests()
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
        services.AddSingleton<LoginRateLimiter>();
        services.AddSingleton<AuthMessageHandler>();
        services.AddSingleton<ChatMessageHandler>();
        services.AddSingleton<HistoryMessageHandler>();

        _provider = services.BuildServiceProvider();
    }

    public void Dispose() => _provider.Dispose();

    private static ChatMessage CreateEnvelope(string type, object payload) =>
        new()
        {
            Version = ProtocolVersion.V1,
            Type = type,
            RequestId = "req-1",
            Payload = JsonSerializer.SerializeToElement(payload)
        };

    // ------------------------------------------------------------------
    // AuthMessageHandler
    // ------------------------------------------------------------------

    [Fact]
    public async Task AuthHandler_MissingPassword_SendsInvalidRequest()
    {
        var handler = _provider.GetRequiredService<AuthMessageHandler>();
        var context = new FakeMessageContext();

        var envelope = CreateEnvelope(
            MessageTypes.AuthLogin, new { username = "alice" });

        await handler.HandleAsync(context, envelope);

        ChatMessage response = Assert.Single(context.Sent);
        Assert.Equal(MessageTypes.AuthResult, response.Type);
        Assert.Equal("invalid_request", response.Payload.GetProperty("code").GetString());
        Assert.Equal(0, _fakeAccounts.RegisterCallCount);
    }

    [Fact]
    public async Task AuthHandler_AlreadyAuthenticated_SendsAlreadyAuthenticated()
    {
        var handler = _provider.GetRequiredService<AuthMessageHandler>();
        var context = new FakeMessageContext();
        Assert.True(context.TrySetAuthenticated("alice"));

        var envelope = CreateEnvelope(
            MessageTypes.AuthLogin, new { username = "alice", password = "secret" });

        await handler.HandleAsync(context, envelope);

        ChatMessage response = Assert.Single(context.Sent);
        Assert.Equal("already_authenticated",
            response.Payload.GetProperty("code").GetString());
        Assert.Equal(0, _fakeAccounts.RegisterCallCount);
    }

    [Fact]
    public async Task AuthHandler_EmptyUsername_SendsInvalidRequest()
    {
        var handler = _provider.GetRequiredService<AuthMessageHandler>();
        var context = new FakeMessageContext();

        var envelope = CreateEnvelope(
            MessageTypes.AuthLogin, new { username = "", password = "secret" });

        await handler.HandleAsync(context, envelope);

        ChatMessage response = Assert.Single(context.Sent);
        Assert.Equal("invalid_request",
            response.Payload.GetProperty("code").GetString());
        Assert.Equal(0, _fakeAccounts.RegisterCallCount);
    }

    [Fact]
    public async Task AuthHandler_RegisterSuccess_DelegatesToRepository()
    {
        var handler = _provider.GetRequiredService<AuthMessageHandler>();
        _fakeAccounts.OnRegister = (_, _) => true;
        var context = new FakeMessageContext();

        var envelope = CreateEnvelope(
            MessageTypes.AuthRegister, new { username = "alice", password = "longpassword1" });

        await handler.HandleAsync(context, envelope);

        ChatMessage response = Assert.Single(context.Sent);
        Assert.Equal("registered", response.Payload.GetProperty("code").GetString());
        Assert.True(response.Payload.GetProperty("success").GetBoolean());
        Assert.Equal(1, _fakeAccounts.RegisterCallCount);
    }

    [Fact]
    public async Task AuthHandler_RegisterUsernameTaken_SendsFailure()
    {
        var handler = _provider.GetRequiredService<AuthMessageHandler>();
        _fakeAccounts.OnRegister = (_, _) => false;
        var context = new FakeMessageContext();

        var envelope = CreateEnvelope(
            MessageTypes.AuthRegister, new { username = "alice", password = "longpassword1" });

        await handler.HandleAsync(context, envelope);

        ChatMessage response = Assert.Single(context.Sent);
        Assert.Equal("username_taken", response.Payload.GetProperty("code").GetString());
        Assert.False(response.Payload.GetProperty("success").GetBoolean());
    }

    [Fact]
    public async Task AuthHandler_LoginUnknownUser_SendsInvalidCredentials()
    {
        var handler = _provider.GetRequiredService<AuthMessageHandler>();
        _fakeAccounts.ExistingAccount = null;
        var context = new FakeMessageContext();

        var envelope = CreateEnvelope(
            MessageTypes.AuthLogin, new { username = "ghost", password = "longpassword1" });

        await handler.HandleAsync(context, envelope);

        ChatMessage response = Assert.Single(context.Sent);
        Assert.Equal("invalid_credentials",
            response.Payload.GetProperty("code").GetString());
    }

    [Fact]
    public async Task AuthHandler_LoginWrongPassword_SendsInvalidCredentials()
    {
        var handler = _provider.GetRequiredService<AuthMessageHandler>();

        // Real PasswordHasher: hash a different password than the one presented.
        var hasher = new PasswordHasher();
        var hashed = hasher.HashPassword("correctpassword1");

        _fakeAccounts.ExistingAccount = new AccountRecord(
            Id: 1,
            Username: "alice",
            NormalizedUsername: "ALICE",
            PasswordHash: hashed.Hash,
            PasswordSalt: hashed.Salt,
            PasswordIterations: hashed.Iterations);

        var context = new FakeMessageContext();

        var envelope = CreateEnvelope(
            MessageTypes.AuthLogin, new { username = "alice", password = "wrongpassword1" });

        await handler.HandleAsync(context, envelope);

        ChatMessage response = Assert.Single(context.Sent);
        Assert.Equal("invalid_credentials",
            response.Payload.GetProperty("code").GetString());
    }

    // ------------------------------------------------------------------
    // ChatMessageHandler
    // ------------------------------------------------------------------

    [Fact]
    public async Task ChatHandler_NotAuthenticated_SendsAuthRequired()
    {
        var handler = _provider.GetRequiredService<ChatMessageHandler>();
        var context = new FakeMessageContext();

        var envelope = CreateEnvelope(
            MessageTypes.ChatSend, new { text = "hello" });

        await handler.HandleAsync(context, envelope);

        ChatMessage response = Assert.Single(context.Sent);
        Assert.Equal(MessageTypes.Error, response.Type);
        Assert.Equal("Authentication required.",
            response.Payload.GetProperty("message").GetString());
        Assert.Empty(_fakeMessages.SavedCalls);
    }

    [Fact]
    public async Task ChatHandler_MissingText_SendsTextRequired()
    {
        var handler = _provider.GetRequiredService<ChatMessageHandler>();
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        var envelope = CreateEnvelope(
            MessageTypes.ChatSend, new { notText = "hello" });

        await handler.HandleAsync(context, envelope);

        ChatMessage response = Assert.Single(context.Sent);
        Assert.Equal("Text is required.",
            response.Payload.GetProperty("message").GetString());
        Assert.Empty(_fakeMessages.SavedCalls);
    }

    [Fact]
    public async Task ChatHandler_EmptyText_SendsLengthError()
    {
        var handler = _provider.GetRequiredService<ChatMessageHandler>();
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        var envelope = CreateEnvelope(
            MessageTypes.ChatSend, new { text = "   " });

        await handler.HandleAsync(context, envelope);

        ChatMessage response = Assert.Single(context.Sent);
        Assert.Contains("1 to 4000",
            response.Payload.GetProperty("message").GetString());
        Assert.Empty(_fakeMessages.SavedCalls);
    }

    [Fact]
    public async Task ChatHandler_TextTooLong_SendsLengthError()
    {
        var handler = _provider.GetRequiredService<ChatMessageHandler>();
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        var envelope = CreateEnvelope(
            MessageTypes.ChatSend, new { text = new string('x', 4001) });

        await handler.HandleAsync(context, envelope);

        ChatMessage response = Assert.Single(context.Sent);
        Assert.Contains("1 to 4000",
            response.Payload.GetProperty("message").GetString());
        Assert.Empty(_fakeMessages.SavedCalls);
    }

    [Fact]
    public async Task ChatHandler_SaveFails_SendsGenericError()
    {
        var handler = _provider.GetRequiredService<ChatMessageHandler>();
        _fakeMessages.ThrowOnSave = true;
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        var envelope = CreateEnvelope(
            MessageTypes.ChatSend, new { text = "hello" });

        await handler.HandleAsync(context, envelope);

        ChatMessage response = Assert.Single(context.Sent);
        Assert.Equal(MessageTypes.Error, response.Type);
        Assert.Equal("Could not save message. Please try again.",
            response.Payload.GetProperty("message").GetString());
    }

    [Fact]
    public async Task ChatHandler_SaveReturnsNull_SendsSenderAccountError()
    {
        var handler = _provider.GetRequiredService<ChatMessageHandler>();
        _fakeMessages.SavedResult = null;
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        var envelope = CreateEnvelope(
            MessageTypes.ChatSend, new { text = "hello" });

        await handler.HandleAsync(context, envelope);

        ChatMessage response = Assert.Single(context.Sent);
        Assert.Equal("Could not find the sender account.",
            response.Payload.GetProperty("message").GetString());
    }

    [Fact]
    public async Task ChatHandler_SaveSucceeds_SavesThenSendsNoError()
    {
        var handler = _provider.GetRequiredService<ChatMessageHandler>();

        var savedAt = new DateTimeOffset(2026, 12, 4, 10, 0, 0, TimeSpan.Zero);
        _fakeMessages.SavedResult = new SavedMessage(
            Id: 42, SenderAccountId: 1, Sender: "alice",
            Text: "hello", CreatedAt: savedAt);

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        var envelope = CreateEnvelope(
            MessageTypes.ChatSend, new { text = "hello" });

        await handler.HandleAsync(context, envelope);

        // Save happened exactly once, with the authenticated sender.
        Assert.Single(_fakeMessages.SavedCalls);
        Assert.Equal(("alice", "hello"), _fakeMessages.SavedCalls[0]);

        // Save-then-broadcast: success path sends no error to the sender.
        // (Delivery to other joined sessions is a TLS integration concern
        // and is covered separately — see M1_T3_REPORT.md.)
        Assert.Empty(context.Sent);
    }

    // ------------------------------------------------------------------
    // HistoryMessageHandler
    // ------------------------------------------------------------------

    [Fact]
    public async Task HistoryHandler_NotAuthenticated_SendsAuthRequired()
    {
        var handler = _provider.GetRequiredService<HistoryMessageHandler>();
        var context = new FakeMessageContext();

        var envelope = CreateEnvelope(
            MessageTypes.HistoryGet, new { limit = 10 });

        await handler.HandleAsync(context, envelope);

        ChatMessage response = Assert.Single(context.Sent);
        Assert.Equal("Authentication required.",
            response.Payload.GetProperty("message").GetString());
        Assert.Empty(_fakeMessages.HistoryCalls);
    }

    [Fact]
    public async Task HistoryHandler_InvalidLimit_SendsLimitError()
    {
        var handler = _provider.GetRequiredService<HistoryMessageHandler>();
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        var envelope = CreateEnvelope(
            MessageTypes.HistoryGet, new { limit = 0 });

        await handler.HandleAsync(context, envelope);

        ChatMessage response = Assert.Single(context.Sent);
        Assert.Contains("positive integer",
            response.Payload.GetProperty("message").GetString());
        Assert.Empty(_fakeMessages.HistoryCalls);
    }

    [Fact]
    public async Task HistoryHandler_InvalidBeforeId_SendsBeforeIdError()
    {
        var handler = _provider.GetRequiredService<HistoryMessageHandler>();
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        var envelope = CreateEnvelope(
            MessageTypes.HistoryGet, new { limit = 10, beforeId = -5 });

        await handler.HandleAsync(context, envelope);

        ChatMessage response = Assert.Single(context.Sent);
        Assert.Contains("beforeId",
            response.Payload.GetProperty("message").GetString());
        Assert.Empty(_fakeMessages.HistoryCalls);
    }

    [Fact]
    public async Task HistoryHandler_ValidRequest_CallsRepositoryWithClampedLimit()
    {
        var handler = _provider.GetRequiredService<HistoryMessageHandler>();
        _fakeMessages.HistoryResult = new List<SavedMessage>();
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        var envelope = CreateEnvelope(
            MessageTypes.HistoryGet, new { limit = 500 });

        await handler.HandleAsync(context, envelope);

        // Limit clamped to 50.
        Assert.Single(_fakeMessages.HistoryCalls);
        Assert.Equal((null, 50), _fakeMessages.HistoryCalls[0]);

        ChatMessage response = Assert.Single(context.Sent);
        Assert.Equal(MessageTypes.HistoryResult, response.Type);
        Assert.False(response.Payload.GetProperty("hasMore").GetBoolean());
    }

    [Fact]
    public async Task HistoryHandler_MoreRowsThanLimit_DropsOldestAndSetsHasMore()
    {
        var handler = _provider.GetRequiredService<HistoryMessageHandler>();

        // M4-T5.2: the repository owns the limit+1 probe and drops the
        // extra row itself; the fake simulates that contract by
        // returning exactly one page plus HasMore=true.
        var rows = Enumerable.Range(2, 50)
            .Select(i => new SavedMessage(i, 1, "alice", $"msg-{i}",
                DateTimeOffset.UtcNow))
            .ToList();
        _fakeMessages.HistoryResult = rows;
        _fakeMessages.HistoryHasMore = true;

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        var envelope = CreateEnvelope(
            MessageTypes.HistoryGet, new { limit = 50 });

        await handler.HandleAsync(context, envelope);

        ChatMessage response = Assert.Single(context.Sent);
        Assert.True(response.Payload.GetProperty("hasMore").GetBoolean());

        var messages = response.Payload.GetProperty("messages");
        Assert.Equal(50, messages.GetArrayLength());

        // Page passed through unchanged: oldest (id 2) first, newest (id 51) last.
        Assert.Equal(2, messages[0].GetProperty("messageId").GetInt64());
        Assert.Equal(51, messages[49].GetProperty("messageId").GetInt64());
    }

    [Fact]
    public async Task HistoryHandler_ExactlyFullFinalPage_HasMoreFromRepository()
    {
        // M4-T5.2 regression: hasMore is the repository's limit+1 probe
        // result, NOT page fullness — an exactly-full final page must
        // report hasMore=false.
        var handler = _provider.GetRequiredService<HistoryMessageHandler>();

        var rows = Enumerable.Range(1, 4)
            .Select(i => new SavedMessage(i, 1, "alice", $"msg-{i}",
                DateTimeOffset.UtcNow))
            .ToList();
        _fakeMessages.HistoryResult = rows;
        _fakeMessages.HistoryHasMore = false; // repository probe found no extra row

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        var envelope = CreateEnvelope(
            MessageTypes.HistoryGet, new { limit = 4 });

        await handler.HandleAsync(context, envelope);

        ChatMessage response = Assert.Single(context.Sent);
        Assert.False(response.Payload.GetProperty("hasMore").GetBoolean());
        Assert.Equal(4, response.Payload.GetProperty("messages").GetArrayLength());
    }

    [Fact]
    public async Task HistoryHandler_RepositoryThrows_SendsGenericError()
    {
        var handler = _provider.GetRequiredService<HistoryMessageHandler>();
        _fakeMessages.ThrowOnGetHistory = true;
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        var envelope = CreateEnvelope(
            MessageTypes.HistoryGet, new { limit = 10 });

        await handler.HandleAsync(context, envelope);

        ChatMessage response = Assert.Single(context.Sent);
        Assert.Equal(MessageTypes.Error, response.Type);
        Assert.Equal("Could not load chat history. Please try again.",
            response.Payload.GetProperty("message").GetString());
    }

    [Fact]
    public void HandlerBase_TryGetPayload_MissingRequiredField_BindsDefault()
    {
        var envelope = CreateEnvelope(
            MessageTypes.AuthLogin, new { username = "alice" });

        var dto = envelope.GetPayload<Contracts.AuthRequest>();

        Assert.NotNull(dto);
        Assert.Null(dto.Password); // .NET 8 binds missing to default
    }
}
