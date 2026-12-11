namespace Chat.Server.Core;

/// <summary>Conversation type discriminator values stored in the
/// conversations.type column (M2-T2).</summary>
public static class ConversationTypes
{
    public const string Private = "PRIVATE";
    public const string Group = "GROUP";
}

/// <summary>
/// Server-resolved scope of one attachment message (M6-T2d-1): the
/// conversation the message lives in, the canonical PRIVATE pair ids
/// (null for GROUP), the message's creation time (for the GROUP
/// history boundary) and the server-side storage name of the
/// attachment. Everything is resolved from the database — the client
/// never supplies a storage name or path.
/// </summary>
public sealed record AttachmentMessageScope(
    long MessageId,
    long ConversationId,
    string ConversationType,
    long? UserLowId,
    long? UserHighId,
    DateTimeOffset MessageCreatedAt,
    string StorageName);
