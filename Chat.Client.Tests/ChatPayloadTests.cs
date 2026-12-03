using System.Text.Json;
using Chat.Client.Core;
using Chat.Protocol;
using Xunit;

namespace Chat.Client.Tests;

/// <summary>
/// Unit tests for the shared client payload helpers.
/// Pure in-memory: no sockets, no TLS, no database.
/// </summary>
public sealed class ChatPayloadTests
{
    [Fact]
    public void Create_SetsTypeRequestIdAndPayload()
    {
        ChatMessage message = ChatPayload.Create(
            "chat.send", new { text = "hello" });

        Assert.Equal("chat.send", message.Type);
        Assert.False(string.IsNullOrWhiteSpace(message.RequestId));
        Assert.Equal("hello", ChatPayload.ReadString(message.Payload, "text"));
    }

    [Fact]
    public void Create_GeneratesUniqueRequestIds()
    {
        ChatMessage first = ChatPayload.Create("a", new { });
        ChatMessage second = ChatPayload.Create("a", new { });

        Assert.NotEqual(first.RequestId, second.RequestId);
    }

    [Fact]
    public void ReadString_MissingProperty_ReturnsNull()
    {
        JsonElement payload = JsonSerializer.SerializeToElement(
            new { name = "alice" });

        Assert.Equal("alice", ChatPayload.ReadString(payload, "name"));
        Assert.Null(ChatPayload.ReadString(payload, "missing"));
    }

    [Fact]
    public void ReadBool_OnlyTrueIsTrue()
    {
        JsonElement payload = JsonSerializer.SerializeToElement(
            new { yes = true, no = false });

        Assert.True(ChatPayload.ReadBool(payload, "yes"));
        Assert.False(ChatPayload.ReadBool(payload, "no"));
        Assert.False(ChatPayload.ReadBool(payload, "missing"));
    }

    [Fact]
    public void ReadLong_ParsesNumbers()
    {
        JsonElement payload = JsonSerializer.SerializeToElement(
            new { id = 42 });

        Assert.Equal(42L, ChatPayload.ReadLong(payload, "id"));
        Assert.Null(ChatPayload.ReadLong(payload, "missing"));
    }
}
