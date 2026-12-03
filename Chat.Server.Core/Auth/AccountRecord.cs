namespace Chat.Server.Core.Auth;

/// <summary>
/// Row shape of the accounts table as consumed by the application layer.
/// </summary>
public sealed record AccountRecord(
    long Id,
    string Username,
    string NormalizedUsername,
    byte[] PasswordHash,
    byte[] PasswordSalt,
    int PasswordIterations);
