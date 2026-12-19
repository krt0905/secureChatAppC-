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
/// M4-T6 handler tests for conversations.list (P0 MSG-03). Pure
/// in-memory — no TCP, no TLS, no PostgreSQL. Covers: unauthorized,
/// unknown caller, empty list, rows with and without messages,
/// ordering by recent activity, RequestId correlation and dispatcher
/// routing. Participant filtering and non-participant isolation are
/// enforced by the repository (covered by the PostgreSQL integration
/// tests); here the fake returns only the caller's own rows.
/// </summary>
public class ConversationsListHandlerTests : IDisposable
{
    private readonly ServiceProvider _provider;
    private readonly FakeListConversationRepository _conversations = new();
    private readonly FakeListAccountRepository _accounts = new();

    public ConversationsListHandlerTests()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConversationRepository>(_conversations);
        services.AddSingleton<IAccountRepository>(_accounts);
        services.AddSingleton<ConversationsListHandler>();
        // Mirror ServerServiceConfig: the dispatcher resolves
        // IEnumerable<IMessageHandler>, so each handler must also be
        // registered under the interface.
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<ConversationsListHandler>());
        services.AddSingleton<MessageDispatcher>();

        _provider = services.BuildServiceProvider();
    }

    public void Dispose() => _provider.Dispose();

    private MessageDispatcher Dispatcher =>
        _provider.GetRequiredService<MessageDispatcher>();

    private static ChatMessage CreateEnvelope(
        string type, object payload, string requestId = "req-1") =>
        new()
        {
            Version = ProtocolVersion.V1,
            Type = type,
            RequestId = requestId,
            Payload = JsonSerializer.SerializeToElement(payload)
        };

    private static Contracts.ConversationsListResult? ReadListResult(
        FakeMessageContext context)
    {
        ChatMessage? sent = context.SingleSent();

        if (sent is null || sent.Type != MessageTypes.ConversationsListResult)
            return null;

        return sent.GetPayload<Contracts.ConversationsListResult>();
    }

    private void SeedCaller(string username = "alice", long id = 1)
    {
        _accounts.Accounts[username] = new AccountRecord(
            id, username, username.ToUpperInvariant(), [], [], 600_000);
    }

    // ------------------------------------------------------------------
    // Authorization
    // ------------------------------------------------------------------

    [Fact]
    public async Task List_Unauthenticated_Rejects()
    {
        var context = new FakeMessageContext();

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.ConversationsList,
                new Contracts.ConversationsListRequest()));

        Assert.True(handled);

        var result = ReadListResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.PrivateStatus.Unauthorized, result.ErrorCode);
        Assert.Empty(result.Conversations);
    }

    [Fact]
    public async Task List_UnknownCaller_Rejects()
    {
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("ghost");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.ConversationsList,
                new Contracts.ConversationsListRequest()));

        Assert.True(handled);

        var result = ReadListResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.PrivateStatus.Unauthorized, result.ErrorCode);
    }

    // ------------------------------------------------------------------
    // List content
    // ------------------------------------------------------------------

    [Fact]
    public async Task List_Empty_ReturnsSuccessWithNoRows()
    {
        SeedCaller();
        _conversations.ListResult = [];

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.ConversationsList,
                new Contracts.ConversationsListRequest()));

        Assert.True(handled);

        var result = ReadListResult(context);
        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.Equal(Contracts.PrivateStatus.Ok, result.ErrorCode);
        Assert.Empty(result.Conversations);
    }

    [Fact]
    public async Task List_WithMessages_ReturnsRowsWithPreviewAndTimestamp()
    {
        SeedCaller();
        DateTimeOffset last = DateTimeOffset.UtcNow.AddMinutes(-5);
        _conversations.ListResult =
        [
            new ConversationSummary(
                10, 2, "bob", "Bob Display", "avatars/bob.png",
                "hello there", last)
        ];

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.ConversationsList,
                new Contracts.ConversationsListRequest()));

        Assert.True(handled);

        var result = ReadListResult(context);
        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.Single(result.Conversations);

        var row = result.Conversations[0];
        Assert.Equal(10, row.ConversationId);
        Assert.Equal("bob", row.OtherUsername);
        Assert.Equal("Bob Display", row.OtherDisplayName);
        Assert.Equal("avatars/bob.png", row.AvatarPath);
        Assert.Equal("hello there", row.LastMessagePreview);
        Assert.Equal(last, row.LastMessageAtUtc);
    }

    [Fact]
    public async Task List_ConversationWithoutMessages_StillListed()
    {
        SeedCaller();
        _conversations.ListResult =
        [
            new ConversationSummary(
                11, 3, "carol", "carol", null, null, null)
        ];

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.ConversationsList,
                new Contracts.ConversationsListRequest()));

        Assert.True(handled);

        var result = ReadListResult(context);
        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.Single(result.Conversations);

        var row = result.Conversations[0];
        Assert.Equal(11, row.ConversationId);
        Assert.Equal("carol", row.OtherUsername);
        Assert.Null(row.LastMessagePreview);
        Assert.Null(row.LastMessageAtUtc);
    }

    [Fact]
    public async Task List_PreservesRepositoryOrder()
    {
        // The handler does NOT re-sort: ordering (most recent activity
        // first) is the repository's responsibility and is verified
        // against PostgreSQL in ConversationListIntegrationTests.
        // Here we assert the handler forwards rows unchanged.
        SeedCaller();
        DateTimeOffset older = DateTimeOffset.UtcNow.AddHours(-2);
        DateTimeOffset newer = DateTimeOffset.UtcNow.AddMinutes(-1);
        _conversations.ListResult =
        [
            new ConversationSummary(21, 3, "carol", "carol", null, "newer", newer),
            new ConversationSummary(20, 2, "bob", "bob", null, "older", older)
        ];

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.ConversationsList,
                new Contracts.ConversationsListRequest()));

        Assert.True(handled);

        var result = ReadListResult(context);
        Assert.NotNull(result);
        Assert.Equal(2, result!.Conversations.Count);
        Assert.Equal(21, result.Conversations[0].ConversationId);
        Assert.Equal(20, result.Conversations[1].ConversationId);
    }

    // ------------------------------------------------------------------
    // Correlation & routing
    // ------------------------------------------------------------------

    [Fact]
    public async Task List_Response_PreservesEnvelopeRequestId()
    {
        SeedCaller();
        _conversations.ListResult = [];

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.ConversationsList,
                new Contracts.ConversationsListRequest(),
                requestId: "corr-m4t6-1"));

        Assert.True(handled);

        ChatMessage? sent = context.SingleSent();
        Assert.NotNull(sent);
        Assert.Equal(MessageTypes.ConversationsListResult, sent!.Type);
        Assert.Equal("corr-m4t6-1", sent.RequestId);
    }

    [Fact]
    public async Task Dispatcher_RoutesConversationsList_ToHandler()
    {
        var handler = _provider.GetRequiredService<ConversationsListHandler>();

        Assert.Equal(MessageTypes.ConversationsList, handler.MessageType);
        Assert.Same(handler, Dispatcher.FindHandler(MessageTypes.ConversationsList));
        Assert.Null(Dispatcher.FindHandler("conversations.unknown"));
    }

    [Fact]
    public async Task List_RepositoryFailure_ReturnsUnavailable()
    {
        SeedCaller();
        _conversations.ThrowOnList = true;

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.ConversationsList,
                new Contracts.ConversationsListRequest()));

        Assert.True(handled);

        var result = ReadListResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.PrivateStatus.Unavailable, result.ErrorCode);
        Assert.Empty(result.Conversations);
    }

    // ------------------------------------------------------------------
    // In-memory fakes
    // ------------------------------------------------------------------

    /// <summary>IConversationRepository fake with only the members the
    /// conversations.list handler uses; other members throw (unused).</summary>
    private sealed class FakeListConversationRepository : IConversationRepository
    {
        public IReadOnlyList<ConversationSummary> ListResult { get; set; } = [];

        public bool ThrowOnList { get; set; }

        public List<long> ListCalls { get; } = new();

        public Task<(PrivateConversationStatus, PrivateConversation?)> FindOrCreatePrivateAsync(
            long userA, long userB, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<PrivateConversation?> FindPrivateAsync(
            long userA, long userB, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<PrivateConversation?> FindPrivateByIdAsync(
            long conversationId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<bool> IsParticipantAsync(
            long conversationId, long accountId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<string?> GetOtherMemberUsernameAsync(
            long conversationId, long accountId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<ConversationSummary>> ListPrivateConversationsAsync(
            long accountId, CancellationToken cancellationToken = default)
        {
            if (ThrowOnList)
                throw new Npgsql.NpgsqlException();

            ListCalls.Add(accountId);
            return Task.FromResult(ListResult);
        }

        public Task<AttachmentMessageScope?> FindAttachmentMessageScopeAsync(
            long messageId, CancellationToken cancellationToken = default)
            => Task.FromResult<AttachmentMessageScope?>(null);

        public Task<bool> HideConversationAsync(
            long conversationId, long accountId, CancellationToken cancellationToken = default)
            => Task.FromResult(true);

        public Task<long?> GetHideBoundaryAsync(
            long conversationId, long accountId, CancellationToken cancellationToken = default)
            => Task.FromResult<long?>(null);

        public Task<bool> IsMessageHiddenForUserAsync(
            long messageId, long accountId, CancellationToken cancellationToken = default)
            => Task.FromResult(false);
    }

    /// <summary>Dictionary-backed IAccountRepository fake.</summary>
    private sealed class FakeListAccountRepository : IAccountRepository
    {
        public Dictionary<string, AccountRecord> Accounts { get; } =
            new(StringComparer.OrdinalIgnoreCase);

        public Task<bool> RegisterAsync(
            string username, string password, PasswordHasher hasher,
            CancellationToken cancellationToken = default)
            => Task.FromResult(true);

        public Task<AccountRecord?> FindByUsernameAsync(
            string username, CancellationToken cancellationToken = default)
            => Task.FromResult(Accounts.TryGetValue(username, out var a) ? a : null);
    }
}
