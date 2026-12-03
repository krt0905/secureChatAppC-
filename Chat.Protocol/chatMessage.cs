
namespace Chat.Protocol;

/// <summary>
/// Wire envelope shared by client and server.
/// Serialized with camelCase JSON inside a 4-byte big-endian
/// length-prefixed frame (see MessageFraming).
/// </summary>
/// <remarks>
/// Versioning: <see cref="Version"/> defaults to 1 when absent, so
/// legacy unversioned messages deserialize unchanged and remain
/// wire-compatible with older peers.
/// </remarks>
public sealed class ChatMessage
{
    /// <summary>Protocol version. 1 = legacy unversioned baseline.</summary>
    public int Version { get; set; } = ProtocolVersion.V1;

    public string Type { get; set; } = "";
    public string RequestId { get; set; } = "";
    public System.Text.Json.JsonElement Payload { get; set; }
}
