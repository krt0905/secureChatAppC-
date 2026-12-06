namespace Chat.Server.Core.Files;

/// <summary>
/// A pending file-transfer authorization issued on the authenticated
/// main connection and redeemed once on the dedicated file-transfer
/// TLS connection.
/// </summary>
/// <param name="Token">Opaque random token (256-bit, hex).</param>
/// <param name="Username">Authenticated owner of the transfer.</param>
/// <param name="Kind">"upload" or "download".</param>
/// <param name="ExpiresAtUtc">Absolute expiry (60 s TTL).</param>
public sealed record FileTransferTicket(
    string Token,
    string Username,
    string Kind,
    DateTimeOffset ExpiresAtUtc);

/// <summary>
/// Issues and redeems single-use, short-lived file-transfer tickets
/// (M3-T4). The ticket is the ONLY way a file-transfer connection
/// authenticates: the main connection proves the user's identity via
/// the session, then hands a token to the file connection, which never
/// performs a password login.
///
/// Contract:
/// - Tokens are cryptographically random (256-bit) and single-use:
///   redemption consumes the ticket atomically.
/// - Tickets expire after their TTL; expired tickets are rejected and
///   lazily evicted.
/// - Redemption validates the expected kind ("upload"/"download").
/// </summary>
public interface IFileTransferTokenService
{
    /// <summary>
    /// Issues a ticket for the given authenticated user. The token is
    /// returned to the client only over the authenticated main
    /// connection.
    /// </summary>
    FileTransferTicket Issue(string username, string kind);

    /// <summary>
    /// Attempts to redeem a token for the given kind. Returns null when
    /// the token is unknown, expired, already used, or of the wrong
    /// kind. A successful redemption consumes the token.
    /// </summary>
    FileTransferTicket? Redeem(string token, string kind);
}
