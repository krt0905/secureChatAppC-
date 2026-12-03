using System.Text.Json;
using Chat.Protocol;

namespace Chat.Client.Core;

/// <summary>
/// Shared JSON payload helpers for client-side message construction
/// and parsing. Kept free of transport concerns so both the
/// Application layer and unit tests can use them without sockets.
/// </summary>
public static class ChatPayload
{
    /// <summary>Builds a framed message with a serialized payload.</summary>
    public static ChatMessage Create<T>(string type, T payload)
    {
        using JsonDocument document = JsonDocument.Parse(
            JsonSerializer.Serialize(payload));

        return new ChatMessage
        {
            Type = type,
            RequestId = Guid.NewGuid().ToString("N"),
            Payload = document.RootElement.Clone()
        };
    }

    public static string? ReadString(
        JsonElement payload, string name)
    {
        return payload.TryGetProperty(name, out var element) &&
               element.ValueKind == JsonValueKind.String
            ? element.GetString()
            : null;
    }

    public static bool ReadBool(
        JsonElement payload, string name)
    {
        return payload.TryGetProperty(name, out var element) &&
               element.ValueKind == JsonValueKind.True;
    }

    public static long? ReadLong(
        JsonElement payload, string name)
    {
        return payload.TryGetProperty(name, out var value) &&
               value.ValueKind == JsonValueKind.Number &&
               value.TryGetInt64(out long result)
            ? result
            : null;
    }
}
