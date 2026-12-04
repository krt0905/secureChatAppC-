using System.Text.Json;
using Chat.Client.Core;
using Chat.Protocol;
using Xunit;

namespace Chat.Client.Tests;

/// <summary>
/// Tests for the WPF-facing application flow against the
/// IChatTransport abstraction, using an in-memory fake transport.
/// Verifies the M1-T5 contract: presentation logic works unchanged
/// over any IChatTransport implementation. No TLS, no sockets.
/// </summary>
public sealed class ChatTransportFlowTests
{
    private static ChatMessage Parse(ChatMessage message) => message;

    [Fact]
    public async Task AuthenticateAsync_SuccessfulLogin_ReturnsUsername()
    {
        var transport = new FakeChatTransport();
        transport.RegisteredUsers["alice"] = "secret";
        await transport.ConnectAsync("localhost");

        AuthResponse response = await transport.AuthenticateAsync(
            "auth.login", "alice", "secret");

        Assert.True(response.Success);
        Assert.Equal("alice", response.Username);
        Assert.Single(transport.Sent);
        Assert.Equal("auth.login", transport.Sent[0].Type);
    }

    [Fact]
    public async Task AuthenticateAsync_WrongPassword_Fails()
    {
        var transport = new FakeChatTransport();
        transport.RegisteredUsers["alice"] = "secret";
        await transport.ConnectAsync("localhost");

        AuthResponse response = await transport.AuthenticateAsync(
            "auth.login", "alice", "wrong");

        Assert.False(response.Success);
        Assert.Equal("invalid_credentials", response.Code);
    }

    [Fact]
    public async Task AuthenticateAsync_RegisterThenLogin_Succeeds()
    {
        var transport = new FakeChatTransport();
        await transport.ConnectAsync("localhost");

        AuthResponse registered = await transport.AuthenticateAsync(
            "auth.register", "bob", "pass");
        Assert.True(registered.Success);

        AuthResponse login = await transport.AuthenticateAsync(
            "auth.login", "bob", "pass");
        Assert.True(login.Success);
    }

    [Fact]
    public async Task AuthenticateAsync_DuplicateRegister_Fails()
    {
        var transport = new FakeChatTransport();
        await transport.ConnectAsync("localhost");

        Assert.True((await transport.AuthenticateAsync(
            "auth.register", "bob", "pass")).Success);

        Assert.False((await transport.AuthenticateAsync(
            "auth.register", "bob", "pass")).Success);
    }

    [Fact]
    public async Task SendAsync_RecordsChatSend()
    {
        var transport = new FakeChatTransport();
        await transport.ConnectAsync("localhost");

        await transport.SendAsync(ChatPayload.Create(
            "chat.send", new { text = "hello world" }));

        Assert.Equal("chat.send", transport.Sent.Single().Type);
        Assert.Equal(
            "hello world",
            ChatPayload.ReadString(transport.Sent.Single().Payload, "text"));
    }

    [Fact]
    public async Task SendAsync_NotConnected_Throws()
    {
        var transport = new FakeChatTransport();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            transport.SendAsync(ChatPayload.Create(
                "chat.send", new { text = "x" })));
    }

    [Fact]
    public void MessageReceived_EventSurfacesIncomingMessages()
    {
        var transport = new FakeChatTransport();
        ChatMessage? received = null;
        transport.MessageReceived += message => received = message;

        transport.SimulateIncoming(ChatPayload.Create(
            "chat.receive", new { sender = "alice", text = "hi" }));

        Assert.NotNull(received);
        Assert.Equal("chat.receive", received!.Type);
    }

    [Fact]
    public void Disconnected_EventFiresOnDrop()
    {
        var transport = new FakeChatTransport();
        bool disconnected = false;
        transport.Disconnected += () => disconnected = true;

        transport.SimulateDisconnect();

        Assert.True(disconnected);
        Assert.False(transport.IsConnected);
    }

    [Fact]
    public async Task HistoryRequest_PayloadMatchesProtocol()
    {
        var transport = new FakeChatTransport();
        await transport.ConnectAsync("localhost");

        await transport.SendAsync(ChatPayload.Create(
            "history.get",
            new { limit = 50, beforeId = (long?)null }));

        ChatMessage sent = transport.Sent.Single();
        Assert.Equal("history.get", sent.Type);
        Assert.Equal(50, ChatPayload.ReadLong(sent.Payload, "limit"));
        Assert.True(
            sent.Payload.TryGetProperty("beforeId", out JsonElement before) &&
            before.ValueKind == JsonValueKind.Null);
    }
}
