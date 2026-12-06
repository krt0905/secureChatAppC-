using System.Text.Json;
using Chat.Protocol;
using Chat.Server;
using Chat.Server.Core.Profiles;
using Chat.Server.Handlers;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Chat.Server.Tests;

/// <summary>
/// M3-T3 final verification regression tests: these exercise
/// <see cref="MessageDispatcher"/> (the real routing path used by the
/// TCP server) rather than calling handlers directly.
///
/// They exist because UserProfileHandlerTests invoke
/// UserProfileMessageHandler.HandleAsync directly and therefore never
/// exercised the registry — which is how the missing
/// "users.update_profile" registration (silent drop, client timeout)
/// escaped detection.
/// </summary>
public class MessageDispatcherRoutingTests : IDisposable
{
    private readonly ServiceProvider _provider;
    private readonly FakeUserProfileRepository _fakeProfiles;

    public MessageDispatcherRoutingTests()
    {
        _fakeProfiles = new FakeUserProfileRepository();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IUserProfileRepository>(_fakeProfiles);
        services.AddSingleton<UserProfileMessageHandler>();
        services.AddSingleton<UserProfileUpdateMessageHandler>();
        services.AddSingleton<UserSearchMessageHandler>();
        // Mirror ServerServiceConfig: the dispatcher resolves
        // IEnumerable<IMessageHandler>, so each handler must also be
        // registered under the interface.
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<UserProfileMessageHandler>());
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<UserProfileUpdateMessageHandler>());
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<UserSearchMessageHandler>());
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

    private static Contracts.UsersProfileResult? ReadProfileResult(
        FakeMessageContext context)
    {
        ChatMessage? sent = context.SingleSent();

        if (sent is null || sent.Type != MessageTypes.UsersProfileResult)
            return null;

        return sent.GetPayload<Contracts.UsersProfileResult>();
    }

    [Fact]
    public async Task UsersGetProfile_RoutesToHandler_AndReplies()
    {
        _fakeProfiles.Profiles["alice"] = new UserProfileRecord(
            1, "alice", "Alice A", null, null);

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.UsersGetProfile, new { }));

        Assert.True(handled);

        var result = ReadProfileResult(context);
        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.Equal("alice", result.Username);
        Assert.Equal("Alice A", result.DisplayName);
    }

    [Fact]
    public async Task UsersUpdateProfile_RoutesToHandler_AndReplies()
    {
        // Regression: before the fix no handler was registered for
        // users.update_profile, DispatchAsync returned false without
        // sending anything, and the client timed out.
        _fakeProfiles.Profiles["alice"] = new UserProfileRecord(
            1, "alice", "Alice A", null, null);

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(
                MessageTypes.UsersUpdateProfile,
                new { displayName = "Alice Updated" }));

        Assert.True(handled);

        var result = ReadProfileResult(context);
        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.Equal("updated", result.ErrorCode);
        Assert.Equal("Alice Updated", result.DisplayName);
        Assert.Equal("Alice Updated", _fakeProfiles.Profiles["alice"].DisplayName);
    }

    [Fact]
    public async Task UpdateProfile_Response_PreservesRequestId()
    {
        _fakeProfiles.Profiles["alice"] = new UserProfileRecord(
            1, "alice", "Alice A", null, null);

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(
                MessageTypes.UsersUpdateProfile,
                new { displayName = "Alice Updated" },
                requestId: "corr-42"));

        ChatMessage? sent = context.SingleSent();
        Assert.NotNull(sent);
        Assert.Equal(MessageTypes.UsersProfileResult, sent!.Type);
        Assert.Equal("corr-42", sent.RequestId);
    }

    [Fact]
    public async Task UnknownMessageType_SendsError_NotSilent()
    {
        // Regression: unknown types used to be dropped silently
        // (DispatchAsync returned false with no response), leaving
        // clients to time out.
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope("users.does_not_exist", new { }));

        Assert.False(handled);

        ChatMessage? sent = context.SingleSent();
        Assert.NotNull(sent);
        Assert.Equal(MessageTypes.Error, sent!.Type);
        Assert.Equal("req-1", sent.RequestId);
        Assert.Contains("users.does_not_exist", sent.Payload.ToString());
    }

    [Fact]
    public async Task Unauthenticated_UpdateProfile_IsRejected_ByDispatcher()
    {
        var context = new FakeMessageContext();

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(
                MessageTypes.UsersUpdateProfile,
                new { displayName = "Hacked Name" }));

        Assert.True(handled);

        var result = ReadProfileResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal("unauthorized", result.ErrorCode);
        Assert.Null(result.Username);
    }

    // ------------------------------------------------------------------
    // M4-T1: users.search routing
    // ------------------------------------------------------------------

    [Fact]
    public async Task UsersSearch_RoutesToHandler_AndReplies()
    {
        // Regression guard for the M3-T3 dispatcher lesson: users.search
        // must have its own registration so the envelope is routed and
        // answered instead of being silently dropped.
        _fakeProfiles.Profiles["alice"] = new UserProfileRecord(
            1, "alice", "Alice A", null, null);
        _fakeProfiles.Profiles["bob"] = new UserProfileRecord(
            2, "bob", "Bob B", null, null);

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.UsersSearch, new { query = "bob" }));

        Assert.True(handled);

        ChatMessage? sent = context.SingleSent();
        Assert.NotNull(sent);
        Assert.Equal(MessageTypes.UsersSearchResult, sent!.Type);

        var result = sent.GetPayload<Contracts.UsersSearchResult>();
        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.Contains(result.Users, u => u.Username == "bob");
        Assert.DoesNotContain(result.Users, u => u.Username == "alice");
    }

    [Fact]
    public async Task UsersSearch_Response_PreservesRequestId()
    {
        _fakeProfiles.Profiles["bob"] = new UserProfileRecord(
            2, "bob", "Bob B", null, null);

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(
                MessageTypes.UsersSearch,
                new { query = "bob" },
                requestId: "corr-search-9"));

        ChatMessage? sent = context.SingleSent();
        Assert.NotNull(sent);
        Assert.Equal(MessageTypes.UsersSearchResult, sent!.Type);
        Assert.Equal("corr-search-9", sent.RequestId);
    }

    [Fact]
    public async Task Unauthenticated_UsersSearch_IsRejected_ByDispatcher()
    {
        var context = new FakeMessageContext();

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.UsersSearch, new { query = "bob" }));

        Assert.True(handled);

        ChatMessage? sent = context.SingleSent();
        Assert.NotNull(sent);
        Assert.Equal(MessageTypes.UsersSearchResult, sent!.Type);

        var result = sent.GetPayload<Contracts.UsersSearchResult>();
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal("unauthorized", result.ErrorCode);
    }
}
