namespace Chat.Server.Core;

/// <summary>
/// Row shape of a persisted chat message as consumed by the
/// chat and history handlers.
/// </summary>
public sealed record SavedMessage(
    long Id,
    long SenderAccountId,
    string Sender,
    string Text,
    DateTimeOffset CreatedAt);
