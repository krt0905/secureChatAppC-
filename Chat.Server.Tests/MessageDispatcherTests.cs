using System.Text.Json;
using Chat.Protocol;
using Chat.Server;
using Chat.Server.Handlers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Chat.Server.Tests;

/// <summary>
/// M1-T3 dispatcher unit tests. Pure in-memory: no TCP, no SslStream,
/// no TLS handshake, no PostgreSQL. Uses FakeMessageContext.
/// </summary>
public class MessageDispatcherTests
{
    private static MessageDispatcher CreateDispatcher(
        params IMessageHandler[] handlers)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        foreach (var handler in handlers)
            services.AddSingleton(handler);
        services.AddSingleton<MessageDispatcher>();

        return services.BuildServiceProvider()
            .GetRequiredService<MessageDispatcher>();
    }

    private static ChatMessage CreateMessage(
        string type, int version = ProtocolVersion.V1) =>
        new()
        {
            Version = version,
            Type = type,
            RequestId = "req-1",
            Payload = JsonSerializer.SerializeToElement(new { })
        };

    [Fact]
    public void FindHandler_RegisteredType_ReturnsHandler()
    {
        var handler = new StubHandler(MessageTypes.ChatSend);
        var dispatcher = CreateDispatcher(handler);

        Assert.Same(handler, dispatcher.FindHandler(MessageTypes.ChatSend));
    }

    [Fact]
    public void FindHandler_UnknownType_ReturnsNull()
    {
        var dispatcher = CreateDispatcher(new StubHandler(MessageTypes.ChatSend));

        Assert.Null(dispatcher.FindHandler("unknown.type"));
    }

    [Fact]
    public void Constructor_DuplicateMessageType_Throws()
    {
        Assert.Throws<InvalidOperationException>(() =>
            CreateDispatcher(
                new StubHandler(MessageTypes.ChatSend),
                new StubHandler(MessageTypes.ChatSend)));
    }

    [Fact]
    public async Task DispatchAsync_RegisteredType_InvokesHandler()
    {
        var handler = new StubHandler(MessageTypes.ChatSend);
        var dispatcher = CreateDispatcher(handler);
        var context = new FakeMessageContext();

        bool handled = await dispatcher.DispatchAsync(
            context, CreateMessage(MessageTypes.ChatSend));

        Assert.True(handled);
        Assert.Equal(1, handler.CallCount);
    }

    [Fact]
    public async Task DispatchAsync_UnknownType_ReturnsFalse_NoHandlerInvoked()
    {
        var handler = new StubHandler(MessageTypes.ChatSend);
        var dispatcher = CreateDispatcher(handler);
        var context = new FakeMessageContext();

        bool handled = await dispatcher.DispatchAsync(
            context, CreateMessage("unknown.type"));

        Assert.False(handled);
        Assert.Equal(0, handler.CallCount);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(99)]
    [InlineData(int.MaxValue)]
    public async Task DispatchAsync_UnsupportedVersion_SendsError_DoesNotInvokeHandler(
        int version)
    {
        var handler = new StubHandler(MessageTypes.ChatSend);
        var dispatcher = CreateDispatcher(handler);
        var context = new FakeMessageContext();

        bool handled = await dispatcher.DispatchAsync(
            context, CreateMessage(MessageTypes.ChatSend, version));

        // Version gate "handles" the message by rejecting it.
        Assert.True(handled);
        Assert.Equal(0, handler.CallCount);
        Assert.Single(context.Sent);
        Assert.Equal(MessageTypes.Error, context.Sent[0].Type);
    }

    [Fact]
    public async Task DispatchAsync_UnsupportedVersion_ErrorMentionsVersion()
    {
        var dispatcher = CreateDispatcher(new StubHandler(MessageTypes.ChatSend));
        var context = new FakeMessageContext();

        await dispatcher.DispatchAsync(
            context, CreateMessage(MessageTypes.ChatSend, version: 7));

        ChatMessage response = Assert.Single(context.Sent);
        Assert.Equal(MessageTypes.Error, response.Type);
        Assert.Contains("7", response.Payload.GetProperty("message").GetString());
    }

    [Fact]
    public async Task DispatchAsync_SupportedVersion_PassesThrough()
    {
        var handler = new StubHandler(MessageTypes.ChatSend);
        var dispatcher = CreateDispatcher(handler);
        var context = new FakeMessageContext();

        await dispatcher.DispatchAsync(
            context, CreateMessage(MessageTypes.ChatSend, ProtocolVersion.V1));

        Assert.Equal(1, handler.CallCount);
    }

    private sealed class StubHandler : IMessageHandler
    {
        public StubHandler(string messageType)
        {
            MessageType = messageType;
        }

        public string MessageType { get; }

        public int CallCount { get; private set; }

        public Task HandleAsync(IMessageContext context, ChatMessage message)
        {
            CallCount++;
            return Task.CompletedTask;
        }
    }
}
