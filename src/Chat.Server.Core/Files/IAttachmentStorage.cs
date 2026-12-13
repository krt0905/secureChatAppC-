namespace Chat.Server.Core.Files;

/// <summary>
/// Storage-level error categories for attachment operations (M6-T2a).
/// The <see cref="FileValidationException.ErrorCode"/> values are safe
/// to surface to clients — they never contain filesystem paths.
/// </summary>
public static class AttachmentErrorCodes
{
    /// <summary>Original filename or storage id is malformed.</summary>
    public const string InvalidFileName = "invalid_file_name";

    /// <summary>Extension is not on the approved allowlist.</summary>
    public const string UnsupportedFileType = "unsupported_file_type";

    /// <summary>Content exceeds the 100 MiB attachment limit.</summary>
    public const string FileTooLarge = "file_too_large";

    /// <summary>Content is zero bytes.</summary>
    public const string EmptyFile = "empty_file";

    /// <summary>Content does not match the declared/allowed format
    /// (e.g. image magic-byte mismatch).</summary>
    public const string InvalidContent = "invalid_content";

    /// <summary>The source stream ended before the declared size was
    /// received.</summary>
    public const string TruncatedStream = "truncated_stream";

    /// <summary>The storage root cannot be created or written.</summary>
    public const string StorageUnavailable = "storage_unavailable";

    /// <summary>The requested storage id does not exist.</summary>
    public const string FileNotFound = "file_not_found";
}

/// <summary>
/// Metadata of a successfully promoted attachment (M6-T2a).
/// <see cref="StorageName"/> is the server-generated random storage id
/// (never client input) and is the value the future M6-T2d metadata
/// persistence will store in attachments.storage_name.
/// <see cref="Sha256"/> is the 64-character lowercase hex digest
/// computed incrementally while streaming the content.
/// </summary>
public sealed record StoredAttachment(
    string StorageName,
    string ContentType,
    long SizeBytes,
    string Sha256);

/// <summary>
/// Metadata for a streaming read of a stored attachment. The content
/// itself is exposed as an open <see cref="Stream"/> — never as a
/// fully buffered byte array (SAD §10: "Do not load full file into
/// RAM"). The caller owns disposing the stream.
///
/// Note: SHA-256 is not returned here in M6-T2a because the digest is
/// not persisted yet (the attachments.sha256 column belongs to
/// M6-T2b); download verification will use the persisted value from
/// M6-T2d onward.
/// </summary>
public sealed record AttachmentReadStream(
    string StorageName,
    string ContentType,
    long SizeBytes,
    Stream Content);

/// <summary>
/// Attachment storage abstraction (M6-T2a, P0 MEDIA-01/02/06/08).
///
/// Streaming foundation for up to 100 MiB attachments:
/// - Upload streams from a caller-provided <see cref="Stream"/> into a
///   temporary staging file with bounded 64 KiB buffers, enforcing the
///   size limit and computing SHA-256 incrementally — no byte array
///   ever holds the whole attachment.
/// - Validated content is promoted to its final partitioned location
///   with an atomic rename; the final file is never visible before
///   validation succeeds.
/// - Download opens the stored file as a stream; authorization is NOT
///   part of storage — it belongs to the Server layer (M6-T2d).
///
/// Security contract (mirrors <see cref="IFileStorage"/>):
/// - Storage ids are ALWAYS generated server-side from random ids;
///   client input never reaches a file path.
/// - The original filename is metadata only and is never used to build
///   a filesystem path.
/// - The extension allowlist is NOT malware detection; it only limits
///   which file kinds may be stored.
/// </summary>
public interface IAttachmentStorage
{
    /// <summary>
    /// Streams <paramref name="content"/> into staging, enforcing the
    /// size limit and type policy, then atomically promotes the file.
    ///
    /// <paramref name="originalFileName"/> is metadata only (used to
    /// derive the extension for the type policy); it never becomes a
    /// filesystem path.
    ///
    /// Throws <see cref="FileValidationException"/> when the content
    /// violates the size/type policy or the stream is truncated.
    /// Throws <see cref="IOException"/> on storage failures. On any
    /// failure the staging file is deleted.
    /// </summary>
    Task<StoredAttachment> SaveAsync(
        Stream content,
        string originalFileName,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Opens a previously stored attachment for streaming read.
    /// Returns null when the storage id does not exist.
    /// Throws <see cref="ArgumentException"/> when the storage id is
    /// not a valid server-generated id (path traversal defense).
    /// The caller must dispose <see cref="AttachmentReadStream.Content"/>.
    /// </summary>
    Task<AttachmentReadStream?> OpenReadAsync(
        string storageName,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes a stored attachment. Returns false when it does not
    /// exist. Never throws for a missing file; storage-id validation
    /// matches <see cref="OpenReadAsync"/>.
    /// </summary>
    Task<bool> DeleteAsync(
        string storageName,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Safe cleanup for future database-compensation logic (M6-T2d):
    /// deletes a promoted attachment file, tolerating a missing file.
    /// Storage-id validation matches <see cref="OpenReadAsync"/>.
    /// </summary>
    Task<bool> DeleteIfExistsAsync(
        string storageName,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Startup-only staging cleanup (M6-T2a): deletes staging files
    /// older than <paramref name="staleAfter"/>. Never touches final
    /// promoted files. Returns the number of staging files removed.
    /// Cleanup failures are reported via <paramref name="onError"/>
    /// instead of crashing the server.
    /// </summary>
    Task<int> CleanupStaleStagingAsync(
        TimeSpan staleAfter,
        Action<string, Exception>? onError = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists the storage names of all PROMOTED files in the final
    /// storage tree (M6 review finding 2, startup-only orphan
    /// reconciliation). Never touches staging. The caller decides
    /// which entries are orphans — this method only enumerates.
    /// Returns an empty sequence when the storage root does not exist.
    /// </summary>
    Task<IReadOnlyList<string>> ListStoredNamesAsync(
        CancellationToken cancellationToken = default);
}
