using System.Security.Cryptography;
using Chat.Protocol;
using Chat.Server.Core.Files;

namespace Chat.Server.Infrastructure;

/// <summary>
/// Windows-file-system implementation of <see cref="IAttachmentStorage"/>
/// for message attachments (M6-T2a, P0 MEDIA-01/02/06/08).
///
/// Streaming invariants (SAD §10: "Do not load full file into RAM"):
/// - Upload streams from the caller's <see cref="Stream"/> into a
///   staging file with a bounded 64 KiB buffer; the size limit is
///   enforced DURING streaming (a declared size is never trusted) and
///   SHA-256 is computed incrementally over the same copy loop.
/// - Validated content is promoted with an atomic rename into a
///   partitioned final directory (first two hex chars of the storage
///   id, e.g. attachments/ab/ab1234….pdf); the final file is never
///   visible before validation succeeds.
/// - Download opens the stored file as a <see cref="FileStream"/> —
///   no whole-file buffering.
///
/// Security invariants (mirrors <see cref="FileSystemAvatarStorage"/>):
/// - Storage ids are generated server-side (Guid "N" + approved
///   extension); client input never reaches a file path.
/// - Every open/delete re-validates the storage id shape (32 lowercase
///   hex chars + approved extension) before Path.Combine, so path
///   traversal ("../", separators, drive letters) is rejected first.
/// - The original filename is metadata only; it is never a filesystem
///   path. The extension allowlist is NOT malware detection.
/// - Staging and final storage live under the same root (same volume)
///   so promotion is an atomic rename.
/// </summary>
public sealed class FileSystemAttachmentStorage : IAttachmentStorage
{
    /// <summary>Environment variable overriding the storage root.</summary>
    public const string DirectoryEnvironmentVariable = "CHATAPP_ATTACHMENT_DIR";

    /// <summary>Bounded copy buffer size (M6-T2a: 64 KiB).</summary>
    public const int CopyBufferSize = FileTransferFraming.StreamCopyBufferSize;

    /// <summary>Prefix of staging files inside the staging directory.</summary>
    public const string StagingPrefix = "stage-";

    /// <summary>Extension of staging files.</summary>
    public const string StagingExtension = ".part";

    /// <summary>Name of the staging subdirectory under the root.</summary>
    public const string StagingDirectoryName = "staging";

    private static readonly TimeSpan DefaultStaleThreshold = TimeSpan.FromHours(24);

    private readonly string _rootDirectory;
    private readonly string _stagingDirectory;
    private readonly long _maxBytes;

    public FileSystemAttachmentStorage(
        string? rootDirectory = null,
        long maxBytes = AttachmentTypePolicy.MaxAttachmentBytes)
    {
        _rootDirectory = rootDirectory
            ?? Environment.GetEnvironmentVariable(DirectoryEnvironmentVariable)
            ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "SecureChatApp",
                "attachments");

        if (Path.GetFullPath(_rootDirectory) != _rootDirectory &&
            !OperatingSystem.IsWindows())
        {
            // Keep the root absolute so partition paths cannot escape it.
            _rootDirectory = Path.GetFullPath(_rootDirectory);
        }

        _maxBytes = maxBytes;
        _stagingDirectory = Path.Combine(_rootDirectory, StagingDirectoryName);

        try
        {
            Directory.CreateDirectory(_stagingDirectory);
        }
        catch (Exception ex) when (
            ex is IOException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException)
        {
            throw new FileValidationException(
                AttachmentErrorCodes.StorageUnavailable,
                "The attachment storage location is not available.");
        }
    }

    /// <summary>Storage root (exposed for diagnostics and tests).</summary>
    public string RootDirectory => _rootDirectory;

    /// <summary>Staging directory (exposed for diagnostics and tests).</summary>
    public string StagingDirectory => _stagingDirectory;

    /// <inheritdoc />
    public async Task<StoredAttachment> SaveAsync(
        Stream content,
        string originalFileName,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);

        // The original filename is metadata only: it decides the type
        // policy and the canonical storage extension, never a path.
        string extension = AttachmentTypePolicy.GetExtension(originalFileName);
        if (!AttachmentTypePolicy.IsAllowed(extension))
        {
            throw new FileValidationException(
                AttachmentErrorCodes.UnsupportedFileType,
                "This file type is not allowed.");
        }

        string storageExtension =
            AttachmentTypePolicy.NormalizeExtension(extension);

        // Unique staging path per upload; staging and final storage are
        // under the same root, so promotion is an atomic rename.
        string stagingPath = Path.Combine(
            _stagingDirectory,
            $"{StagingPrefix}{Guid.NewGuid():N}{StagingExtension}");

        string storageName = string.Empty;
        string finalPath = string.Empty;
        string sha256 = string.Empty;

        try
        {
            (storageName, finalPath, sha256) = await StageAsync(
                content, stagingPath, storageExtension, cancellationToken);

            Promote(stagingPath, finalPath);
        }
        catch (FileValidationException)
        {
            TryDelete(stagingPath);
            throw;
        }
        catch
        {
            // IO failure / cancellation / interruption: never leave a
            // partial staging file or a partially promoted final file.
            TryDelete(stagingPath);
            TryDelete(finalPath);
            throw;
        }

        // Re-read the promoted file's length so the reported size is the
        // ACTUAL byte count received, not a declared value.
        long actualSize = new FileInfo(finalPath).Length;

        return new StoredAttachment(
            storageName,
            ContentTypeFor(storageName),
            actualSize,
            sha256);
    }

    /// <inheritdoc />
    public Task<AttachmentReadStream?> OpenReadAsync(
        string storageName,
        CancellationToken cancellationToken = default)
    {
        ValidateStorageName(storageName);

        string path = Path.Combine(
            _rootDirectory, PartitionShard(storageName), storageName);

        if (!File.Exists(path))
            return Task.FromResult<AttachmentReadStream?>(null);

        Stream stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            CopyBufferSize,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

        AttachmentReadStream result = new(
            storageName,
            ContentTypeFor(storageName),
            stream.Length,
            stream);

        return Task.FromResult<AttachmentReadStream?>(result);
    }

    /// <inheritdoc />
    public Task<bool> DeleteAsync(
        string storageName,
        CancellationToken cancellationToken = default)
    {
        ValidateStorageName(storageName);

        string path = Path.Combine(
            _rootDirectory, PartitionShard(storageName), storageName);

        if (!File.Exists(path))
            return Task.FromResult(false);

        File.Delete(path);
        return Task.FromResult(true);
    }

    /// <inheritdoc />
    public Task<bool> DeleteIfExistsAsync(
        string storageName,
        CancellationToken cancellationToken = default)
    {
        // Same contract as DeleteAsync; kept as a distinct API so the
        // future M6-T2d compensation logic reads intentionally.
        return DeleteAsync(storageName, cancellationToken);
    }

    /// <inheritdoc />
    public Task<int> CleanupStaleStagingAsync(
        TimeSpan staleAfter,
        Action<string, Exception>? onError = null,
        CancellationToken cancellationToken = default)
    {
        if (staleAfter < TimeSpan.Zero)
            staleAfter = DefaultStaleThreshold;

        int removed = 0;

        if (!Directory.Exists(_stagingDirectory))
            return Task.FromResult(removed);

        DateTimeOffset cutoff = DateTimeOffset.UtcNow - staleAfter;

        foreach (string path in Directory.EnumerateFiles(_stagingDirectory))
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Only ever touch staging-shaped files inside the staging
            // directory; never follow links or leave the directory.
            string fileName = Path.GetFileName(path);
            if (!fileName.StartsWith(StagingPrefix, StringComparison.Ordinal) ||
                !fileName.EndsWith(StagingExtension, StringComparison.Ordinal))
            {
                continue;
            }

            try
            {
                DateTimeOffset lastWrite = File.GetLastWriteTimeUtc(path);
                if (lastWrite >= cutoff)
                    continue;

                File.Delete(path);
                removed++;
            }
            catch (Exception ex) when (
                ex is IOException or UnauthorizedAccessException)
            {
                // Cleanup must never crash the server; report and move on.
                onError?.Invoke(fileName, ex);
            }
        }

        return Task.FromResult(removed);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<string>> ListStoredNamesAsync(
        CancellationToken cancellationToken = default)
    {
        var names = new List<string>();

        if (!Directory.Exists(_rootDirectory))
            return Task.FromResult<IReadOnlyList<string>>(names);

        // Enumerate ONLY the partition shards (two-hex-char
        // subdirectories); never descend into staging or anything else.
        foreach (string directory in Directory.EnumerateDirectories(_rootDirectory))
        {
            cancellationToken.ThrowIfCancellationRequested();

            string shard = Path.GetFileName(directory);

            if (shard.Length != 2 || !IsAllHexDigits(shard))
                continue;

            foreach (string path in Directory.EnumerateFiles(directory))
            {
                string fileName = Path.GetFileName(path);

                // Only storage-id-shaped files (32 hex + approved
                // extension); anything else is not ours to report.
                try
                {
                    ValidateStorageName(fileName);
                }
                catch (ArgumentException)
                {
                    continue;
                }

                names.Add(fileName);
            }
        }

        return Task.FromResult<IReadOnlyList<string>>(names);
    }

    // -----------------------------------------------------------------
    // Streaming staging + promotion
    // -----------------------------------------------------------------

    private async Task<(string StorageName, string FinalPath, string Sha256)> StageAsync(
        Stream content,
        string stagingPath,
        string storageExtension,
        CancellationToken cancellationToken)
    {
        // Random server-side storage id; the client never names files.
        string storageName =
            Guid.NewGuid().ToString("N") + storageExtension;
        string finalPath = Path.Combine(
            _rootDirectory, PartitionShard(storageName), storageName);

        // Magic-byte sniffing needs only the first bytes, not the file.
        byte[] sniffBuffer = new byte[16];
        int sniffed = 0;

        using FileStream staging = new(
            stagingPath,
            FileMode.CreateNew, // never overwrite a staging file
            FileAccess.Write,
            FileShare.None,
            CopyBufferSize,
            FileOptions.Asynchronous);

        using IncrementalHash sha256Hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        byte[] buffer = new byte[CopyBufferSize];
        long totalWritten = 0;

        // First read: sniff magic bytes before writing anything, so an
        // image with a wrong header is rejected without staging I/O.
        int first = await content.ReadAsync(
            buffer.AsMemory(0, sniffBuffer.Length), cancellationToken);

        if (first <= 0)
        {
            throw new FileValidationException(
                AttachmentErrorCodes.EmptyFile,
                "The file is empty.");
        }

        Buffer.BlockCopy(buffer, 0, sniffBuffer, 0, first);
        sniffed = first;

        ValidateImageMagicBytes(storageExtension, sniffBuffer.AsSpan(0, sniffed));

        // Stream the remainder with bounded buffers, enforcing the size
        // limit DURING the copy and hashing incrementally.
        await staging.WriteAsync(sniffBuffer.AsMemory(0, sniffed), cancellationToken);
        sha256Hash.AppendData(sniffBuffer, 0, sniffed);
        totalWritten += sniffed;

        while (true)
        {
            int read = await content.ReadAsync(buffer, cancellationToken);

            if (read == 0)
                break; // clean EOF

            if (totalWritten + read > _maxBytes)
            {
                throw new FileValidationException(
                    AttachmentErrorCodes.FileTooLarge,
                    $"The file exceeds the {_maxBytes / (1024 * 1024)} MB limit.");
            }

            await staging.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            sha256Hash.AppendData(buffer, 0, read);
            totalWritten += read;
        }

        // Flush and close the staging stream BEFORE promotion.
        await staging.FlushAsync(cancellationToken);
        staging.Close();

        if (totalWritten == 0)
        {
            throw new FileValidationException(
                AttachmentErrorCodes.EmptyFile,
                "The file is empty.");
        }

        // 64-character lowercase hex digest, computed incrementally
        // during the same bounded-buffer copy (no second read pass).
        string sha256 =
            Convert.ToHexString(sha256Hash.GetHashAndReset()).ToLowerInvariant();

        return (storageName, finalPath, sha256);
    }

    private void ValidateImageMagicBytes(
        string storageExtension,
        ReadOnlySpan<byte> head)
    {
        if (!AttachmentTypePolicy.RequiresImageMagicByteCheck(storageExtension))
            return; // documents are not parsed or sniffed (M6-T2a scope)

        string? detected = ImageFormatValidator.DetectContentType(head);
        if (detected is null)
        {
            throw new FileValidationException(
                AttachmentErrorCodes.InvalidContent,
                "The file content does not match its image type.");
        }
    }

    private void Promote(string stagingPath, string finalPath)
    {
        string partitionDirectory = Path.GetDirectoryName(finalPath)!;
        Directory.CreateDirectory(partitionDirectory);
        // Atomic rename on the same volume; FileMode.CreateNew staging
        // plus a fresh random id means the final path cannot exist yet,
        // so an existing attachment is never overwritten.
        File.Move(stagingPath, finalPath);
    }

    // -----------------------------------------------------------------
    // Storage ids, partitions, content types
    // -----------------------------------------------------------------

    /// <summary>
    /// Two-character partition shard for a storage id (its first two
    /// hex chars), e.g. "ab" for "ab1234….pdf". Derived only AFTER the
    /// id passed <see cref="ValidateStorageName"/>, so it can never
    /// contain separators or traversal sequences.
    /// </summary>
    private static string PartitionShard(string storageName) => storageName[..2];

    /// <summary>
    /// Storage ids must be exactly 32 lowercase hex characters followed
    /// by one of the approved extensions. Anything else (path
    /// separators, "..", drive letters, uppercase hex, unknown
    /// extensions) is rejected before any path is built.
    /// </summary>
    internal static void ValidateStorageName(string storageName)
    {
        if (string.IsNullOrEmpty(storageName) ||
            storageName.Length is < 36 or > 40 ||
            storageName[32] != '.' ||
            !IsApprovedStorageExtension(storageName.AsSpan(32)) ||
            !IsAllHexDigits(storageName.AsSpan(0, 32)))
        {
            throw new ArgumentException(
                "Invalid storage name.", nameof(storageName));
        }
    }

    private static bool IsApprovedStorageExtension(ReadOnlySpan<char> extension)
    {
        foreach (string allowed in AttachmentTypePolicy.AllowedExtensions)
        {
            if (extension.SequenceEqual(allowed))
                return true;
        }

        return false;
    }

    private static bool IsAllHexDigits(ReadOnlySpan<char> value)
    {
        foreach (char c in value)
        {
            bool isHex = (c >= '0' && c <= '9') ||
                         (c >= 'a' && c <= 'f');

            if (!isHex)
                return false;
        }

        return true;
    }

    /// <summary>
    /// Canonical content type derived server-side from the storage id's
    /// extension — never from a client-supplied Content-Type.
    /// </summary>
    private static string ContentTypeFor(string storageName)
    {
        string extension = storageName[32..];
        string? contentType = AttachmentTypePolicy.GetContentType(extension, null);

        return contentType ?? throw new FileValidationException(
            AttachmentErrorCodes.UnsupportedFileType,
            "Stored attachment has an unrecognized extension.");
    }

    private static void TryDelete(string path)
    {
        if (string.IsNullOrEmpty(path))
            return;

        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (IOException)
        {
            // Best-effort cleanup; the original exception propagates.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
