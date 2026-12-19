using System.Text.Json;
using Chat.Protocol;
using Chat.Server;
using Chat.Server.Core;
using Chat.Server.Core.Auth;
using Chat.Server.Core.Friends;
using Chat.Server.Core.Profiles;
using Chat.Server.Handlers;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Chat.Server.Tests;

/// <summary>
/// M4-T5 handler tests for private messaging (P0 MSG-01/02). Pure
/// in-memory — no TCP, no TLS, no PostgreSQL. Covers the P0 business
/// rules: unauthorized, invalid payload/text, self-message, unknown
/// recipient, the approved BIDIRECTIONAL blocking policy (either user
/// blocking the other rejects the send, for both address forms),
/// find-or-create, save-then-ACK, idempotent operationId, online
/// forwarding, offline recipient, history authorization and keyset
/// pagination.
/// </summary>
public class PrivateMessageHandlerTests : IDisposable
{
    private readonly ServiceProvider _provider;
    private readonly FakeConversationRepository _conversations = new();
    private readonly FakeMessageRepository _messages = new();
    private readonly FakePrivateAccountRepository _accounts = new();
    private readonly FakePrivateFriendRepository _friends = new();
    private readonly FakeUserProfileRepository _profiles = new();
    private readonly SessionManager _sessions = new();

    public PrivateMessageHandlerTests()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConversationRepository>(_conversations);
        services.AddSingleton<IMessageRepository>(_messages);
        services.AddSingleton<IAccountRepository>(_accounts);
        services.AddSingleton<IFriendRepository>(_friends);
        // Username privacy (P0): the send handler resolves the
        // sender's display name for push events.
        services.AddSingleton<IUserProfileRepository>(_profiles);
        services.AddSingleton(_sessions);
        services.AddSingleton<PrivateMessageHandler>();
        services.AddSingleton<PrivateHistoryHandler>();
        // Mirror ServerServiceConfig: the dispatcher resolves
        // IEnumerable<IMessageHandler>, so each handler must also be
        // registered under the interface.
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<PrivateMessageHandler>());
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<PrivateHistoryHandler>());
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

    private static Contracts.PrivateSendResult? ReadSendResult(
        FakeMessageContext context)
    {
        ChatMessage? sent = context.SingleSent();

        if (sent is null || sent.Type != MessageTypes.PrivateResult)
            return null;

        return sent.GetPayload<Contracts.PrivateSendResult>();
    }

    private static Contracts.PrivateHistoryResult? ReadHistoryResult(
        FakeMessageContext context)
    {
        ChatMessage? sent = context.SingleSent();

        if (sent is null || sent.Type != MessageTypes.PrivateHistoryResult)
            return null;

        return sent.GetPayload<Contracts.PrivateHistoryResult>();
    }

    private void SeedSender(string username = "alice", long id = 1)
    {
        _accounts.Accounts[username] = new AccountRecord(
            id, username, username.ToUpperInvariant(), [], [], 600_000);
    }

    // ------------------------------------------------------------------
    // private.send — authorization & validation
    // ------------------------------------------------------------------

    [Fact]
    public async Task Send_Unauthenticated_Rejects()
    {
        var context = new FakeMessageContext();

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.PrivateSend,
                new Contracts.PrivateSendRequest(null, "bob", Guid.NewGuid(), "hi")));

        Assert.True(handled);

        var result = ReadSendResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.PrivateStatus.Unauthorized, result.ErrorCode);
    }

    [Fact]
    public async Task Send_MissingText_Rejects()
    {
        SeedSender();
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.PrivateSend,
                new Contracts.PrivateSendRequest(null, "bob", Guid.NewGuid(), "")));

        Assert.True(handled);

        var result = ReadSendResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.PrivateStatus.InvalidText, result.ErrorCode);
    }

    [Fact]
    public async Task Send_TextOver4000_Rejects()
    {
        SeedSender();
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.PrivateSend,
                new Contracts.PrivateSendRequest(
                    null, "bob", Guid.NewGuid(), new string('x', 4001))));

        Assert.True(handled);

        var result = ReadSendResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.PrivateStatus.InvalidText, result.ErrorCode);
    }

    [Fact]
    public async Task Send_EmptyOperationId_Rejects()
    {
        SeedSender();
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.PrivateSend,
                new Contracts.PrivateSendRequest(null, "bob", Guid.Empty, "hi")));

        Assert.True(handled);

        var result = ReadSendResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.PrivateStatus.InvalidRequest, result.ErrorCode);
    }

    [Fact]
    public async Task Send_NoAddressForm_Rejects()
    {
        SeedSender();
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.PrivateSend,
                new Contracts.PrivateSendRequest(null, null, Guid.NewGuid(), "hi")));

        Assert.True(handled);

        var result = ReadSendResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.PrivateStatus.InvalidRequest, result.ErrorCode);
    }

    [Fact]
    public async Task Send_UnknownRecipient_ReturnsNotFound()
    {
        SeedSender();
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.PrivateSend,
                new Contracts.PrivateSendRequest(null, "ghost", Guid.NewGuid(), "hi")));

        Assert.True(handled);

        var result = ReadSendResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.PrivateStatus.NotFound, result.ErrorCode);
    }

    [Fact]
    public async Task Send_SelfMessage_Rejects()
    {
        SeedSender();
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.PrivateSend,
                new Contracts.PrivateSendRequest(null, "alice", Guid.NewGuid(), "hi")));

        Assert.True(handled);

        var result = ReadSendResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.PrivateStatus.SelfMessage, result.ErrorCode);
    }

    // ------------------------------------------------------------------
    // private.send — blocking (bidirectional policy)
    // ------------------------------------------------------------------

    [Fact]
    public async Task Send_RecipientBlockedSender_RejectsWithBlocked()
    {
        SeedSender();
        _accounts.Accounts["bob"] = new AccountRecord(
            2, "bob", "BOB", [], [], 600_000);
        _friends.BlockedPairs.Add((2, 1)); // bob blocked alice

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.PrivateSend,
                new Contracts.PrivateSendRequest(null, "bob", Guid.NewGuid(), "hi")));

        Assert.True(handled);

        var result = ReadSendResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.PrivateStatus.Blocked, result.ErrorCode);

        // Both directions were checked (bidirectional policy).
        Assert.Contains((1L, 2L), _friends.BlockChecks);
        Assert.Contains((2L, 1L), _friends.BlockChecks);

        // Nothing was persisted and no conversation was created.
        Assert.Empty(_messages.SavedPrivateCalls);
        Assert.Null(_conversations.LastFindOrCreate);
    }

    [Fact]
    public async Task Send_SenderBlockedRecipient_RejectsWithBlocked()
    {
        // Bidirectional policy: the SENDER blocking the recipient ALSO
        // prevents the send (approved policy change).
        SeedSender();
        _accounts.Accounts["bob"] = new AccountRecord(
            2, "bob", "BOB", [], [], 600_000);
        _friends.BlockedPairs.Add((1, 2)); // alice blocked bob

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.PrivateSend,
                new Contracts.PrivateSendRequest(null, "bob", Guid.NewGuid(), "hi")));

        Assert.True(handled);

        var result = ReadSendResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.PrivateStatus.Blocked, result.ErrorCode);

        // Nothing was persisted and no conversation was created.
        Assert.Empty(_messages.SavedPrivateCalls);
        Assert.Null(_conversations.LastFindOrCreate);
    }

    [Fact]
    public async Task Send_BothBlocked_RejectsWithBlocked()
    {
        SeedSender();
        _accounts.Accounts["bob"] = new AccountRecord(
            2, "bob", "BOB", [], [], 600_000);
        _friends.BlockedPairs.Add((1, 2));
        _friends.BlockedPairs.Add((2, 1));

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.PrivateSend,
                new Contracts.PrivateSendRequest(null, "bob", Guid.NewGuid(), "hi")));

        Assert.True(handled);

        var result = ReadSendResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.PrivateStatus.Blocked, result.ErrorCode);
        Assert.Empty(_messages.SavedPrivateCalls);
    }

    [Fact]
    public async Task Send_InTransactionBlockDetected_RejectsWithoutForward()
    {
        // M6 final security correction: the block re-check INSIDE the
        // persist transaction can reject a send that passed the
        // pre-write checks (a block committed in between). The wire
        // outcome is the same generic "blocked" code, nothing is
        // forwarded, and the caller is not told who blocked them.
        SeedSender();
        _accounts.Accounts["bob"] = new AccountRecord(
            2, "bob", "BOB", [], [], 600_000);
        _conversations.FindOrCreateResult = (
            PrivateConversationStatus.Found, new PrivateConversation(10, 1, 2));
        _messages.SavedPrivateTextResult = new PrivateSendAuthorization(
            PrivateSendAuthorizationStatus.Blocked, null);

        var recipientSession = new FakeChatSession("bob-session");
        recipientSession.TrySetAuthenticated("bob");
        _sessions.TryAdd(recipientSession, "bob");

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.PrivateSend,
                new Contracts.PrivateSendRequest(null, "bob", Guid.NewGuid(), "hi")));

        Assert.True(handled);

        var result = ReadSendResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.PrivateStatus.Blocked, result.ErrorCode);

        // The authorized persist path was used (the pre-write checks
        // passed; the in-transaction re-check rejected).
        Assert.Single(_messages.SavedPrivateTextCalls);

        // Nothing was forwarded to the recipient.
        Assert.Empty(recipientSession.Sent);
    }

    [Fact]
    public async Task Send_NoBlock_Succeeds()
    {
        SeedSender();
        _accounts.Accounts["bob"] = new AccountRecord(
            2, "bob", "BOB", [], [], 600_000);
        _conversations.FindOrCreateResult = (
            PrivateConversationStatus.Found, new PrivateConversation(10, 1, 2));
        _messages.SavedPrivateResult = new SavedPrivateMessage(
            100, 10, 1, "hi", DateTimeOffset.UtcNow, WasDuplicate: false);

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.PrivateSend,
                new Contracts.PrivateSendRequest(null, "bob", Guid.NewGuid(), "hi")));

        Assert.True(handled);

        var result = ReadSendResult(context);
        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.Single(_messages.SavedPrivateTextCalls);
    }

    [Fact]
    public async Task Send_ByConversationId_BidirectionalBlockEnforced()
    {
        // The conversationId address form enforces the same policy.
        SeedSender();
        _friends.BlockedPairs.Add((2, 1)); // bob blocked alice
        _conversations.FindByIdResult = new PrivateConversation(10, 1, 2);
        _conversations.ParticipantResult = true;
        _conversations.OtherMemberUsername = "bob";

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.PrivateSend,
                new Contracts.PrivateSendRequest(10, null, Guid.NewGuid(), "hi")));

        Assert.True(handled);

        var result = ReadSendResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.PrivateStatus.Blocked, result.ErrorCode);

        // Both directions were checked against the other member (id 2).
        Assert.Contains((1L, 2L), _friends.BlockChecks);
        Assert.Contains((2L, 1L), _friends.BlockChecks);

        // Nothing was persisted.
        Assert.Empty(_messages.SavedPrivateCalls);
    }

    [Fact]
    public async Task Send_ByConversationId_NoBlock_Succeeds()
    {
        SeedSender();
        _conversations.FindByIdResult = new PrivateConversation(10, 1, 2);
        _conversations.ParticipantResult = true;
        _conversations.OtherMemberUsername = "bob";
        _messages.SavedPrivateResult = new SavedPrivateMessage(
            100, 10, 1, "hi", DateTimeOffset.UtcNow, WasDuplicate: false);

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.PrivateSend,
                new Contracts.PrivateSendRequest(10, null, Guid.NewGuid(), "hi")));

        Assert.True(handled);

        var result = ReadSendResult(context);
        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.Single(_messages.SavedPrivateTextCalls);
    }

    // ------------------------------------------------------------------
    // private.send — happy path, idempotency, forwarding
    // ------------------------------------------------------------------

    [Fact]
    public async Task Send_Valid_AcksWithPersistedIds()
    {
        SeedSender();
        _accounts.Accounts["bob"] = new AccountRecord(
            2, "bob", "BOB", [], [], 600_000);

        var conversation = new PrivateConversation(10, 1, 2);
        _conversations.FindOrCreateResult = (PrivateConversationStatus.Created, conversation);
        _messages.SavedPrivateResult = new SavedPrivateMessage(
            100, 10, 1, "hello", DateTimeOffset.UtcNow, WasDuplicate: false);

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        var operationId = Guid.NewGuid();

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.PrivateSend,
                new Contracts.PrivateSendRequest(null, "bob", operationId, "hello")));

        Assert.True(handled);

        var result = ReadSendResult(context);
        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.Equal(Contracts.PrivateStatus.Ok, result.ErrorCode);
        Assert.Equal(100, result.MessageId);
        Assert.Equal(10, result.ConversationId);
        Assert.Equal(operationId, result.OperationId);

        // Save happened BEFORE the ACK (save → ACK → forward).
        var save = Assert.Single(_messages.SavedPrivateTextCalls);
        Assert.Equal(10, save.ConversationId);
        Assert.Equal(1, save.SenderAccountId);
        Assert.Equal(operationId, save.OperationId);
        Assert.Equal("hello", save.Text);

        // Find-or-create used the canonical pair (1, 2).
        Assert.Equal((1L, 2L), _conversations.LastFindOrCreate);
    }

    [Fact]
    public async Task Send_DuplicateOperationId_AcksWithOriginalMessage()
    {
        SeedSender();
        _accounts.Accounts["bob"] = new AccountRecord(
            2, "bob", "BOB", [], [], 600_000);

        _conversations.FindOrCreateResult = (
            PrivateConversationStatus.Found, new PrivateConversation(10, 1, 2));
        _messages.SavedPrivateResult = new SavedPrivateMessage(
            100, 10, 1, "hello", DateTimeOffset.UtcNow, WasDuplicate: true);

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.PrivateSend,
                new Contracts.PrivateSendRequest(null, "bob", Guid.NewGuid(), "hello")));

        Assert.True(handled);

        var result = ReadSendResult(context);
        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.Equal(100, result.MessageId);
        Assert.Contains("already", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Send_DuplicateOperationId_DoesNotForwardToRecipient()
    {
        // M4-T5.1 regression: an idempotent retry must ACK the sender
        // but NEVER push a second "private.received" to the recipient.
        SeedSender();
        _accounts.Accounts["bob"] = new AccountRecord(
            2, "bob", "BOB", [], [], 600_000);

        _conversations.FindOrCreateResult = (
            PrivateConversationStatus.Found, new PrivateConversation(10, 1, 2));
        _messages.SavedPrivateResult = new SavedPrivateMessage(
            100, 10, 1, "hello", DateTimeOffset.UtcNow, WasDuplicate: true);

        var recipientContext = new FakeMessageContext();
        recipientContext.TrySetAuthenticated("bob");
        var recipientSession = new FakeChatSession("bob-session");
        recipientSession.TrySetAuthenticated("bob");
        _sessions.TryAdd(recipientSession, "bob");

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.PrivateSend,
                new Contracts.PrivateSendRequest(null, "bob", Guid.NewGuid(), "hello")));

        Assert.True(handled);

        // The retry ACK succeeded...
        var result = ReadSendResult(context);
        Assert.NotNull(result);
        Assert.True(result!.Success);

        // ...but the recipient received NO duplicate event.
        Assert.Empty(recipientSession.Sent);
    }

    [Fact]
    public async Task Send_OperationIdReuse_DifferentText_Rejected()
    {
        // M4-T5.1 regression: an operationId identifies ONE logical
        // operation. Reusing it with different text must be rejected,
        // never ACKed with the original row's success.
        SeedSender();
        _accounts.Accounts["bob"] = new AccountRecord(
            2, "bob", "BOB", [], [], 600_000);

        _conversations.FindOrCreateResult = (
            PrivateConversationStatus.Found, new PrivateConversation(10, 1, 2));
        _messages.SavedPrivateResult = new SavedPrivateMessage(
            100, 10, 1, "original", DateTimeOffset.UtcNow,
            WasDuplicate: true, IsConflict: true);

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.PrivateSend,
                new Contracts.PrivateSendRequest(null, "bob", Guid.NewGuid(), "different")));

        Assert.True(handled);

        var result = ReadSendResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.PrivateStatus.OperationConflict, result.ErrorCode);
    }

    [Fact]
    public async Task Send_OperationIdReuse_DifferentConversation_Rejected()
    {
        // M4-T5.1 regression: reusing an operationId for another
        // conversation is rejected (the repository flags the mismatch;
        // the handler must not ACK success).
        SeedSender();
        _accounts.Accounts["bob"] = new AccountRecord(
            2, "bob", "BOB", [], [], 600_000);

        _conversations.FindOrCreateResult = (
            PrivateConversationStatus.Found, new PrivateConversation(10, 1, 2));
        _messages.SavedPrivateResult = new SavedPrivateMessage(
            100, 99, 1, "hello", DateTimeOffset.UtcNow,
            WasDuplicate: true, IsConflict: true);

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.PrivateSend,
                new Contracts.PrivateSendRequest(null, "bob", Guid.NewGuid(), "hello")));

        Assert.True(handled);

        var result = ReadSendResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.PrivateStatus.OperationConflict, result.ErrorCode);
    }

    [Fact]
    public async Task Send_OperationIdReuse_DifferentRecipient_Rejected()
    {
        // M4-T5.1 regression: reusing an operationId to message a
        // different recipient resolves to a different conversation —
        // the repository flags the conflict and the handler rejects.
        SeedSender();
        _accounts.Accounts["bob"] = new AccountRecord(
            2, "bob", "BOB", [], [], 600_000);
        _accounts.Accounts["carol"] = new AccountRecord(
            3, "carol", "CAROL", [], [], 600_000);

        // The retry targets carol (conversation 11) but the stored row
        // for this operationId belongs to bob's conversation 10.
        _conversations.FindOrCreateResult = (
            PrivateConversationStatus.Found, new PrivateConversation(11, 1, 3));
        _messages.SavedPrivateResult = new SavedPrivateMessage(
            100, 10, 1, "hello", DateTimeOffset.UtcNow,
            WasDuplicate: true, IsConflict: true);

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.PrivateSend,
                new Contracts.PrivateSendRequest(null, "carol", Guid.NewGuid(), "hello")));

        Assert.True(handled);

        var result = ReadSendResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.PrivateStatus.OperationConflict, result.ErrorCode);
    }

    [Fact]
    public async Task Send_OperationIdConflict_DoesNotForwardToRecipient()
    {
        // M4-T5.1 regression: a rejected conflict must not forward
        // anything to the recipient either.
        SeedSender();
        _accounts.Accounts["bob"] = new AccountRecord(
            2, "bob", "BOB", [], [], 600_000);

        _conversations.FindOrCreateResult = (
            PrivateConversationStatus.Found, new PrivateConversation(10, 1, 2));
        _messages.SavedPrivateResult = new SavedPrivateMessage(
            100, 10, 1, "original", DateTimeOffset.UtcNow,
            WasDuplicate: true, IsConflict: true);

        var recipientContext = new FakeMessageContext();
        recipientContext.TrySetAuthenticated("bob");
        var recipientSession = new FakeChatSession("bob-session");
        recipientSession.TrySetAuthenticated("bob");
        _sessions.TryAdd(recipientSession, "bob");

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.PrivateSend,
                new Contracts.PrivateSendRequest(null, "bob", Guid.NewGuid(), "different")));

        Assert.True(handled);

        var result = ReadSendResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Empty(recipientSession.Sent);
    }

    [Fact]
    public async Task Send_RecipientOnline_ForwardsPrivateReceived()
    {
        SeedSender();
        _accounts.Accounts["bob"] = new AccountRecord(
            2, "bob", "BOB", [], [], 600_000);

        _conversations.FindOrCreateResult = (
            PrivateConversationStatus.Found, new PrivateConversation(10, 1, 2));
        _messages.SavedPrivateResult = new SavedPrivateMessage(
            100, 10, 1, "hello", DateTimeOffset.UtcNow, WasDuplicate: false);

        var recipientContext = new FakeMessageContext();
        recipientContext.TrySetAuthenticated("bob");
        var recipientSession = new FakeChatSession("bob-session");
        recipientSession.TrySetAuthenticated("bob");
        _sessions.TryAdd(recipientSession, "bob");

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.PrivateSend,
                new Contracts.PrivateSendRequest(null, "bob", Guid.NewGuid(), "hello")));

        Assert.True(handled);

        // The ACK went to the sender...
        Assert.Equal(MessageTypes.PrivateResult, context.SingleSent()?.Type);

        // ...and the push event went to the recipient's session.
        ChatMessage pushed = Assert.Single(recipientSession.Sent);
        Assert.Equal(MessageTypes.PrivateReceived, pushed.Type);
        Assert.Equal(string.Empty, pushed.RequestId);

        var evt = pushed.GetPayload<Contracts.PrivateReceivedEvent>();
        Assert.NotNull(evt);
        Assert.Equal(100, evt!.MessageId);
        Assert.Equal(10, evt.ConversationId);
        Assert.Equal(1, evt.SenderAccountId);
        Assert.Equal("alice", evt.SenderUsername);
        Assert.Equal("hello", evt.Text);
    }

    [Fact]
    public async Task Send_RecipientOffline_AcksWithoutForward()
    {
        SeedSender();
        _accounts.Accounts["bob"] = new AccountRecord(
            2, "bob", "BOB", [], [], 600_000);

        _conversations.FindOrCreateResult = (
            PrivateConversationStatus.Found, new PrivateConversation(10, 1, 2));
        _messages.SavedPrivateResult = new SavedPrivateMessage(
            100, 10, 1, "hello", DateTimeOffset.UtcNow, WasDuplicate: false);

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.PrivateSend,
                new Contracts.PrivateSendRequest(null, "bob", Guid.NewGuid(), "hello")));

        Assert.True(handled);

        // Only the ACK was sent — no crash, no forward.
        Assert.Equal(MessageTypes.PrivateResult, context.SingleSent()?.Type);
    }

    [Fact]
    public async Task Send_Response_PreservesEnvelopeRequestId()
    {
        SeedSender();
        _accounts.Accounts["bob"] = new AccountRecord(
            2, "bob", "BOB", [], [], 600_000);

        _conversations.FindOrCreateResult = (
            PrivateConversationStatus.Found, new PrivateConversation(10, 1, 2));
        _messages.SavedPrivateResult = new SavedPrivateMessage(
            100, 10, 1, "hello", DateTimeOffset.UtcNow, WasDuplicate: false);

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.PrivateSend,
                new Contracts.PrivateSendRequest(null, "bob", Guid.NewGuid(), "hello"),
                requestId: "corr-77"));

        Assert.True(handled);

        ChatMessage? sent = context.SingleSent();
        Assert.NotNull(sent);
        Assert.Equal("corr-77", sent!.RequestId);
    }

    // ------------------------------------------------------------------
    // private.history_get
    // ------------------------------------------------------------------

    [Fact]
    public async Task History_Unauthenticated_Rejects()
    {
        var context = new FakeMessageContext();

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.PrivateHistoryGet,
                new Contracts.PrivateHistoryRequest(10, null, null)));

        Assert.True(handled);

        var result = ReadHistoryResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.PrivateStatus.Unauthorized, result.ErrorCode);
    }

    [Fact]
    public async Task History_NonParticipant_ReturnsNotFound()
    {
        SeedSender();
        _conversations.ParticipantResult = false;

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.PrivateHistoryGet,
                new Contracts.PrivateHistoryRequest(999, null, null)));

        Assert.True(handled);

        var result = ReadHistoryResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.PrivateStatus.NotFound, result.ErrorCode);

        // No history query was executed for an unauthorized caller.
        Assert.Empty(_messages.PrivateHistoryCalls);
    }

    [Fact]
    public async Task History_Participant_ReturnsPage()
    {
        SeedSender();
        _conversations.ParticipantResult = true;
        _messages.PrivateHistoryResult =
        [
            new PrivateMessageRow(1, 1, "alice", "first", DateTimeOffset.UtcNow),
            new PrivateMessageRow(2, 2, "bob", "second", DateTimeOffset.UtcNow)
        ];

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.PrivateHistoryGet,
                new Contracts.PrivateHistoryRequest(10, null, null)));

        Assert.True(handled);

        var result = ReadHistoryResult(context);
        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.Equal(2, result.Messages.Count);
        Assert.Equal("first", result.Messages[0].Text);
        Assert.Equal("alice", result.Messages[0].SenderUsername);
        Assert.Equal("bob", result.Messages[1].SenderUsername);

        var call = Assert.Single(_messages.PrivateHistoryCalls);
        Assert.Equal(10, call.ConversationId);
        Assert.Null(call.BeforeId);
        Assert.Equal(50, call.Limit);
    }

    [Fact]
    public async Task History_KeysetPagination_PassesBeforeId()
    {
        SeedSender();
        _conversations.ParticipantResult = true;
        _messages.PrivateHistoryResult = [];

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.PrivateHistoryGet,
                new Contracts.PrivateHistoryRequest(10, 42, 20)));

        Assert.True(handled);

        var result = ReadHistoryResult(context);
        Assert.NotNull(result);
        Assert.True(result!.Success);

        var call = Assert.Single(_messages.PrivateHistoryCalls);
        Assert.Equal(42, call.BeforeId);
        Assert.Equal(20, call.Limit);
    }

    [Fact]
    public async Task History_HasMore_ComesFromRepositoryProbe()
    {
        // M4-T5.1 regression: hasMore is the repository's limit+1
        // result, not a page.Count >= limit heuristic — an exactly-full
        // final page must report hasMore=false.
        SeedSender();
        _conversations.ParticipantResult = true;
        _messages.PrivateHistoryResult =
        [
            new PrivateMessageRow(1, 1, "alice", "first", DateTimeOffset.UtcNow),
            new PrivateMessageRow(2, 2, "bob", "second", DateTimeOffset.UtcNow)
        ];
        _messages.PrivateHistoryHasMore = false;

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.PrivateHistoryGet,
                new Contracts.PrivateHistoryRequest(10, null, 2)));

        Assert.True(handled);

        var result = ReadHistoryResult(context);
        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.Equal(2, result.Messages.Count);
        Assert.False(result.HasMore);
    }

    [Fact]
    public async Task History_FlowsSenderDisplayNameIntoItems()
    {
        // Username privacy (P0): the repository-resolved display name
        // flows into the wire items; the username stays for routing.
        SeedSender();
        _conversations.ParticipantResult = true;
        _messages.PrivateHistoryResult =
        [
            new PrivateMessageRow(1, 1, "alice", "first",
                DateTimeOffset.UtcNow, "TEXT", "Alice Display"),
            new PrivateMessageRow(2, 2, "bob", "second",
                DateTimeOffset.UtcNow, "TEXT", "")
        ];

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.PrivateHistoryGet,
                new Contracts.PrivateHistoryRequest(10, null, null)));

        Assert.True(handled);

        var result = ReadHistoryResult(context);
        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.Equal("Alice Display", result.Messages[0].SenderDisplayName);
        Assert.Equal("alice", result.Messages[0].SenderUsername);
        Assert.Equal(string.Empty, result.Messages[1].SenderDisplayName);
        Assert.Equal("bob", result.Messages[1].SenderUsername);
    }

    [Fact]
    public async Task Send_OnlineRecipient_PushCarriesSenderDisplayName()
    {
        // Username privacy (P0): the private.received push carries the
        // sender's display name (resolved from the profile repository)
        // alongside the routing username.
        SeedSender();
        _accounts.Accounts["bob"] = new AccountRecord(
            2, "bob", "BOB", [], [], 600_000);

        _conversations.FindOrCreateResult = (
            PrivateConversationStatus.Found, new PrivateConversation(10, 1, 2));
        _messages.SavedPrivateResult = new SavedPrivateMessage(
            100, 10, 1, "hello", DateTimeOffset.UtcNow, WasDuplicate: false);

        var recipientSession = new FakeChatSession("bob-session");
        recipientSession.TrySetAuthenticated("bob");
        _sessions.TryAdd(recipientSession, "bob");

        _profiles.Profiles["alice"] = new UserProfileRecord(
            1, "alice", "Alice Display", null, null);

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.PrivateSend,
                new Contracts.PrivateSendRequest(null, "bob", Guid.NewGuid(), "hello")));

        Assert.True(handled);

        ChatMessage pushed = Assert.Single(recipientSession.Sent);
        Assert.Equal(MessageTypes.PrivateReceived, pushed.Type);

        var evt = pushed.GetPayload<Contracts.PrivateReceivedEvent>();
        Assert.NotNull(evt);
        Assert.Equal("alice", evt.SenderUsername);
        Assert.Equal("Alice Display", evt.SenderDisplayName);
    }

    // ------------------------------------------------------------------
    // In-memory fakes
    // ------------------------------------------------------------------

    private sealed class FakeConversationRepository : IConversationRepository
    {
        public (PrivateConversationStatus, PrivateConversation?)? FindOrCreateResult { get; set; }

        public (long UserA, long UserB)? LastFindOrCreate { get; private set; }

        public bool ParticipantResult { get; set; }

        public PrivateConversation? FindByIdResult { get; set; }

        public string? OtherMemberUsername { get; set; }

        public List<(long ConversationId, long AccountId)> ParticipantCalls { get; } = new();

        public Task<(PrivateConversationStatus, PrivateConversation?)> FindOrCreatePrivateAsync(
            long userA, long userB, CancellationToken cancellationToken = default)
        {
            LastFindOrCreate = (userA, userB);
            return Task.FromResult(
                FindOrCreateResult ??
                (PrivateConversationStatus.Created,
                    new PrivateConversation(1, Math.Min(userA, userB), Math.Max(userA, userB))));
        }

        public Task<PrivateConversation?> FindPrivateAsync(
            long userA, long userB, CancellationToken cancellationToken = default)
            => Task.FromResult<PrivateConversation?>(null);

        public Task<PrivateConversation?> FindPrivateByIdAsync(
            long conversationId, CancellationToken cancellationToken = default)
            => Task.FromResult(FindByIdResult);

        public Task<bool> IsParticipantAsync(
            long conversationId, long accountId, CancellationToken cancellationToken = default)
        {
            ParticipantCalls.Add((conversationId, accountId));
            return Task.FromResult(ParticipantResult);
        }

        public Task<string?> GetOtherMemberUsernameAsync(
            long conversationId, long accountId, CancellationToken cancellationToken = default)
            => Task.FromResult(OtherMemberUsername);

        public IReadOnlyList<ConversationSummary> ListResult { get; set; } = [];

        public bool ThrowOnList { get; set; }

        public List<long> ListCalls { get; } = new();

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

    /// <summary>Dictionary-backed IAccountRepository fake so tests can
    /// seed both the sender and the recipient.</summary>
    private sealed class FakePrivateAccountRepository : IAccountRepository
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

    /// <summary>IFriendRepository fake with only the members the
    /// private handlers use; other members throw (unused).</summary>
    private sealed class FakePrivateFriendRepository : IFriendRepository
    {
        /// <summary>Directional block rows: (blockerId, blockedId).</summary>
        public HashSet<(long Blocker, long Blocked)> BlockedPairs { get; } = new();

        public List<(long Blocker, long Blocked)> BlockChecks { get; } = new();

        public Task<bool> IsBlockedAsync(
            long blockerId, long blockedId, CancellationToken cancellationToken = default)
        {
            BlockChecks.Add((blockerId, blockedId));
            return Task.FromResult(BlockedPairs.Contains((blockerId, blockedId)));
        }

        public Task<FriendRequestSendStatus> SendRequestAsync(
            long senderId, long receiverId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<FriendRequestSummary>> ListIncomingAsync(
            long receiverId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<FriendRequestSummary>> ListOutgoingAsync(
            long senderId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<FriendRequestRespondStatus> AcceptRequestAsync(
            long requestId, long receiverId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<FriendRequestRespondStatus> RejectRequestAsync(
            long requestId, long receiverId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<bool> AreFriendsAsync(
            long userId1, long userId2, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<FriendSummary>> ListFriendsAsync(
            long userId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<bool> RemoveFriendAsync(
            long userId, long friendId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<BlockUserStatus> BlockUserAsync(
            long blockerId, long blockedId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<UnblockUserStatus> UnblockUserAsync(
            long blockerId, long blockedId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<BlockedUserSummary>> ListBlockedUsersAsync(
            long blockerId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }
}
