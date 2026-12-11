namespace Chat.Server.Core.Files;

/// <summary>
/// A pending file-transfer authorization issued on the authenticated
/// main connection and redeemed once on the dedicated file-transfer
/// TLS connection.
/// </summary>
/// <param name="Token">Opaque random token (256-bit, hex).</param>
/// <param name="Username">Authenticated owner of the transfer.</param>
/// <param name="Kind">"upload", "download", "attachment_upload" or
/// "attachment_download".</param>
/// <param name="ExpiresAtUtc">Absolute expiry (60 s TTL).</param>
/// <param name="Claims">Server-generated authorization claims. Null
/// for avatar transfers (M3-T4); attachment tokens (M6-T2d) are always
/// claim-bound — the transfer server rejects an attachment token
/// without claims (fail-closed).</param>
public sealed record FileTransferTicket(
    string Token,
    string Username,
    string Kind,
    DateTimeOffset ExpiresAtUtc,
    AttachmentTransferClaims? Claims = null);

/// <summary>
/// Server-generated authorization claims bound into an attachment
/// transfer ticket (M6-T2d-1). Every field is decided by the server
/// after authorization succeeds at ISSUANCE time; the client never
/// supplies account ids, storage names or filesystem paths. The token
/// stays opaque — claims live only in server memory and are never
/// serialized into protocol responses.
///
/// An upload ticket binds: the PRIVATE/GROUP conversation, the client
/// idempotency operationId, the validated original filename, the
/// server-derived canonical content type and the declared size
/// (validated against the D3 policy and the 100 MiB cap at issuance).
///
/// A download ticket binds: the conversation scope, the attachment
/// message id and the server-side storage name resolved from the
/// attachments metadata row — never from client input.
/// </summary>
public sealed record AttachmentTransferClaims(
    long ConversationId,
    Guid OperationId,
    string OriginalFileName,
    string ContentType,
    long DeclaredSizeBytes,
    long? MessageId,
    string? StorageName)
{
    /// <summary>Creates the claims payload for an UPLOAD ticket
    /// (download-only fields are null).</summary>
    public static AttachmentTransferClaims ForUpload(
        long conversationId,
        Guid operationId,
        string originalFileName,
        string contentType,
        long declaredSizeBytes) => new(
            conversationId, operationId, originalFileName,
            contentType, declaredSizeBytes, null, null);

    /// <summary>Creates the claims payload for a DOWNLOAD ticket.
    /// OperationId is unused for downloads (the metadata row is the
    /// single source); filename/size come from the metadata row.</summary>
    public static AttachmentTransferClaims ForDownload(
        long conversationId,
        long messageId,
        string originalFileName,
        string contentType,
        long sizeBytes,
        string storageName) => new(
            conversationId, Guid.Empty, originalFileName,
            contentType, sizeBytes, messageId, storageName);
}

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
    /// Issues an ATTACHMENT ticket bound to server-generated claims
    /// (M6-T2d). The claims are stored with the ticket and returned to
    /// the transfer server on redemption — never to the client.
    /// </summary>
    FileTransferTicket IssueAttachment(
        string username,
        string kind,
        AttachmentTransferClaims claims);

    /// <summary>
    /// Attempts to redeem a token for the given kind. Returns null when
    /// the token is unknown, expired, already used, or of the wrong
    /// kind. A successful redemption consumes the token.
    /// </summary>
    FileTransferTicket? Redeem(string token, string kind);
}
