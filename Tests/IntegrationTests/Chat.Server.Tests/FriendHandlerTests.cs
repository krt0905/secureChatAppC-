using System.Text.Json;
using Chat.Protocol;
using Chat.Server;
using Chat.Server.Core.Auth;
using Chat.Server.Core.Friends;
using Chat.Server.Core.Profiles;
using Chat.Server.Handlers;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Chat.Server.Tests;

/// <summary>
/// M4-T2 handler unit tests for the friends.* message family (P0
/// FRIEND-02/03/04). Pure in-memory: no TCP, no TLS, no PostgreSQL.
/// Uses FakeMessageContext (records sent envelopes) and in-memory
/// fakes for IFriendRepository / IAccountRepository /
/// IUserProfileRepository.
/// </summary>
public class FriendHandlerTests : IDisposable
{
    private readonly ServiceProvider _provider;
    private readonly FakeFriendRepository _fakeFriends;
    private readonly FakeAccountRepository _fakeAccounts;
    private readonly FakeUserProfileRepository _fakeProfiles;

    public FriendHandlerTests()
    {
        _fakeFriends = new FakeFriendRepository();
        _fakeAccounts = new FakeAccountRepository();
        _fakeProfiles = new FakeUserProfileRepository();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IFriendRepository>(_fakeFriends);
        services.AddSingleton<IAccountRepository>(_fakeAccounts);
        services.AddSingleton<IUserProfileRepository>(_fakeProfiles);
        services.AddSingleton<FriendRequestMessageHandler>();
        services.AddSingleton<FriendListIncomingMessageHandler>();
        services.AddSingleton<FriendRespondMessageHandler>();
        services.AddSingleton<FriendListMessageHandler>();
        services.AddSingleton<FriendRemoveMessageHandler>();
        services.AddSingleton<BlockUserMessageHandler>();
        services.AddSingleton<UnblockUserMessageHandler>();
        services.AddSingleton<BlockedListMessageHandler>();

        _provider = services.BuildServiceProvider();
    }

    public void Dispose() => _provider.Dispose();

    private FriendRequestMessageHandler SendHandler =>
        _provider.GetRequiredService<FriendRequestMessageHandler>();

    private FriendListIncomingMessageHandler ListHandler =>
        _provider.GetRequiredService<FriendListIncomingMessageHandler>();

    private FriendRespondMessageHandler RespondHandler =>
        _provider.GetRequiredService<FriendRespondMessageHandler>();

    private FriendListMessageHandler ListFriendsHandler =>
        _provider.GetRequiredService<FriendListMessageHandler>();

    private FriendRemoveMessageHandler RemoveHandler =>
        _provider.GetRequiredService<FriendRemoveMessageHandler>();

    private BlockUserMessageHandler BlockHandler =>
        _provider.GetRequiredService<BlockUserMessageHandler>();

    private UnblockUserMessageHandler UnblockHandler =>
        _provider.GetRequiredService<UnblockUserMessageHandler>();

    private BlockedListMessageHandler BlockedListHandler =>
        _provider.GetRequiredService<BlockedListMessageHandler>();

    private static ChatMessage CreateEnvelope(string type, object payload) =>
        new()
        {
            Version = ProtocolVersion.V1,
            Type = type,
            RequestId = "req-1",
            Payload = JsonSerializer.SerializeToElement(payload)
        };

    private static Contracts.FriendsResult? ReadResult(
        FakeMessageContext context)
    {
        ChatMessage? sent = context.SingleSent();

        if (sent is null || sent.Type != MessageTypes.FriendsResult)
            return null;

        return sent.GetPayload<Contracts.FriendsResult>();
    }

    private void SeedAccounts()
    {
        _fakeAccounts.Accounts["alice"] = new AccountRecord(
            1, "alice", "ALICE", [], [], 600_000);
        _fakeAccounts.Accounts["bob"] = new AccountRecord(
            2, "bob", "BOB", [], [], 600_000);
        _fakeAccounts.Accounts["carol"] = new AccountRecord(
            3, "carol", "CAROL", [], [], 600_000);

        _fakeProfiles.Profiles["alice"] = new UserProfileRecord(
            1, "alice", "Alice A", null, null);
        _fakeProfiles.Profiles["bob"] = new UserProfileRecord(
            2, "bob", "Bob B", null, null);
        _fakeProfiles.Profiles["carol"] = new UserProfileRecord(
            3, "carol", "Carol C", null, null);
    }

    // ------------------------------------------------------------------
    // friends.request — authentication
    // ------------------------------------------------------------------

    [Fact]
    public async Task Send_Unauthenticated_IsRejected()
    {
        var context = new FakeMessageContext();

        await SendHandler.HandleAsync(
            context,
            CreateEnvelope(MessageTypes.FriendsRequest,
                new Contracts.FriendsSendRequest("bob")));

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal("unauthorized", result.ErrorCode);
    }

    // ------------------------------------------------------------------
    // friends.request — validation
    // ------------------------------------------------------------------

    [Fact]
    public async Task Send_EmptyUsername_IsRejected()
    {
        SeedAccounts();
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await SendHandler.HandleAsync(
            context,
            CreateEnvelope(MessageTypes.FriendsRequest,
                new Contracts.FriendsSendRequest("   ")));

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal("invalid_username", result.ErrorCode);
    }

    [Fact]
    public async Task Send_UnknownTarget_IsNotFound()
    {
        SeedAccounts();
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await SendHandler.HandleAsync(
            context,
            CreateEnvelope(MessageTypes.FriendsRequest,
                new Contracts.FriendsSendRequest("nobody_here")));

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal("not_found", result.ErrorCode);
    }

    // ------------------------------------------------------------------
    // friends.request — business rules
    // ------------------------------------------------------------------

    [Fact]
    public async Task Send_ValidRequest_Succeeds_AndPreservesDirection()
    {
        SeedAccounts();
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await SendHandler.HandleAsync(
            context,
            CreateEnvelope(MessageTypes.FriendsRequest,
                new Contracts.FriendsSendRequest("bob")));

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.Equal("ok", result.ErrorCode);

        // Directional semantics preserved: sender 1 → receiver 2.
        Assert.Equal((1L, 2L), _fakeFriends.LastSend);
    }

    [Fact]
    public async Task Send_SelfRequest_IsRejected()
    {
        SeedAccounts();
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        // Case-variant of the caller's own name must also be rejected.
        await SendHandler.HandleAsync(
            context,
            CreateEnvelope(MessageTypes.FriendsRequest,
                new Contracts.FriendsSendRequest("ALICE")));

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal("self_request", result.ErrorCode);
    }

    [Fact]
    public async Task Send_DuplicatePending_IsRejected()
    {
        SeedAccounts();
        _fakeFriends.SendStatus = FriendRequestSendStatus.DuplicatePending;
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await SendHandler.HandleAsync(
            context,
            CreateEnvelope(MessageTypes.FriendsRequest,
                new Contracts.FriendsSendRequest("bob")));

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal("duplicate_pending", result.ErrorCode);
    }

    [Fact]
    public async Task Send_ReversePending_IsRejected()
    {
        SeedAccounts();
        _fakeFriends.SendStatus = FriendRequestSendStatus.DuplicatePending;
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await SendHandler.HandleAsync(
            context,
            CreateEnvelope(MessageTypes.FriendsRequest,
                new Contracts.FriendsSendRequest("bob")));

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal("duplicate_pending", result.ErrorCode);
    }

    [Fact]
    public async Task Send_WithinCooldown_IsRejected()
    {
        SeedAccounts();
        _fakeFriends.SendStatus = FriendRequestSendStatus.Cooldown;
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await SendHandler.HandleAsync(
            context,
            CreateEnvelope(MessageTypes.FriendsRequest,
                new Contracts.FriendsSendRequest("bob")));

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal("cooldown", result.ErrorCode);
    }

    [Fact]
    public async Task Send_AlreadyFriends_IsRejected()
    {
        SeedAccounts();
        _fakeFriends.SendStatus = FriendRequestSendStatus.AlreadyFriends;
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await SendHandler.HandleAsync(
            context,
            CreateEnvelope(MessageTypes.FriendsRequest,
                new Contracts.FriendsSendRequest("bob")));

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal("already_friends", result.ErrorCode);
    }

    [Fact]
    public async Task Send_ReceiverVisibilityNobody_IsNotAllowed()
    {
        SeedAccounts();
        _fakeProfiles.Settings[2] = new UserSettingsRecord(
            2, true, true, true, "NOBODY");
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await SendHandler.HandleAsync(
            context,
            CreateEnvelope(MessageTypes.FriendsRequest,
                new Contracts.FriendsSendRequest("bob")));

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal("not_allowed", result.ErrorCode);
    }

    [Fact]
    public async Task Send_ReceiverVisibilityFriendsWithoutFriendship_IsNotAllowed()
    {
        SeedAccounts();
        _fakeProfiles.Settings[2] = new UserSettingsRecord(
            2, true, true, true, "FRIENDS");
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await SendHandler.HandleAsync(
            context,
            CreateEnvelope(MessageTypes.FriendsRequest,
                new Contracts.FriendsSendRequest("bob")));

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal("not_allowed", result.ErrorCode);
    }

    [Fact]
    public async Task Send_ReceiverVisibilityFriendsWithFriendship_Proceeds()
    {
        SeedAccounts();
        _fakeProfiles.Settings[2] = new UserSettingsRecord(
            2, true, true, true, "FRIENDS");
        _fakeFriends.FriendPairs.Add((1L, 2L));
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await SendHandler.HandleAsync(
            context,
            CreateEnvelope(MessageTypes.FriendsRequest,
                new Contracts.FriendsSendRequest("bob")));

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.True(result!.Success);
    }

    // ------------------------------------------------------------------
    // friends.list_incoming
    // ------------------------------------------------------------------

    [Fact]
    public async Task List_Unauthenticated_IsRejected()
    {
        var context = new FakeMessageContext();

        await ListHandler.HandleAsync(
            context,
            CreateEnvelope(MessageTypes.FriendsListIncoming,
                new Contracts.FriendsListIncomingRequest()));

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal("unauthorized", result.ErrorCode);
    }

    [Fact]
    public async Task List_ReturnsPendingIncomingRequests()
    {
        SeedAccounts();
        _fakeFriends.Incoming[10] = new FriendRequestSummary(
            10, 2, "bob", "Bob B",
            DateTimeOffset.UtcNow.AddMinutes(-5));
        _fakeFriends.Incoming[11] = new FriendRequestSummary(
            11, 3, "carol", "Carol C",
            DateTimeOffset.UtcNow.AddMinutes(-1));

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await ListHandler.HandleAsync(
            context,
            CreateEnvelope(MessageTypes.FriendsListIncoming,
                new Contracts.FriendsListIncomingRequest()));

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.Equal(2, result.Items.Count);
        Assert.Equal(10, result.Items[0].RequestId);
        Assert.Equal("bob", result.Items[0].SenderUsername);
        Assert.Equal("Bob B", result.Items[0].SenderDisplayName);
        Assert.Equal(11, result.Items[1].RequestId);
    }

    // ------------------------------------------------------------------
    // friends.respond — authorization and actions
    // ------------------------------------------------------------------

    [Fact]
    public async Task Respond_Unauthenticated_IsRejected()
    {
        var context = new FakeMessageContext();

        await RespondHandler.HandleAsync(
            context,
            CreateEnvelope(MessageTypes.FriendsRespond,
                new Contracts.FriendsRespondRequest(10, "accept")));

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal("unauthorized", result.ErrorCode);
    }

    [Fact]
    public async Task Respond_InvalidAction_IsRejected()
    {
        SeedAccounts();
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await RespondHandler.HandleAsync(
            context,
            CreateEnvelope(MessageTypes.FriendsRespond,
                new Contracts.FriendsRespondRequest(10, "maybe")));

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal("invalid_action", result.ErrorCode);
    }

    [Fact]
    public async Task Respond_Accept_Succeeds()
    {
        SeedAccounts();
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await RespondHandler.HandleAsync(
            context,
            CreateEnvelope(MessageTypes.FriendsRespond,
                new Contracts.FriendsRespondRequest(10, "accept")));

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.Equal("accepted", result.ErrorCode);
        Assert.Equal((10L, 1L, "accept"), _fakeFriends.LastRespond);
    }

    [Fact]
    public async Task Respond_Reject_Succeeds()
    {
        SeedAccounts();
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await RespondHandler.HandleAsync(
            context,
            CreateEnvelope(MessageTypes.FriendsRespond,
                new Contracts.FriendsRespondRequest(10, "reject")));

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.Equal("rejected", result.ErrorCode);
        Assert.Equal((10L, 1L, "reject"), _fakeFriends.LastRespond);
    }

    [Fact]
    public async Task Respond_NotPending_IsRejected()
    {
        SeedAccounts();
        _fakeFriends.RespondStatus = FriendRequestRespondStatus.NotPending;
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await RespondHandler.HandleAsync(
            context,
            CreateEnvelope(MessageTypes.FriendsRespond,
                new Contracts.FriendsRespondRequest(10, "accept")));

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal("not_pending", result.ErrorCode);
    }

    [Fact]
    public async Task Respond_Forbidden_IsRejected()
    {
        SeedAccounts();
        _fakeFriends.RespondStatus = FriendRequestRespondStatus.Forbidden;
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await RespondHandler.HandleAsync(
            context,
            CreateEnvelope(MessageTypes.FriendsRespond,
                new Contracts.FriendsRespondRequest(10, "accept")));

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal("forbidden", result.ErrorCode);
    }

    [Fact]
    public async Task Respond_NotFound_IsRejected()
    {
        SeedAccounts();
        _fakeFriends.RespondStatus = FriendRequestRespondStatus.NotFound;
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await RespondHandler.HandleAsync(
            context,
            CreateEnvelope(MessageTypes.FriendsRespond,
                new Contracts.FriendsRespondRequest(999, "accept")));

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal("not_found", result.ErrorCode);
    }

    // ------------------------------------------------------------------
    // RequestId correlation
    // ------------------------------------------------------------------

    [Fact]
    public async Task Send_Response_PreservesEnvelopeRequestId()
    {
        SeedAccounts();
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await SendHandler.HandleAsync(
            context,
            new ChatMessage
            {
                Version = ProtocolVersion.V1,
                Type = MessageTypes.FriendsRequest,
                RequestId = "corr-42",
                Payload = JsonSerializer.SerializeToElement(
                    new Contracts.FriendsSendRequest("bob"))
            });

        ChatMessage? sent = context.SingleSent();
        Assert.NotNull(sent);
        Assert.Equal(MessageTypes.FriendsResult, sent!.Type);
        Assert.Equal("corr-42", sent.RequestId);
    }

    // ------------------------------------------------------------------
    // M4-T3: friends.list
    // ------------------------------------------------------------------

    [Fact]
    public async Task ListFriends_Unauthenticated_IsRejected()
    {
        var context = new FakeMessageContext();

        await ListFriendsHandler.HandleAsync(
            context,
            CreateEnvelope(MessageTypes.FriendsList,
                new Contracts.FriendsListRequest()));

        ChatMessage? sent = context.SingleSent();
        Assert.NotNull(sent);
        Assert.Equal(MessageTypes.FriendsListResult, sent!.Type);

        var result = sent.GetPayload<Contracts.FriendsListResult>();
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal("unauthorized", result.ErrorCode);
    }

    [Fact]
    public async Task ListFriends_Authenticated_ReturnsFriendsWithPublicData()
    {
        SeedAccounts();
        _fakeFriends.Friends[2] = new FriendSummary(
            2, "bob", "Bob B", "/avatars/bob.png");
        _fakeFriends.Friends[3] = new FriendSummary(
            3, "carol", "Carol C", null);

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await ListFriendsHandler.HandleAsync(
            context,
            CreateEnvelope(MessageTypes.FriendsList,
                new Contracts.FriendsListRequest()));

        ChatMessage? sent = context.SingleSent();
        Assert.NotNull(sent);
        Assert.Equal(MessageTypes.FriendsListResult, sent!.Type);

        var result = sent.GetPayload<Contracts.FriendsListResult>();
        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.Equal("ok", result.ErrorCode);
        Assert.Equal(2, result.Friends.Count);

        // Ordered by username; public data only.
        Assert.Equal("bob", result.Friends[0].Username);
        Assert.Equal("Bob B", result.Friends[0].DisplayName);
        Assert.Equal("/avatars/bob.png", result.Friends[0].AvatarPath);
        Assert.Equal("carol", result.Friends[1].Username);
        Assert.Equal("Carol C", result.Friends[1].DisplayName);
        Assert.Null(result.Friends[1].AvatarPath);

        // The owner id resolved from the authenticated identity.
        Assert.Equal(1, _fakeFriends.LastListFriendsUserId);
    }

    [Fact]
    public async Task ListFriends_EmptyList_Succeeds()
    {
        SeedAccounts();
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await ListFriendsHandler.HandleAsync(
            context,
            CreateEnvelope(MessageTypes.FriendsList,
                new Contracts.FriendsListRequest()));

        var result = ReadListResult(context);
        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.Empty(result.Friends);
    }

    [Fact]
    public async Task ListFriends_Response_PreservesEnvelopeRequestId()
    {
        SeedAccounts();
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await ListFriendsHandler.HandleAsync(
            context,
            new ChatMessage
            {
                Version = ProtocolVersion.V1,
                Type = MessageTypes.FriendsList,
                RequestId = "corr-list-9",
                Payload = JsonSerializer.SerializeToElement(
                    new Contracts.FriendsListRequest())
            });

        ChatMessage? sent = context.SingleSent();
        Assert.NotNull(sent);
        Assert.Equal(MessageTypes.FriendsListResult, sent!.Type);
        Assert.Equal("corr-list-9", sent.RequestId);
    }

    // ------------------------------------------------------------------
    // M4-T3: friends.remove
    // ------------------------------------------------------------------

    [Fact]
    public async Task RemoveFriend_Unauthenticated_IsRejected()
    {
        var context = new FakeMessageContext();

        await RemoveHandler.HandleAsync(
            context,
            CreateEnvelope(MessageTypes.FriendsRemove,
                new Contracts.FriendsRemoveRequest("bob")));

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal("unauthorized", result.ErrorCode);
    }

    [Fact]
    public async Task RemoveFriend_ValidFriend_Succeeds_AndResolvesCallerFromIdentity()
    {
        SeedAccounts();
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await RemoveHandler.HandleAsync(
            context,
            CreateEnvelope(MessageTypes.FriendsRemove,
                new Contracts.FriendsRemoveRequest("bob")));

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.Equal("ok", result.ErrorCode);

        // Caller id (1) resolved from the authenticated identity,
        // friend id (2) resolved from the username.
        Assert.Equal((1L, 2L), _fakeFriends.LastRemove);
    }

    [Fact]
    public async Task RemoveFriend_UnknownUsername_IsNotFound()
    {
        SeedAccounts();
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await RemoveHandler.HandleAsync(
            context,
            CreateEnvelope(MessageTypes.FriendsRemove,
                new Contracts.FriendsRemoveRequest("nobody")));

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal("not_found", result.ErrorCode);
    }

    [Fact]
    public async Task RemoveFriend_Self_IsNotFound()
    {
        SeedAccounts();
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await RemoveHandler.HandleAsync(
            context,
            CreateEnvelope(MessageTypes.FriendsRemove,
                new Contracts.FriendsRemoveRequest("alice")));

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal("not_found", result.ErrorCode);
    }

    [Fact]
    public async Task RemoveFriend_NoFriendship_IsNotFound()
    {
        SeedAccounts();
        _fakeFriends.RemoveResult = false;
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await RemoveHandler.HandleAsync(
            context,
            CreateEnvelope(MessageTypes.FriendsRemove,
                new Contracts.FriendsRemoveRequest("bob")));

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal("not_found", result.ErrorCode);
    }

    [Fact]
    public async Task RemoveFriend_EmptyUsername_IsInvalid()
    {
        SeedAccounts();
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await RemoveHandler.HandleAsync(
            context,
            CreateEnvelope(MessageTypes.FriendsRemove,
                new Contracts.FriendsRemoveRequest("   ")));

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal("invalid_username", result.ErrorCode);
    }

    [Fact]
    public async Task RemoveFriend_Response_PreservesEnvelopeRequestId()
    {
        SeedAccounts();
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await RemoveHandler.HandleAsync(
            context,
            new ChatMessage
            {
                Version = ProtocolVersion.V1,
                Type = MessageTypes.FriendsRemove,
                RequestId = "corr-rm-3",
                Payload = JsonSerializer.SerializeToElement(
                    new Contracts.FriendsRemoveRequest("bob"))
            });

        ChatMessage? sent = context.SingleSent();
        Assert.NotNull(sent);
        Assert.Equal(MessageTypes.FriendsResult, sent!.Type);
        Assert.Equal("corr-rm-3", sent.RequestId);
    }

    /// <summary>Reads a friends.list_result from the fake context.</summary>
    private static Contracts.FriendsListResult? ReadListResult(
        FakeMessageContext context)
    {
        ChatMessage? sent = context.SingleSent();

        if (sent is null || sent.Type != MessageTypes.FriendsListResult)
            return null;

        return sent.GetPayload<Contracts.FriendsListResult>();
    }

    /// <summary>Reads a blocks.result from the fake context.</summary>
    private static Contracts.BlocksResult? ReadBlocksResult(
        FakeMessageContext context)
    {
        ChatMessage? sent = context.SingleSent();

        if (sent is null || sent.Type != MessageTypes.BlocksResult)
            return null;

        return sent.GetPayload<Contracts.BlocksResult>();
    }

    // ------------------------------------------------------------------
    // blocks.add — authentication (M4-T4 rule 1)
    // ------------------------------------------------------------------

    [Fact]
    public async Task Block_Unauthenticated_IsRejected()
    {
        var context = new FakeMessageContext();

        await BlockHandler.HandleAsync(
            context,
            CreateEnvelope(MessageTypes.BlocksAdd,
                new Contracts.BlocksAddRequest("bob")));

        var result = ReadBlocksResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal("unauthorized", result.ErrorCode);
    }

    // ------------------------------------------------------------------
    // blocks.add — success and identity resolution (M4-T4 rule 5)
    // ------------------------------------------------------------------

    [Fact]
    public async Task Block_ValidUser_Succeeds_AndResolvesCallerFromIdentity()
    {
        SeedAccounts();
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await BlockHandler.HandleAsync(
            context,
            CreateEnvelope(MessageTypes.BlocksAdd,
                new Contracts.BlocksAddRequest("bob")));

        var result = ReadBlocksResult(context);
        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.Equal("ok", result.ErrorCode);

        // Blocker id (1) resolved from the authenticated identity,
        // target id (2) resolved from the username.
        Assert.Equal((1L, 2L), _fakeFriends.LastBlock);
    }

    [Fact]
    public async Task Block_Duplicate_IsIdempotent_Success()
    {
        SeedAccounts();
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await BlockHandler.HandleAsync(
            context,
            CreateEnvelope(MessageTypes.BlocksAdd,
                new Contracts.BlocksAddRequest("bob")));

        var first = ReadBlocksResult(context);
        Assert.NotNull(first);
        Assert.True(first!.Success);

        // Second identical block: still success (idempotent, rule 9).
        var context2 = new FakeMessageContext();
        context2.TrySetAuthenticated("alice");

        await BlockHandler.HandleAsync(
            context2,
            CreateEnvelope(MessageTypes.BlocksAdd,
                new Contracts.BlocksAddRequest("bob")));

        var second = ReadBlocksResult(context2);
        Assert.NotNull(second);
        Assert.True(second!.Success);
        Assert.Equal("ok", second.ErrorCode);
    }

    // ------------------------------------------------------------------
    // blocks.add — rejections (M4-T4 rules 2, no enumeration)
    // ------------------------------------------------------------------

    [Fact]
    public async Task Block_Self_IsRejected()
    {
        SeedAccounts();
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await BlockHandler.HandleAsync(
            context,
            CreateEnvelope(MessageTypes.BlocksAdd,
                new Contracts.BlocksAddRequest("alice")));

        var result = ReadBlocksResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal("self_block", result.ErrorCode);
    }

    [Fact]
    public async Task Block_UnknownUsername_IsNotFound()
    {
        SeedAccounts();
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await BlockHandler.HandleAsync(
            context,
            CreateEnvelope(MessageTypes.BlocksAdd,
                new Contracts.BlocksAddRequest("nobody")));

        var result = ReadBlocksResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal("not_found", result.ErrorCode);
    }

    [Fact]
    public async Task Block_EmptyUsername_IsInvalid()
    {
        SeedAccounts();
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await BlockHandler.HandleAsync(
            context,
            CreateEnvelope(MessageTypes.BlocksAdd,
                new Contracts.BlocksAddRequest("   ")));

        var result = ReadBlocksResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal("invalid_username", result.ErrorCode);
    }

    [Fact]
    public async Task Block_Response_PreservesEnvelopeRequestId()
    {
        SeedAccounts();
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await BlockHandler.HandleAsync(
            context,
            new ChatMessage
            {
                Version = ProtocolVersion.V1,
                Type = MessageTypes.BlocksAdd,
                RequestId = "corr-blk-1",
                Payload = JsonSerializer.SerializeToElement(
                    new Contracts.BlocksAddRequest("bob"))
            });

        ChatMessage? sent = context.SingleSent();
        Assert.NotNull(sent);
        Assert.Equal(MessageTypes.BlocksResult, sent!.Type);
        Assert.Equal("corr-blk-1", sent.RequestId);
    }

    // ------------------------------------------------------------------
    // blocks.remove — only the blocker may unblock (M4-T4 rule 8)
    // ------------------------------------------------------------------

    [Fact]
    public async Task Unblock_Unauthenticated_IsRejected()
    {
        var context = new FakeMessageContext();

        await UnblockHandler.HandleAsync(
            context,
            CreateEnvelope(MessageTypes.BlocksRemove,
                new Contracts.BlocksRemoveRequest("bob")));

        var result = ReadBlocksResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal("unauthorized", result.ErrorCode);
    }

    [Fact]
    public async Task Unblock_ValidBlock_Succeeds_AndResolvesCallerFromIdentity()
    {
        SeedAccounts();
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await UnblockHandler.HandleAsync(
            context,
            CreateEnvelope(MessageTypes.BlocksRemove,
                new Contracts.BlocksRemoveRequest("bob")));

        var result = ReadBlocksResult(context);
        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.Equal("ok", result.ErrorCode);

        // Blocker id (1) resolved from the authenticated identity.
        Assert.Equal((1L, 2L), _fakeFriends.LastUnblock);
    }

    [Fact]
    public async Task Unblock_NotBlocked_IsNotFound()
    {
        SeedAccounts();
        _fakeFriends.UnblockStatus = UnblockUserStatus.NotFound;
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await UnblockHandler.HandleAsync(
            context,
            CreateEnvelope(MessageTypes.BlocksRemove,
                new Contracts.BlocksRemoveRequest("bob")));

        var result = ReadBlocksResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal("not_found", result.ErrorCode);
    }

    [Fact]
    public async Task Unblock_UnknownUsername_IsNotFound()
    {
        SeedAccounts();
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await UnblockHandler.HandleAsync(
            context,
            CreateEnvelope(MessageTypes.BlocksRemove,
                new Contracts.BlocksRemoveRequest("nobody")));

        var result = ReadBlocksResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal("not_found", result.ErrorCode);
    }

    [Fact]
    public async Task Unblock_EmptyUsername_IsInvalid()
    {
        SeedAccounts();
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await UnblockHandler.HandleAsync(
            context,
            CreateEnvelope(MessageTypes.BlocksRemove,
                new Contracts.BlocksRemoveRequest("   ")));

        var result = ReadBlocksResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal("invalid_username", result.ErrorCode);
    }

    [Fact]
    public async Task Unblock_Response_PreservesEnvelopeRequestId()
    {
        SeedAccounts();
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await UnblockHandler.HandleAsync(
            context,
            new ChatMessage
            {
                Version = ProtocolVersion.V1,
                Type = MessageTypes.BlocksRemove,
                RequestId = "corr-blk-2",
                Payload = JsonSerializer.SerializeToElement(
                    new Contracts.BlocksRemoveRequest("bob"))
            });

        ChatMessage? sent = context.SingleSent();
        Assert.NotNull(sent);
        Assert.Equal(MessageTypes.BlocksResult, sent!.Type);
        Assert.Equal("corr-blk-2", sent.RequestId);
    }

    // ------------------------------------------------------------------
    // blocks.list — own list only (M4-T4 rules 3, 5)
    // ------------------------------------------------------------------

    [Fact]
    public async Task BlockedList_Unauthenticated_IsRejected()
    {
        var context = new FakeMessageContext();

        await BlockedListHandler.HandleAsync(
            context,
            CreateEnvelope(MessageTypes.BlocksList,
                new Contracts.BlocksListRequest()));

        var result = ReadBlocksResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal("unauthorized", result.ErrorCode);
    }

    [Fact]
    public async Task BlockedList_Authenticated_ReturnsBlockedWithPublicData()
    {
        SeedAccounts();
        _fakeFriends.Blocked[2] = new BlockedUserSummary(
            2, "bob", "Bob B", null);

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await BlockedListHandler.HandleAsync(
            context,
            CreateEnvelope(MessageTypes.BlocksList,
                new Contracts.BlocksListRequest()));

        var result = ReadBlocksResult(context);
        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.Equal("ok", result.ErrorCode);
        Assert.Single(result.Blocked);
        Assert.Equal("bob", result.Blocked[0].Username);
        Assert.Equal("Bob B", result.Blocked[0].DisplayName);

        // The blocker id always resolves from the authenticated
        // identity, never from client input.
        Assert.Equal(1, _fakeFriends.LastListBlockedBlockerId);
    }

    [Fact]
    public async Task BlockedList_Empty_Succeeds()
    {
        SeedAccounts();
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await BlockedListHandler.HandleAsync(
            context,
            CreateEnvelope(MessageTypes.BlocksList,
                new Contracts.BlocksListRequest()));

        var result = ReadBlocksResult(context);
        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.Empty(result.Blocked);
    }

    [Fact]
    public async Task BlockedList_Response_PreservesEnvelopeRequestId()
    {
        SeedAccounts();
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await BlockedListHandler.HandleAsync(
            context,
            new ChatMessage
            {
                Version = ProtocolVersion.V1,
                Type = MessageTypes.BlocksList,
                RequestId = "corr-blk-3",
                Payload = JsonSerializer.SerializeToElement(
                    new Contracts.BlocksListRequest())
            });

        ChatMessage? sent = context.SingleSent();
        Assert.NotNull(sent);
        Assert.Equal(MessageTypes.BlocksResult, sent!.Type);
        Assert.Equal("corr-blk-3", sent.RequestId);
    }

    // ------------------------------------------------------------------
    // In-memory fakes
    // ------------------------------------------------------------------

    /// <summary>In-memory IFriendRepository fake recording calls.</summary>
    private sealed class FakeFriendRepository : IFriendRepository
    {
        public FriendRequestSendStatus SendStatus { get; set; } =
            FriendRequestSendStatus.Created;

        public FriendRequestRespondStatus RespondStatus { get; set; } =
            FriendRequestRespondStatus.Success;

        public (long Sender, long Receiver) LastSend { get; private set; }

        public (long RequestId, long Receiver, string Action) LastRespond { get; private set; }

        public Dictionary<long, FriendRequestSummary> Incoming { get; } = new();

        public List<(long, long)> FriendPairs { get; } = new();

        public Task<FriendRequestSendStatus> SendRequestAsync(
            long senderId, long receiverId,
            CancellationToken cancellationToken = default)
        {
            LastSend = (senderId, receiverId);
            return Task.FromResult(SendStatus);
        }

        public Task<IReadOnlyList<FriendRequestSummary>> ListIncomingAsync(
            long receiverId, CancellationToken cancellationToken = default)
        {
            IReadOnlyList<FriendRequestSummary> rows = Incoming.Values
                .OrderBy(r => r.CreatedAtUtc)
                .ToList();
            return Task.FromResult(rows);
        }

        public Task<IReadOnlyList<FriendRequestSummary>> ListOutgoingAsync(
            long senderId, CancellationToken cancellationToken = default)
        {
            IReadOnlyList<FriendRequestSummary> rows = Array.Empty<FriendRequestSummary>();
            return Task.FromResult(rows);
        }

        public Task<FriendRequestRespondStatus> AcceptRequestAsync(
            long requestId, long receiverId,
            CancellationToken cancellationToken = default)
        {
            LastRespond = (requestId, receiverId, "accept");
            return Task.FromResult(RespondStatus);
        }

        public Task<FriendRequestRespondStatus> RejectRequestAsync(
            long requestId, long receiverId,
            CancellationToken cancellationToken = default)
        {
            LastRespond = (requestId, receiverId, "reject");
            return Task.FromResult(RespondStatus);
        }

        public Task<bool> AreFriendsAsync(
            long userId1, long userId2,
            CancellationToken cancellationToken = default)
        {
            long id1 = Math.Min(userId1, userId2);
            long id2 = Math.Max(userId1, userId2);
            return Task.FromResult(FriendPairs.Contains((id1, id2)));
        }

        public Dictionary<long, FriendSummary> Friends { get; } = new();

        public long? LastListFriendsUserId { get; private set; }

        public (long UserId, long FriendId)? LastRemove { get; private set; }

        public bool RemoveResult { get; set; } = true;

        public Task<IReadOnlyList<FriendSummary>> ListFriendsAsync(
            long userId,
            CancellationToken cancellationToken = default)
        {
            LastListFriendsUserId = userId;
            IReadOnlyList<FriendSummary> rows = Friends.Values
                .OrderBy(f => f.Username, StringComparer.OrdinalIgnoreCase)
                .ToList();
            return Task.FromResult(rows);
        }

        public Task<bool> RemoveFriendAsync(
            long userId, long friendId,
            CancellationToken cancellationToken = default)
        {
            LastRemove = (userId, friendId);
            return Task.FromResult(RemoveResult);
        }

        // ------------------------------------------------------------------
        // M4-T4: blocking
        // ------------------------------------------------------------------

        public BlockUserStatus BlockStatus { get; set; } =
            BlockUserStatus.Created;

        public UnblockUserStatus UnblockStatus { get; set; } =
            UnblockUserStatus.Success;

        public (long Blocker, long Blocked)? LastBlock { get; private set; }

        public (long Blocker, long Blocked)? LastUnblock { get; private set; }

        public long? LastListBlockedBlockerId { get; private set; }

        public Dictionary<long, BlockedUserSummary> Blocked { get; } = new();

        public Task<BlockUserStatus> BlockUserAsync(
            long blockerId, long blockedId,
            CancellationToken cancellationToken = default)
        {
            LastBlock = (blockerId, blockedId);
            return Task.FromResult(BlockStatus);
        }

        public Task<UnblockUserStatus> UnblockUserAsync(
            long blockerId, long blockedId,
            CancellationToken cancellationToken = default)
        {
            LastUnblock = (blockerId, blockedId);
            return Task.FromResult(UnblockStatus);
        }

        public Task<IReadOnlyList<BlockedUserSummary>> ListBlockedUsersAsync(
            long blockerId,
            CancellationToken cancellationToken = default)
        {
            LastListBlockedBlockerId = blockerId;
            IReadOnlyList<BlockedUserSummary> rows = Blocked.Values
                .OrderBy(b => b.Username, StringComparer.OrdinalIgnoreCase)
                .ToList();
            return Task.FromResult(rows);
        }

        // ------------------------------------------------------------------
        // M4-T5: directional block check for private messaging
        // ------------------------------------------------------------------

        /// <summary>Result returned by the next IsBlockedAsync call.</summary>
        public bool BlockedResult { get; set; }

        public (long Blocker, long Blocked)? LastBlockCheck { get; private set; }

        public Task<bool> IsBlockedAsync(
            long blockerId, long blockedId,
            CancellationToken cancellationToken = default)
        {
            LastBlockCheck = (blockerId, blockedId);
            return Task.FromResult(BlockedResult);
        }
    }

    /// <summary>In-memory IAccountRepository fake.</summary>
    private sealed class FakeAccountRepository : IAccountRepository
    {
        public Dictionary<string, AccountRecord> Accounts { get; } =
            new(StringComparer.OrdinalIgnoreCase);

        public Task<bool> RegisterAsync(
            string username, string password, PasswordHasher hasher,
            CancellationToken cancellationToken = default)
        {
            Accounts[username] = new AccountRecord(
                Accounts.Count + 1, username,
                username.Trim().ToUpperInvariant(), [], [], 600_000);
            return Task.FromResult(true);
        }

        public Task<AccountRecord?> FindByUsernameAsync(
            string username, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(Accounts.TryGetValue(username, out var a)
                ? a
                : null);
        }
    }
}
