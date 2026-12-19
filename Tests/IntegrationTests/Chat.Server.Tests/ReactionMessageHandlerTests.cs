using System.Text.Json;
using Chat.Protocol;
using Chat.Server;
using Chat.Server.Core;
using Chat.Server.Core.Auth;
using Chat.Server.Handlers;
using Chat.Server.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Chat.Server.Tests;

/// <summary>
/// M7-01 handler tests for message reactions. Pure in-memory â€” no
/// TCP, no TLS, no PostgreSQL. Covers: unauthorized, invalid payload,
/// invalid emoji, conversation not found, non-member, message not
/// found, success set/remove ACK shape (shared counts + caller's own
/// emoji), the actor excluded from the push, per-recipient own emoji
/// in the push, group push inside the delivery gate, RequestId
/// correlation, dispatcher routing and repository failure â†’
/// unavailable.
/// </summary>
public class ReactionMessageHandlerTests : IDisposable
{
    private readonly ServiceProvider _provider;
    private readonly FakeGroupMessagingGroupRepository _groups = new();
    private readonly FakeMessageRepository _messages = new();
    private readonly FakeGroupMessagingAccountRepository _accounts = new();
    private readonly FakeReactionConversationRepository _conversations = new();
    private readonly SessionManager _sessions = new();
    private readonly FakeMessageContext _context = new();

    public ReactionMessageHandlerTests()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IGroupRepository>(_groups);
        services.AddSingleton<IMessageRepository>(_messages);
        services.AddSingleton<IAccountRepository>(_accounts);
        services.AddSingleton<IConversationRepository>(_conversations);
        services.AddSingleton(_sessions);
        services.AddSingleton<IGroupDeliveryCoordinator, GroupDeliveryCoordinator>();
        services.AddSingleton<ReactionMessageHandler>();
        // Mirror ServerServiceConfig: the dispatcher resolves
        // IEnumerable<IMessageHandler>, so the handler must also be
        // registered under the interface.
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<ReactionMessageHandler>());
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

    private static Contracts.ReactionResult? ReadResult(
        FakeMessageContext context)
    {
        ChatMessage? sent = context.Sent.Count > 0 ? context.Sent[0] : null;

        if (sent is null || sent.Type != MessageTypes.MessagesReactionResult)
            return null;

        return sent.GetPayload<Contracts.ReactionResult>();
    }

    private void SeedCaller(string username = "alice", long id = 1)
    {
        _accounts.Accounts[username] = new AccountRecord(
            id, username, username.ToUpperInvariant(), [], [], 600_000);
        _groups.UsernameById[id] = username;
        _context.TrySetAuthenticated(username);
    }

    // ------------------------------------------------------------------
    // Authorization & validation
    // ------------------------------------------------------------------

    [Fact]
    public async Task Unauthenticated_IsRejected()
    {
        var dispatcher = Dispatcher;

        await Dispatcher.DispatchAsync(_context, CreateEnvelope(
            MessageTypes.MessagesReactionSet,
            new Contracts.ReactionSetRequest(10, 100, "👍")));

        var result = ReadResult(_context);

        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.ReactionStatus.Unauthorized, result.ErrorCode);
        Assert.Empty(_messages.SetReactionCalls);
    }

    [Fact]
    public async Task InvalidPayload_IsRejected()
    {
        SeedCaller();

        var dispatcher = Dispatcher;

        await Dispatcher.DispatchAsync(_context, CreateEnvelope(
            MessageTypes.MessagesReactionSet,
            new Contracts.ReactionSetRequest(0, 0, "👍")));

        var result = ReadResult(_context);

        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.ReactionStatus.InvalidRequest, result.ErrorCode);
        Assert.Empty(_messages.SetReactionCalls);
    }

    [Fact]
    public async Task EmojiOutsideApprovedSet_IsRejected()
    {
        SeedCaller();

        var dispatcher = Dispatcher;

        // M7-01 (full catalog): 🎉 is now a SUPPORTED catalog emoji;
        // the rejection example is arbitrary text — never a catalog
        // reaction.
        await Dispatcher.DispatchAsync(_context, CreateEnvelope(
            MessageTypes.MessagesReactionSet,
            new Contracts.ReactionSetRequest(10, 100, "not-an-emoji")));

        var result = ReadResult(_context);

        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.ReactionStatus.InvalidRequest, result.ErrorCode);
        Assert.Equal("Emoji not allowed.", result.Message);
        Assert.Empty(_messages.SetReactionCalls);
    }

    [Fact]
    public async Task UnknownCaller_IsUnauthorized()
    {
        _context.TrySetAuthenticated("ghost");

        var dispatcher = Dispatcher;

        await Dispatcher.DispatchAsync(_context, CreateEnvelope(
            MessageTypes.MessagesReactionSet,
            new Contracts.ReactionSetRequest(10, 100, "👍")));

        var result = ReadResult(_context);

        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.ReactionStatus.Unauthorized, result.ErrorCode);
        Assert.Empty(_messages.SetReactionCalls);
    }

    // ------------------------------------------------------------------
    // Repository outcome mapping
    // ------------------------------------------------------------------

    [Fact]
    public async Task ConversationNotFound_IsMapped()
    {
        SeedCaller();
        _messages.ReactionOutcome = ReactionSetStatus.ConversationNotFound;

        var dispatcher = Dispatcher;

        await Dispatcher.DispatchAsync(_context, CreateEnvelope(
            MessageTypes.MessagesReactionSet,
            new Contracts.ReactionSetRequest(10, 100, "👍")));

        var result = ReadResult(_context);

        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.ReactionStatus.ConversationNotFound, result.ErrorCode);
    }

    [Fact]
    public async Task NotMember_IsMapped()
    {
        SeedCaller();
        _messages.ReactionOutcome = ReactionSetStatus.NotMember;

        var dispatcher = Dispatcher;

        await Dispatcher.DispatchAsync(_context, CreateEnvelope(
            MessageTypes.MessagesReactionSet,
            new Contracts.ReactionSetRequest(10, 100, "👍")));

        var result = ReadResult(_context);

        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.ReactionStatus.NotMember, result.ErrorCode);
    }

    [Fact]
    public async Task MessageNotFound_IsMapped()
    {
        SeedCaller();
        _messages.ReactionOutcome = ReactionSetStatus.MessageNotFound;

        var dispatcher = Dispatcher;

        await Dispatcher.DispatchAsync(_context, CreateEnvelope(
            MessageTypes.MessagesReactionSet,
            new Contracts.ReactionSetRequest(10, 100, "👍")));

        var result = ReadResult(_context);

        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.ReactionStatus.MessageNotFound, result.ErrorCode);
    }

    [Fact]
    public async Task RepositoryFailure_MapsToUnavailable()
    {
        SeedCaller();
        _messages.ThrowOnSetReaction = true;

        var dispatcher = Dispatcher;

        await Dispatcher.DispatchAsync(_context, CreateEnvelope(
            MessageTypes.MessagesReactionSet,
            new Contracts.ReactionSetRequest(10, 100, "👍")));

        var result = ReadResult(_context);

        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.ReactionStatus.Unavailable, result.ErrorCode);
    }

    // ------------------------------------------------------------------
    // Success paths: ACK shape + pushes
    // ------------------------------------------------------------------

    [Fact]
    public async Task SetReaction_Success_AckCarriesSharedCountsAndOwnEmoji()
    {
        SeedCaller();
        _messages.ReactionSummaries[100] = new ReactionSummary(
            [new ReactionCountEntry("👍", 2), new ReactionCountEntry("â¤ï¸", 1)],
            "👍");

        var dispatcher = Dispatcher;

        await Dispatcher.DispatchAsync(_context, CreateEnvelope(
            MessageTypes.MessagesReactionSet,
            new Contracts.ReactionSetRequest(10, 100, "👍")));

        var result = ReadResult(_context);

        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.Equal(Contracts.ReactionStatus.Ok, result.ErrorCode);
        Assert.Equal(100, result.MessageId);
        Assert.Equal(10, result.ConversationId);
        Assert.Equal("👍", result.MyEmoji);
        Assert.NotNull(result.Counts);
        Assert.Equal(2, result.Counts!.Count);
        Assert.Equal("👍", result.Counts[0].Emoji);
        Assert.Equal(2, result.Counts[0].Count);
        Assert.Equal("â¤ï¸", result.Counts[1].Emoji);
        Assert.Equal(1, result.Counts[1].Count);

        // The repository received the explicit desired state.
        var call = Assert.Single(_messages.SetReactionCalls);
        Assert.Equal(10, call.ConversationId);
        Assert.Equal(100, call.MessageId);
        Assert.Equal(1, call.AccountId);
        Assert.Equal("👍", call.Emoji);
    }

    [Fact]
    public async Task RemoveReaction_Success_AckCarriesNullOwnEmoji()
    {
        SeedCaller();
        _messages.ReactionSummaries[100] = new ReactionSummary(
            [new ReactionCountEntry("â¤ï¸", 1)],
            null);

        var dispatcher = Dispatcher;

        await Dispatcher.DispatchAsync(_context, CreateEnvelope(
            MessageTypes.MessagesReactionSet,
            new Contracts.ReactionSetRequest(10, 100, "")));

        var result = ReadResult(_context);

        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.Null(result.MyEmoji);
        Assert.Single(result.Counts!);

        // The repository received the explicit REMOVE (null emoji).
        var call = Assert.Single(_messages.SetReactionCalls);
        Assert.Null(call.Emoji);
    }

    [Fact]
    public async Task PrivateReaction_PushesToOtherParticipant_WithTheirOwnEmoji()
    {
        SeedCaller(username: "alice", id: 1);
        _conversations.OtherMemberUsername = "bob";

        // bob's own reaction differs from alice's â€” the push must
        // carry BOB's selection, never the actor's.
        _accounts.Accounts["bob"] = new AccountRecord(
            2, "bob", "BOB", [], [], 600_000);
        _groups.UsernameById[2] = "bob";
        _messages.ReactionSummaries[100] = new ReactionSummary(
            [new ReactionCountEntry("👍", 2)], "👍");
        // bob has NO reaction of his own — the per-viewer lookup for
        // bob must return null own-emoji even though alice reacted.
        _messages.ViewerSummaries[(2, 100)] = new ReactionSummary(
            [new ReactionCountEntry("👍", 2)], null);

        var bobSession = new FakeChatSession("bob-session");
        bobSession.BindUsername("bob");
        Assert.True(_sessions.TryAdd(bobSession, "bob"));

        var dispatcher = Dispatcher;

        await Dispatcher.DispatchAsync(_context, CreateEnvelope(
            MessageTypes.MessagesReactionSet,
            new Contracts.ReactionSetRequest(10, 100, "👍")));

        // ACK to the actor.
        var result = ReadResult(_context);
        Assert.NotNull(result);
        Assert.True(result!.Success);

        // Push to bob: shared counts + BOB's own emoji (null here â€”
        // the per-viewer lookup finds no reaction for bob).
        ChatMessage? push = Assert.Single(bobSession.Sent);
        Assert.Equal(MessageTypes.MessagesReactionUpdated, push.Type);
        Assert.Equal(string.Empty, push.RequestId);

        var evt = push.GetPayload<Contracts.ReactionUpdatedEvent>();
        Assert.NotNull(evt);
        Assert.Equal(100, evt!.MessageId);
        Assert.Equal(10, evt.ConversationId);
        Assert.False(evt.IsGroup);
        Assert.Single(evt.Counts);
        Assert.Equal("👍", evt.Counts[0].Emoji);
        Assert.Equal(2, evt.Counts[0].Count);
        Assert.Null(evt.MyEmoji);
    }

    [Fact]
    public async Task GroupReaction_PushesToOtherActiveMembers_ExcludesActor()
    {
        SeedCaller(username: "alice", id: 1);

        const long conversationId = 10;
        _groups.Groups[conversationId] =
            new CreatedGroup(conversationId, "NhÃ³m test", 1, DateTimeOffset.UtcNow);
        _groups.ActiveMembers[conversationId] = ["alice", "bob", "carol"];

        _accounts.Accounts["bob"] = new AccountRecord(
            2, "bob", "BOB", [], [], 600_000);
        _groups.UsernameById[2] = "bob";
        _accounts.Accounts["carol"] = new AccountRecord(
            3, "carol", "CAROL", [], [], 600_000);
        _groups.UsernameById[3] = "carol";

        _messages.ReactionSummaries[100] = new ReactionSummary(
            [new ReactionCountEntry("😂", 3)], "😂");

        var bobSession = new FakeChatSession("bob-session");
        bobSession.BindUsername("bob");
        Assert.True(_sessions.TryAdd(bobSession, "bob"));

        var carolSession = new FakeChatSession("carol-session");
        carolSession.BindUsername("carol");
        Assert.True(_sessions.TryAdd(carolSession, "carol"));

        var dispatcher = Dispatcher;

        await Dispatcher.DispatchAsync(_context, CreateEnvelope(
            MessageTypes.MessagesReactionSet,
            new Contracts.ReactionSetRequest(conversationId, 100, "😂")));

        var result = ReadResult(_context);
        Assert.NotNull(result);
        Assert.True(result!.Success);

        // Both other members receive exactly one push each; the actor
        // (alice) is excluded â€” no double-count from ACK + push.
        ChatMessage? bobPush = Assert.Single(bobSession.Sent);
        Assert.Equal(MessageTypes.MessagesReactionUpdated, bobPush.Type);

        ChatMessage? carolPush = Assert.Single(carolSession.Sent);
        Assert.Equal(MessageTypes.MessagesReactionUpdated, carolPush.Type);

        var evt = bobPush.GetPayload<Contracts.ReactionUpdatedEvent>();
        Assert.NotNull(evt);
        Assert.True(evt!.IsGroup);
        Assert.Single(evt.Counts);
        Assert.Equal("😂", evt.Counts[0].Emoji);
        Assert.Equal(3, evt.Counts[0].Count);
    }

    [Fact]
    public async Task OfflineViewer_ReceivesNoPush()
    {
        SeedCaller(username: "alice", id: 1);
        _conversations.OtherMemberUsername = "bob";

        _accounts.Accounts["bob"] = new AccountRecord(
            2, "bob", "BOB", [], [], 600_000);
        _groups.UsernameById[2] = "bob";
        _messages.ReactionSummaries[100] = new ReactionSummary(
            [new ReactionCountEntry("👍", 1)], "👍");

        var dispatcher = Dispatcher;

        await Dispatcher.DispatchAsync(_context, CreateEnvelope(
            MessageTypes.MessagesReactionSet,
            new Contracts.ReactionSetRequest(10, 100, "👍")));

        // The ACK still succeeds â€” offline viewers reconcile via
        // history.
        var result = ReadResult(_context);
        Assert.NotNull(result);
        Assert.True(result!.Success);
    }

    [Fact]
    public async Task SummaryReadFailure_AckStillSucceeds()
    {
        SeedCaller();
        _messages.ThrowOnGetReactionSummaries = true;

        var dispatcher = Dispatcher;

        await Dispatcher.DispatchAsync(_context, CreateEnvelope(
            MessageTypes.MessagesReactionSet,
            new Contracts.ReactionSetRequest(10, 100, "👍")));

        var result = ReadResult(_context);

        // The reaction IS committed; a summary read failure must not
        // fail the operation.
        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.Empty(result.Counts!);
        Assert.Null(result.MyEmoji);
    }

    // ------------------------------------------------------------------
    // Dispatcher routing & RequestId correlation
    // ------------------------------------------------------------------

    [Fact]
    public async Task RequestId_IsEchoed()
    {
        SeedCaller();

        var dispatcher = Dispatcher;

        await Dispatcher.DispatchAsync(_context, CreateEnvelope(
            MessageTypes.MessagesReactionSet,
            new Contracts.ReactionSetRequest(10, 100, "👍"),
            requestId: "req-reaction-42"));

        ChatMessage? sent = _context.SingleSent();

        Assert.NotNull(sent);
        Assert.Equal(MessageTypes.MessagesReactionResult, sent!.Type);
        Assert.Equal("req-reaction-42", sent.RequestId);
    }

    [Fact]
    public async Task Dispatcher_RoutesReactionSetToHandler()
    {
        SeedCaller();

        var dispatcher = Dispatcher;

        await Dispatcher.DispatchAsync(_context, CreateEnvelope(
            MessageTypes.MessagesReactionSet,
            new Contracts.ReactionSetRequest(10, 100, "👍")));

        // The handler ran (the repository was called) â€” routing works.
        Assert.Single(_messages.SetReactionCalls);
    }
    // ------------------------------------------------------------------
    // M7-01 (full catalog): catalog-backed validation
    // ------------------------------------------------------------------

    [Fact]
    public async Task LegacySixReactions_StillAccepted()
    {
        SeedCaller();

        var dispatcher = Dispatcher;

        foreach (string emoji in new[]
                 { "👍", "❤️", "😂", "😮", "😢", "😡" })
        {
            _context.Sent.Clear();
            _messages.SetReactionCalls.Clear();

            await Dispatcher.DispatchAsync(_context, CreateEnvelope(
                MessageTypes.MessagesReactionSet,
                new Contracts.ReactionSetRequest(10, 100, emoji)));

            var result = ReadResult(_context);

            Assert.NotNull(result);
            Assert.True(result!.Success,
                $"legacy reaction {emoji} must remain accepted");
            Assert.Equal(emoji, Assert.Single(_messages.SetReactionCalls).Emoji);
        }
    }

    [Fact]
    public async Task CatalogReaction_SkinToneVariant_IsAccepted()
    {
        SeedCaller();

        // A skin-tone variant from the catalog (👍🏽 = thumbs up
        // medium skin tone) — a DISTINCT reaction from plain 👍.
        string emoji = "👍🏽";

        Assert.True(EfMessageRepository.IsReactionSupported(emoji));

        var dispatcher = Dispatcher;

        await Dispatcher.DispatchAsync(_context, CreateEnvelope(
            MessageTypes.MessagesReactionSet,
            new Contracts.ReactionSetRequest(10, 100, emoji)));

        var result = ReadResult(_context);

        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.Equal(emoji, Assert.Single(_messages.SetReactionCalls).Emoji);
    }

    [Fact]
    public async Task CatalogReaction_Flag_IsAccepted()
    {
        SeedCaller();

        // A flag from the catalog (🇻🇳 Vietnam) — a multi-code-point
        // sequence handled as ONE emoji, never per-character.
        string emoji = "🇻🇳";

        Assert.True(EfMessageRepository.IsReactionSupported(emoji));

        var dispatcher = Dispatcher;

        await Dispatcher.DispatchAsync(_context, CreateEnvelope(
            MessageTypes.MessagesReactionSet,
            new Contracts.ReactionSetRequest(10, 100, emoji)));

        var result = ReadResult(_context);

        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.Equal(emoji, Assert.Single(_messages.SetReactionCalls).Emoji);
    }

    [Fact]
    public async Task CatalogReaction_JoinedSequence_IsAccepted()
    {
        SeedCaller();

        // A ZWJ joined sequence from the catalog (🧑‍🚀 astronaut =
        // person + ZWJ + rocket) — matched as a whole sequence.
        string emoji = "🧑‍🚀";

        Assert.True(EfMessageRepository.IsReactionSupported(emoji));

        var dispatcher = Dispatcher;

        await Dispatcher.DispatchAsync(_context, CreateEnvelope(
            MessageTypes.MessagesReactionSet,
            new Contracts.ReactionSetRequest(10, 100, emoji)));

        var result = ReadResult(_context);

        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.Equal(emoji, Assert.Single(_messages.SetReactionCalls).Emoji);
    }

    [Fact]
    public async Task UnsupportedEmoji_StillRejected()
    {
        SeedCaller();

        var dispatcher = Dispatcher;

        // Arbitrary text, a non-catalog sequence (two unrelated emoji joined by hand - no such catalog entry), and a bare regional
        // indicator (not a complete flag) are all rejected.
        foreach (string bad in new[] { "hello", "😀😀", "🇻" })
        {
            _context.Sent.Clear();
            _messages.SetReactionCalls.Clear();

            await Dispatcher.DispatchAsync(_context, CreateEnvelope(
                MessageTypes.MessagesReactionSet,
                new Contracts.ReactionSetRequest(10, 100, bad)));

            var result = ReadResult(_context);

            Assert.NotNull(result);
            Assert.False(result!.Success,
                $"unsupported value '{bad}' must be rejected");
            Assert.Equal(
                Contracts.ReactionStatus.InvalidRequest, result.ErrorCode);
            Assert.Empty(_messages.SetReactionCalls);
        }
    }

    [Fact]
    public async Task SkinToneVariants_AreDistinctReactions()
    {
        SeedCaller();

        var dispatcher = Dispatcher;

        // 👍 and 👍🏽 are DIFFERENT reactions: setting one after the
        // other sends two distinct desired states (the server's
        // one-row-per-user rule replaces, never merges).
        await Dispatcher.DispatchAsync(_context, CreateEnvelope(
            MessageTypes.MessagesReactionSet,
            new Contracts.ReactionSetRequest(10, 100, "👍")));

        await Dispatcher.DispatchAsync(_context, CreateEnvelope(
            MessageTypes.MessagesReactionSet,
            new Contracts.ReactionSetRequest(10, 100, "👍🏽")));

        Assert.Equal(2, _messages.SetReactionCalls.Count);
        Assert.Equal("👍", _messages.SetReactionCalls[0].Emoji);
        Assert.Equal("👍🏽", _messages.SetReactionCalls[1].Emoji);
    }

    [Fact]
    public async Task CatalogReaction_RemoveFromQuickRow_SendsExplicitRemove()
    {
        SeedCaller();

        var dispatcher = Dispatcher;

        // Set a catalog reaction, then remove it (the UI sends the
        // explicit remove form — null emoji — from either picker).
        await Dispatcher.DispatchAsync(_context, CreateEnvelope(
            MessageTypes.MessagesReactionSet,
            new Contracts.ReactionSetRequest(10, 100, "🇻🇳")));

        await Dispatcher.DispatchAsync(_context, CreateEnvelope(
            MessageTypes.MessagesReactionSet,
            new Contracts.ReactionSetRequest(10, 100, "")));

        Assert.Equal(2, _messages.SetReactionCalls.Count);
        Assert.Equal("🇻🇳", _messages.SetReactionCalls[0].Emoji);
        Assert.Null(_messages.SetReactionCalls[1].Emoji);
    }

    [Fact]
    public async Task CatalogReaction_PushCarriesSharedCounts()
    {
        SeedCaller(username: "alice", id: 1);
        _conversations.OtherMemberUsername = "bob";

        _accounts.Accounts["bob"] = new AccountRecord(
            2, "bob", "BOB", [], [], 600_000);
        _groups.UsernameById[2] = "bob";

        // The summary the repository returns after the commit: a
        // catalog reaction (flag) alongside a legacy one.
        _messages.ReactionSummaries[100] = new ReactionSummary(
            [new ReactionCountEntry("👍", 1), new ReactionCountEntry("🇻🇳", 1)],
            "🇻🇳");

        var bobSession = new FakeChatSession("bob-session");
        bobSession.BindUsername("bob");
        Assert.True(_sessions.TryAdd(bobSession, "bob"));

        var dispatcher = Dispatcher;

        await Dispatcher.DispatchAsync(_context, CreateEnvelope(
            MessageTypes.MessagesReactionSet,
            new Contracts.ReactionSetRequest(10, 100, "🇻🇳")));

        // ACK carries the shared counts including the catalog emoji.
        var result = ReadResult(_context);
        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.Equal("🇻🇳", result.MyEmoji);
        Assert.Equal(2, result.Counts!.Count);
        Assert.Equal("🇻🇳", result.Counts[1].Emoji);

        // The realtime push to bob carries the SAME shared counts.
        ChatMessage? push = Assert.Single(bobSession.Sent);
        Assert.Equal(MessageTypes.MessagesReactionUpdated, push.Type);

        var evt = push.GetPayload<Contracts.ReactionUpdatedEvent>();
        Assert.NotNull(evt);
        Assert.Equal(2, evt!.Counts.Count);
        Assert.Equal("🇻🇳", evt.Counts[1].Emoji);
    }}

/// <summary>IConversationRepository fake for the reaction handler
/// tests: only the members the handler uses; others throw.</summary>
internal sealed class FakeReactionConversationRepository : IConversationRepository
{
    public string? OtherMemberUsername { get; set; }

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
        => Task.FromResult(OtherMemberUsername);

    public Task<IReadOnlyList<ConversationSummary>> ListPrivateConversationsAsync(
        long accountId, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<AttachmentMessageScope?> FindAttachmentMessageScopeAsync(
        long messageId, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<bool> HideConversationAsync(
        long conversationId, long accountId, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<long?> GetHideBoundaryAsync(
        long conversationId, long accountId, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<bool> IsMessageHiddenForUserAsync(
        long messageId, long accountId, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();
}
