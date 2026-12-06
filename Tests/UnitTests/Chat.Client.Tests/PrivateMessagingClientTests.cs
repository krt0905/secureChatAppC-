using Chat.Client.Core;
using Chat.Protocol;
using Xunit;

namespace Chat.Client.Tests;

/// <summary>
/// M4-T5 client-side tests for private messaging over the
/// IChatTransport abstraction, using the in-memory fake transport.
/// No TLS, no sockets, no database. Covers: send success, blocked
/// recipient, self-message, failure flag, history pagination, and the
/// private.received push event surfacing through MessageReceived.
/// </summary>
public sealed class PrivateMessagingClientTests
{
    [Fact]
    public async Task SendPrivateMessage_Success_ReturnsIds()
    {
        var transport = new FakeChatTransport();
        await transport.ConnectAsync("localhost");

        var operationId = Guid.NewGuid();

        Contracts.PrivateSendResult result = await transport.SendPrivateMessageAsync(
            null, "bob", operationId, "hello");

        Assert.True(result.Success);
        Assert.Equal(Contracts.PrivateStatus.Ok, result.ErrorCode);
        Assert.True(result.MessageId > 0);
        Assert.True(result.ConversationId > 0);
        Assert.Equal(operationId, result.OperationId);

        // The request went out on the wire with the right type.
        ChatMessage sent = transport.Sent.Single(m => m.Type == MessageTypes.PrivateSend);
        Assert.Equal("bob", ChatPayload.ReadString(sent.Payload, "recipientUsername"));
        Assert.Equal("hello", ChatPayload.ReadString(sent.Payload, "text"));
    }

    [Fact]
    public async Task SendPrivateMessage_BlockedRecipient_ReturnsBlocked()
    {
        var transport = new FakeChatTransport();
        await transport.ConnectAsync("localhost");
        transport.BlockedMe["bob"] = true;

        Contracts.PrivateSendResult result = await transport.SendPrivateMessageAsync(
            null, "bob", Guid.NewGuid(), "hello");

        Assert.False(result.Success);
        Assert.Equal(Contracts.PrivateStatus.Blocked, result.ErrorCode);
    }

    [Fact]
    public async Task SendPrivateMessage_Self_ReturnsSelfMessage()
    {
        var transport = new FakeChatTransport();
        await transport.ConnectAsync("localhost");

        Contracts.PrivateSendResult result = await transport.SendPrivateMessageAsync(
            null, "self", Guid.NewGuid(), "hello");

        Assert.False(result.Success);
        Assert.Equal(Contracts.PrivateStatus.SelfMessage, result.ErrorCode);
    }

    [Fact]
    public async Task SendPrivateMessage_FailureFlag_ReturnsUnauthorized()
    {
        var transport = new FakeChatTransport();
        await transport.ConnectAsync("localhost");
        transport.FailPrivateRequests = true;

        Contracts.PrivateSendResult result = await transport.SendPrivateMessageAsync(
            null, "bob", Guid.NewGuid(), "hello");

        Assert.False(result.Success);
        Assert.Equal(Contracts.PrivateStatus.Unauthorized, result.ErrorCode);
    }

    [Fact]
    public async Task GetPrivateHistory_ReturnsPage()
    {
        var transport = new FakeChatTransport();
        await transport.ConnectAsync("localhost");

        await transport.SendPrivateMessageAsync(null, "bob", Guid.NewGuid(), "one");
        await transport.SendPrivateMessageAsync(null, "bob", Guid.NewGuid(), "two");

        Contracts.PrivateHistoryResult history = await transport.GetPrivateHistoryAsync(
            1, null, 50);

        Assert.True(history.Success);
        Assert.Equal(2, history.Messages.Count);
        Assert.Equal("one", history.Messages[0].Text);
        Assert.Equal("two", history.Messages[1].Text);
    }

    [Fact]
    public async Task GetPrivateHistory_KeysetPagination_WalksPages()
    {
        var transport = new FakeChatTransport();
        await transport.ConnectAsync("localhost");

        for (int i = 1; i <= 3; i++)
        {
            await transport.SendPrivateMessageAsync(
                null, "bob", Guid.NewGuid(), $"msg-{i}");
        }

        var newest = await transport.GetPrivateHistoryAsync(1, null, 2);
        Assert.Equal(2, newest.Messages.Count);
        Assert.Equal("msg-2", newest.Messages[0].Text);
        Assert.Equal("msg-3", newest.Messages[1].Text);

        var older = await transport.GetPrivateHistoryAsync(
            1, newest.Messages[0].MessageId, 2);
        Assert.Single(older.Messages);
        Assert.Equal("msg-1", older.Messages[0].Text);
    }

    [Fact]
    public void PrivateReceived_EventSurfacesIncomingMessages()
    {
        var transport = new FakeChatTransport();
        ChatMessage? received = null;
        transport.MessageReceived += message => received = message;

        transport.SimulateIncoming(ChatPayload.Create(
            MessageTypes.PrivateReceived,
            new
            {
                messageId = 7L,
                conversationId = 3L,
                senderAccountId = 1L,
                senderUsername = "alice",
                text = "hi",
                createdAtUtc = DateTimeOffset.UtcNow
            }));

        Assert.NotNull(received);
        Assert.Equal(MessageTypes.PrivateReceived, received!.Type);
        Assert.Equal(7, ChatPayload.ReadLong(received.Payload, "messageId"));
        Assert.Equal(3, ChatPayload.ReadLong(received.Payload, "conversationId"));
        Assert.Equal("alice", ChatPayload.ReadString(received.Payload, "senderUsername"));
    }
}
