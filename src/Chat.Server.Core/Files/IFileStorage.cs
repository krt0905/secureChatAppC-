namespace Chat.Server.Core.Files;

/// <summary>
/// A stored avatar file as reported by <see cref="IFileStorage"/>.
/// <see cref="StorageName"/> is the server-generated random storage id
/// (never a client-supplied path) and is the exact value persisted in
/// user_profiles.avatar_path.
/// </summary>
public sealed record StoredFile(
    string StorageName,
    string ContentType,
    long SizeBytes);

/// <summary>
/// Storage abstraction for user-uploaded files (M3-T4 avatars;
/// extensible for M6 message attachments).
///
/// Security contract:
/// - Storage names are ALWAYS generated server-side from random ids;
///   client input never reaches a file path.
/// - Content is validated (size + actual format) before any byte is
///   written to its final location.
/// - Writes go to a temp file first and are moved into place, so an
///   interrupted upload never leaves a partial file at the final path.
/// </summary>
public interface IFileStorage
{
    /// <summary>
    /// Validates and stores the content under a fresh server-generated
    /// storage id. Throws <see cref="FileValidationException"/> when the
    /// content violates the size or format policy. Throws
    /// <see cref="IOException"/> on storage failures (the caller must
    /// then not persist any avatar reference).
    /// </summary>
    Task<StoredFile> SaveAsync(
        byte[] content,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads a previously stored file. Returns null when the storage
    /// name does not exist (unknown or already replaced avatar).
    /// Throws <see cref="ArgumentException"/> when the storage name is
    /// not a valid server-generated id (path traversal defense).
    /// </summary>
    Task<(byte[] Content, string ContentType)?> LoadAsync(
        string storageName,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes a stored file. Returns false when it does not exist.
    /// Never throws for a missing file; storage-name validation matches
    /// <see cref="LoadAsync"/>.
    /// </summary>
    Task<bool> DeleteAsync(
        string storageName,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Raised when uploaded content violates the file policy (size or
/// format). The message is safe to send to the client.
/// </summary>
public sealed class FileValidationException : Exception
{
    /// <summary>Machine-readable error code for the wire response.</summary>
    public string ErrorCode { get; }

    public FileValidationException(string errorCode, string message)
        : base(message)
    {
        ErrorCode = errorCode;
    }
}
