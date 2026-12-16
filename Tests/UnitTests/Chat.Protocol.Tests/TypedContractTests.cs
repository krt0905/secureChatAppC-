using System.Text.Json;
using Chat.Protocol;
using Xunit;

namespace Tests;

/// <summary>
/// M1-T2 tests: typed DTO serialization, JSON wire compatibility with
/// the legacy unversioned protocol, and protocol version handling.
/// </summary>
public class TypedContractTests
{
    // ------------------------------------------------------------------
    // DTO serialization round-trips
    // ------------------------------------------------------------------

    [Fact]
    public void AuthRequest_RoundTrips()
    {
        var envelope = ChatMessageExtensions.Create(
            MessageTypes.AuthLogin, "req-1", new Contracts.AuthRequest("alice", "secret"));

        var dto = envelope.GetPayload<Contracts.AuthRequest>();

        Assert.NotNull(dto);
        Assert.Equal("alice", dto.Username);
        Assert.Equal("secret", dto.Password);
    }

    [Fact]
    public void AuthResult_RoundTrips()
    {
        var envelope = ChatMessageExtensions.Create(
            MessageTypes.AuthResult, "req-2",
            new Contracts.AuthResult(true, "authenticated", "Login successful.", "Alice"));

        var dto = envelope.GetPayload<Contracts.AuthResult>();

        Assert.NotNull(dto);
        Assert.True(dto.Success);
        Assert.Equal("authenticated", dto.Code);
        Assert.Equal("Login successful.", dto.Message);
        Assert.Equal("Alice", dto.Username);
    }

    [Fact]
    public void AuthResult_NullUsername_RoundTrips()
    {
        var envelope = ChatMessageExtensions.Create(
            MessageTypes.AuthResult, "req-3",
            new Contracts.AuthResult(false, "invalid_credentials", "Invalid username or password.", null));

        var dto = envelope.GetPayload<Contracts.AuthResult>();

        Assert.NotNull(dto);
        Assert.False(dto.Success);
        Assert.Null(dto.Username);
    }

    [Fact]
    public void ChatSend_RoundTrips()
    {
        var envelope = ChatMessageExtensions.Create(
            MessageTypes.ChatSend, "req-4", new Contracts.ChatSend("hello world"));

        var dto = envelope.GetPayload<Contracts.ChatSend>();

        Assert.NotNull(dto);
        Assert.Equal("hello world", dto.Text);
    }

    [Fact]
    public void ChatReceived_RoundTrips()
    {
        var sentAt = new DateTimeOffset(2026, 12, 4, 10, 0, 0, TimeSpan.Zero);

        var envelope = ChatMessageExtensions.Create(
            MessageTypes.ChatReceive, "req-5",
            new Contracts.ChatReceived(42, "alice", "hi", sentAt));

        var dto = envelope.GetPayload<Contracts.ChatReceived>();

        Assert.NotNull(dto);
        Assert.Equal(42, dto.MessageId);
        Assert.Equal("alice", dto.Sender);
        Assert.Equal("hi", dto.Text);
        Assert.Equal(sentAt, dto.SentAtUtc);
    }

    [Fact]
    public void HistoryGet_RoundTrips_WithAndWithoutCursor()
    {
        var withCursor = ChatMessageExtensions.Create(
            MessageTypes.HistoryGet, "req-6", new Contracts.HistoryGet(50, 123));

        var withoutCursor = ChatMessageExtensions.Create(
            MessageTypes.HistoryGet, "req-7", new Contracts.HistoryGet(50, null));

        var dtoWith = withCursor.GetPayload<Contracts.HistoryGet>();
        var dtoWithout = withoutCursor.GetPayload<Contracts.HistoryGet>();

        Assert.NotNull(dtoWith);
        Assert.Equal(50, dtoWith.Limit);
        Assert.Equal(123, dtoWith.BeforeId);

        Assert.NotNull(dtoWithout);
        Assert.Equal(50, dtoWithout.Limit);
        Assert.Null(dtoWithout.BeforeId);
    }

    [Fact]
    public void HistoryResult_RoundTrips()
    {
        var sentAt = new DateTimeOffset(2026, 12, 4, 9, 30, 0, TimeSpan.Zero);

        var envelope = ChatMessageExtensions.Create(
            MessageTypes.HistoryResult, "req-8",
            new Contracts.HistoryResult(
                new[]
                {
                    new Contracts.HistoryItem(10, "alice", "first", sentAt),
                    new Contracts.HistoryItem(11, "bob", "second", sentAt)
                },
                HasMore: true));

        var dto = envelope.GetPayload<Contracts.HistoryResult>();

        Assert.NotNull(dto);
        Assert.True(dto.HasMore);
        Assert.Equal(2, dto.Messages.Count);
        Assert.Equal(10, dto.Messages[0].MessageId);
        Assert.Equal("bob", dto.Messages[1].Sender);
    }

    [Fact]
    public void PresenceChanged_RoundTrips()
    {
        var envelope = ChatMessageExtensions.Create(
            MessageTypes.PresenceChanged, "",
            new Contracts.PresenceChanged("alice", true));

        var dto = envelope.GetPayload<Contracts.PresenceChanged>();

        Assert.NotNull(dto);
        Assert.Equal("alice", dto.Username);
        Assert.True(dto.Online);
    }

    [Fact]
    public void ErrorPayload_RoundTrips()
    {
        var envelope = ChatMessageExtensions.Create(
            MessageTypes.Error, "req-9",
            new Contracts.ErrorPayload("Authentication required."));

        var dto = envelope.GetPayload<Contracts.ErrorPayload>();

        Assert.NotNull(dto);
        Assert.Equal("Authentication required.", dto.Message);
    }

    // ------------------------------------------------------------------
    // JSON wire compatibility with legacy payloads
    // ------------------------------------------------------------------

    [Fact]
    public void TypedDto_SerializesToExactLegacyFieldNames()
    {
        // Legacy server sends auth.result payload as:
        // new { success, code, message, username }
        var envelope = ChatMessageExtensions.Create(
            MessageTypes.AuthResult, "r",
            new Contracts.AuthResult(true, "authenticated", "ok", "Alice"));

        var json = JsonSerializer.SerializeToElement(
            envelope.Payload, ChatMessageExtensions.SerializerOptions);

        Assert.True(json.ValueKind == JsonValueKind.Object);
        Assert.True(json.TryGetProperty("success", out _));
        Assert.True(json.TryGetProperty("code", out _));
        Assert.True(json.TryGetProperty("message", out _));
        Assert.True(json.TryGetProperty("username", out _));
    }

    [Fact]
    public void TypedDto_MatchesLegacyAnonymousObjectJson()
    {
        // The exact anonymous-object shape the legacy server builds for
        // history.result (server.cs) must be byte-identical to the typed
        // DTO serialization.
        var sentAt = new DateTimeOffset(2026, 12, 4, 9, 30, 0, TimeSpan.Zero);

        var legacy = JsonSerializer.SerializeToElement(new
        {
            messages = new[]
            {
                new { messageId = 10L, sender = "alice", text = "first", sentAtUtc = sentAt }
            },
            hasMore = true
        });

        var typed = JsonSerializer.SerializeToElement(
            new Contracts.HistoryResult(
                new[] { new Contracts.HistoryItem(10, "alice", "first", sentAt) },
                HasMore: true),
            ChatMessageExtensions.SerializerOptions);

        Assert.Equal(legacy.GetRawText(), typed.GetRawText());
    }

    [Fact]
    public void TypedDto_ReadsLegacyAnonymousObjectPayload()
    {
        // A payload produced by the legacy server (anonymous objects,
        // camelCase) must deserialize into the typed DTO.
        var legacyPayload = JsonSerializer.SerializeToElement(new
        {
            success = true,
            code = "authenticated",
            message = "Login successful.",
            username = "Alice"
        });

        var envelope = new ChatMessage
        {
            Type = MessageTypes.AuthResult,
            RequestId = "legacy-1",
            Payload = legacyPayload
        };

        var dto = envelope.GetPayload<Contracts.AuthResult>();

        Assert.NotNull(dto);
        Assert.True(dto.Success);
        Assert.Equal("authenticated", dto.Code);
        Assert.Equal("Alice", dto.Username);
    }

    [Fact]
    public void TypedDto_ReadsLegacyHistoryPayload()
    {
        var legacyPayload = JsonSerializer.SerializeToElement(new
        {
            messages = new[]
            {
                new { messageId = 7L, sender = "bob", text = "legacy", sentAtUtc = DateTimeOffset.UtcNow }
            },
            hasMore = false
        });

        var envelope = new ChatMessage
        {
            Type = MessageTypes.HistoryResult,
            RequestId = "legacy-2",
            Payload = legacyPayload
        };

        var dto = envelope.GetPayload<Contracts.HistoryResult>();

        Assert.NotNull(dto);
        Assert.False(dto.HasMore);
        Assert.Single(dto.Messages);
        Assert.Equal(7, dto.Messages[0].MessageId);
        Assert.Equal("legacy", dto.Messages[0].Text);
    }

    // ------------------------------------------------------------------
    // Protocol version handling
    // ------------------------------------------------------------------

    [Fact]
    public void NewEnvelope_DefaultsToCurrentVersion()
    {
        var envelope = ChatMessageExtensions.Create(
            MessageTypes.ChatSend, "v", new Contracts.ChatSend("x"));

        Assert.Equal(ProtocolVersion.Current, envelope.Version);
    }

    [Fact]
    public void LegacyEnvelope_WithoutVersionField_DeserializesAsV1()
    {
        // JSON exactly as the legacy peers send it: no "version" field.
        const string legacyJson =
            """{"type":"chat.send","requestId":"abc","payload":{"text":"hi"}}""";

        var message = JsonSerializer.Deserialize<ChatMessage>(
            legacyJson, ChatMessageExtensions.SerializerOptions);

        Assert.NotNull(message);
        Assert.Equal(ProtocolVersion.V1, message.Version);
        Assert.Equal("chat.send", message.Type);
        Assert.Equal("abc", message.RequestId);
    }

    [Fact]
    public void VersionedEnvelope_SerializesAndDeserializes()
    {
        var envelope = new ChatMessage
        {
            Version = ProtocolVersion.V1,
            Type = MessageTypes.ChatSend,
            RequestId = "v1",
            Payload = JsonSerializer.SerializeToElement(new { text = "hi" })
        };

        var json = JsonSerializer.Serialize(envelope, ChatMessageExtensions.SerializerOptions);
        var roundTripped = JsonSerializer.Deserialize<ChatMessage>(
            json, ChatMessageExtensions.SerializerOptions);

        Assert.NotNull(roundTripped);
        Assert.Equal(ProtocolVersion.V1, roundTripped.Version);
        Assert.Equal("chat.send", roundTripped.Type);
    }

    [Fact]
    public void IsSupported_V1_True()
    {
        Assert.True(ProtocolVersion.IsSupported(ProtocolVersion.V1));
    }

    [Fact]
    public void IsSupported_OutOfRange_False()
    {
        Assert.False(ProtocolVersion.IsSupported(0));
        Assert.False(ProtocolVersion.IsSupported(ProtocolVersion.MaxSupported + 1));
        Assert.False(ProtocolVersion.IsSupported(int.MaxValue));
    }

    [Fact]
    public async Task VersionedEnvelope_PassesThroughFraming()
    {
        // A versioned envelope must survive the existing framing layer
        // unchanged, proving wire compatibility.
        using var stream = new MemoryStream();

        var original = ChatMessageExtensions.Create(
            MessageTypes.ChatSend, "frame-1", new Contracts.ChatSend("framed"));

        await MessageFraming.WriteAsync(stream, original);
        stream.Position = 0;

        var read = await MessageFraming.ReadAsync(stream);

        Assert.NotNull(read);
        Assert.Equal(ProtocolVersion.Current, read.Version);
        Assert.Equal(MessageTypes.ChatSend, read.Type);
        Assert.Equal("framed", read.Payload.GetProperty("text").GetString());
    }

    // ------------------------------------------------------------------
    // Payload error handling
    // ------------------------------------------------------------------

    // .NET 8 System.Text.Json binds missing JSON properties to default
    // values for record positional parameters without throwing (verified
    // empirically). These tests document that behavior so a future .NET
    // upgrade that enables strict validation surfaces here.

    [Fact]
    public void GetPayload_OnWrongShape_MissingPropertyBindsToDefault()
    {
        var envelope = new ChatMessage
        {
            Type = MessageTypes.ChatSend,
            RequestId = "bad",
            Payload = JsonSerializer.SerializeToElement(new { notText = 1 })
        };

        // Missing "text" binds to default(string) = null, no exception.
        var dto = envelope.GetPayload<Contracts.ChatSend>();

        Assert.NotNull(dto);
        Assert.Null(dto.Text);
    }

    [Fact]
    public void TryGetPayload_OnWrongShape_MissingPropertyReturnsDto()
    {
        var envelope = new ChatMessage
        {
            Type = MessageTypes.ChatSend,
            RequestId = "bad",
            Payload = JsonSerializer.SerializeToElement(new { notText = 1 })
        };

        var ok = envelope.TryGetPayload<Contracts.ChatSend>(out var payload);

        // Deserialization succeeds structurally; the DTO has a null Text.
        // Callers must validate required fields themselves on .NET 8.
        Assert.True(ok);
        Assert.NotNull(payload);
        Assert.Null(payload.Text);
    }

    [Fact]
    public void TryGetPayload_OnMalformedJson_ReturnsFalse()
    {
        // Truly malformed JSON (not just missing fields) must be caught.
        var envelope = new ChatMessage
        {
            Type = MessageTypes.ChatSend,
            RequestId = "malformed",
            // A JSON string where an object is expected.
            Payload = JsonSerializer.SerializeToElement("not-an-object")
        };

        var ok = envelope.TryGetPayload<Contracts.ChatSend>(out var payload);

        Assert.False(ok);
        Assert.Null(payload);
    }

    [Fact]
    public void GetPayload_OnNullPayload_ReturnsNull()
    {
        var envelope = new ChatMessage
        {
            Type = MessageTypes.Error,
            RequestId = "null",
            Payload = JsonSerializer.SerializeToElement<object?>(null)
        };

        Assert.Null(envelope.GetPayload<Contracts.ErrorPayload>());
    }

    [Fact]
    public void MessageTypes_MatchLegacyWireStrings()
    {
        // Guard against accidental renaming of wire strings.
        Assert.Equal("auth.register", MessageTypes.AuthRegister);
        Assert.Equal("auth.login", MessageTypes.AuthLogin);
        Assert.Equal("auth.result", MessageTypes.AuthResult);
        Assert.Equal("chat.send", MessageTypes.ChatSend);
        Assert.Equal("chat.receive", MessageTypes.ChatReceive);
        Assert.Equal("chat.system", MessageTypes.ChatSystem);
        Assert.Equal("history.get", MessageTypes.HistoryGet);
        Assert.Equal("history.result", MessageTypes.HistoryResult);
        Assert.Equal("presence.list", MessageTypes.PresenceList);
        Assert.Equal("presence.changed", MessageTypes.PresenceChanged);
        Assert.Equal("error", MessageTypes.Error);
    }

    // ------------------------------------------------------------------
    // Username privacy (P0): additive display-name fields are
    // wire-compatible — legacy payloads without the new fields
    // deserialize with an empty display name, and new payloads carry
    // the display name alongside the (routing-only) username.
    // ------------------------------------------------------------------

    [Fact]
    public void PrivateMessageItem_LegacyPayloadWithoutDisplayName_DeserializesEmpty()
    {
        var legacyPayload = JsonSerializer.SerializeToElement(new
        {
            success = true,
            code = "ok",
            message = "History loaded.",
            messages = new[]
            {
                new
                {
                    messageId = 7L,
                    senderAccountId = 3L,
                    senderUsername = "alice",
                    text = "hi",
                    createdAtUtc = DateTimeOffset.UtcNow,
                    messageType = "TEXT"
                }
            },
            hasMore = false
        });

        var envelope = new ChatMessage
        {
            Type = MessageTypes.PrivateHistoryResult,
            RequestId = "privacy-1",
            Payload = legacyPayload
        };

        var dto = envelope.GetPayload<Contracts.PrivateHistoryResult>();

        Assert.NotNull(dto);
        Assert.Single(dto.Messages);
        Assert.Equal("alice", dto.Messages[0].SenderUsername);
        Assert.Equal(string.Empty, dto.Messages[0].SenderDisplayName);
    }

    [Fact]
    public void PrivateMessageItem_WithDisplayName_RoundTrips()
    {
        var envelope = ChatMessageExtensions.Create(
            MessageTypes.PrivateHistoryResult, "privacy-2",
            new Contracts.PrivateHistoryResult(
                true, "ok", "History loaded.",
                new[]
                {
                    new Contracts.PrivateMessageItem(
                        7, 3, "alice", "hi", DateTimeOffset.UtcNow,
                        "TEXT", "Alice Display")
                },
                HasMore: false));

        var dto = envelope.GetPayload<Contracts.PrivateHistoryResult>();

        Assert.NotNull(dto);
        Assert.Equal("Alice Display", dto.Messages[0].SenderDisplayName);
        Assert.Equal("alice", dto.Messages[0].SenderUsername);
    }

    [Fact]
    public void GroupMessageItem_LegacyPayloadWithoutDisplayName_DeserializesEmpty()
    {
        var legacyPayload = JsonSerializer.SerializeToElement(new
        {
            success = true,
            code = "ok",
            message = "History loaded.",
            messages = new[]
            {
                new
                {
                    messageId = 9L,
                    senderAccountId = 4L,
                    senderUsername = "bob",
                    text = "hello",
                    createdAtUtc = DateTimeOffset.UtcNow,
                    messageType = "TEXT"
                }
            },
            hasMore = false
        });

        var envelope = new ChatMessage
        {
            Type = MessageTypes.GroupsHistoryResult,
            RequestId = "privacy-3",
            Payload = legacyPayload
        };

        var dto = envelope.GetPayload<Contracts.GroupHistoryResult>();

        Assert.NotNull(dto);
        Assert.Single(dto.Messages);
        Assert.Equal("bob", dto.Messages[0].SenderUsername);
        Assert.Equal(string.Empty, dto.Messages[0].SenderDisplayName);
    }

    [Fact]
    public void PrivateReceivedEvent_LegacyPayloadWithoutDisplayName_DeserializesEmpty()
    {
        var legacyPayload = JsonSerializer.SerializeToElement(new
        {
            messageId = 11L,
            conversationId = 5L,
            senderAccountId = 3L,
            senderUsername = "alice",
            text = "push",
            createdAtUtc = DateTimeOffset.UtcNow,
            messageType = "TEXT"
        });

        var envelope = new ChatMessage
        {
            Type = MessageTypes.PrivateReceived,
            RequestId = "",
            Payload = legacyPayload
        };

        var dto = envelope.GetPayload<Contracts.PrivateReceivedEvent>();

        Assert.NotNull(dto);
        Assert.Equal("alice", dto.SenderUsername);
        Assert.Equal(string.Empty, dto.SenderDisplayName);
    }

    [Fact]
    public void GroupReceivedEvent_WithDisplayName_RoundTrips()
    {
        var envelope = ChatMessageExtensions.Create(
            MessageTypes.GroupsReceived, "",
            new Contracts.GroupReceivedEvent(
                12, 6, "Nhóm test", 4, "bob", "hello",
                DateTimeOffset.UtcNow, "TEXT", "Bob Display"));

        var dto = envelope.GetPayload<Contracts.GroupReceivedEvent>();

        Assert.NotNull(dto);
        Assert.Equal("Bob Display", dto.SenderDisplayName);
        Assert.Equal("bob", dto.SenderUsername);
    }

    [Fact]
    public void GroupInvitationItem_LegacyPayloadWithoutDisplayName_DeserializesEmpty()
    {
        var legacyPayload = JsonSerializer.SerializeToElement(new
        {
            success = true,
            code = "ok",
            message = "You have 1 group invitation(s).",
            items = new[]
            {
                new
                {
                    invitationId = 21L,
                    conversationId = 8L,
                    groupName = "Nhóm",
                    inviterUsername = "carol",
                    createdAtUtc = DateTimeOffset.UtcNow,
                    status = "INVITED"
                }
            }
        });

        var envelope = new ChatMessage
        {
            Type = MessageTypes.GroupsInvitationResult,
            RequestId = "privacy-4",
            Payload = legacyPayload
        };

        var dto = envelope.GetPayload<Contracts.GroupsInvitationResult>();

        Assert.NotNull(dto);
        Assert.Single(dto.Items);
        Assert.Equal("carol", dto.Items[0].InviterUsername);
        Assert.Equal(string.Empty, dto.Items[0].InviterDisplayName);
    }

    [Fact]
    public void GroupApprovalItem_WithDisplayNames_RoundTrips()
    {
        var envelope = ChatMessageExtensions.Create(
            MessageTypes.GroupsApprovalResult, "privacy-5",
            new Contracts.GroupsApprovalResult(
                true, "ok", "You have 1 pending approval(s).",
                new[]
                {
                    new Contracts.GroupApprovalItem(
                        22, 8, "Nhóm", "dave", "carol",
                        DateTimeOffset.UtcNow,
                        "Dave Display", "Carol Display")
                }));

        var dto = envelope.GetPayload<Contracts.GroupsApprovalResult>();

        Assert.NotNull(dto);
        Assert.Single(dto.Items);
        Assert.Equal("Dave Display", dto.Items[0].InvitedDisplayName);
        Assert.Equal("Carol Display", dto.Items[0].InviterDisplayName);
        // Usernames remain for identity/routing (never rendered).
        Assert.Equal("dave", dto.Items[0].InvitedUsername);
        Assert.Equal("carol", dto.Items[0].InviterUsername);
    }
}
