using System.Security.Cryptography;
using Chat.Protocol;
using Chat.Server.Core.Files;

namespace Chat.Server.Infrastructure;

/// <summary>
/// Windows-file-system implementation of <see cref="IFileStorage"/>
/// for avatars (M3-T4, P0 USER-03).
///
/// Security invariants:
/// - Storage ids are generated server-side with a random 256-bit id
///   (Guid "N" format); client input never reaches a file path.
/// - The directory root comes from configuration (env
///   CHATAPP_AVATAR_DIR, default %ProgramData%/SecureChatApp/avatars)
///   and every load/delete re-validates the storage id shape before
///   combining paths, so path traversal ("../", absolute paths, drive
///   letters) is rejected before Path.Combine is ever called.
/// - Content is validated (size ≤ 5 MB, magic-byte format check for
///   JPEG/PNG/WebP) BEFORE any byte is written.
/// - Writes go to a temp file in the same directory and are moved to
///   the final name, so an interrupted upload never leaves a partial
///   file at the final path; the temp file is deleted on any failure.
/// </summary>
public sealed class FileSystemAvatarStorage : IFileStorage
{
    /// <summary>Environment variable overriding the storage root.</summary>
    public const string DirectoryEnvironmentVariable = "CHATAPP_AVATAR_DIR";

    private readonly string _rootDirectory;
    private readonly long _maxBytes;

    public FileSystemAvatarStorage(
        string? rootDirectory = null,
        long maxBytes = FileTransferLimits.MaxAvatarBytes)
    {
        _rootDirectory = rootDirectory
            ?? Environment.GetEnvironmentVariable(DirectoryEnvironmentVariable)
            ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "SecureChatApp",
                "avatars");

        _maxBytes = maxBytes;
        Directory.CreateDirectory(_rootDirectory);
    }

    /// <summary>Storage root (exposed for diagnostics and tests).</summary>
    public string RootDirectory => _rootDirectory;

    public async Task<StoredFile> SaveAsync(
        byte[] content,
        CancellationToken cancellationToken = default)
    {
        var (result, contentType) =
            ImageFormatValidator.Validate(content, _maxBytes);

        switch (result)
        {
            case ImageFormatCheckResult.Empty:
                throw new FileValidationException(
                    "empty_file", "The file is empty.");

            case ImageFormatCheckResult.TooLarge:
                throw new FileValidationException(
                    "file_too_large",
                    $"The file exceeds the {_maxBytes / (1024 * 1024)} MB limit.");

            case ImageFormatCheckResult.Unsupported:
                throw new FileValidationException(
                    "unsupported_format",
                    "Only JPEG, PNG and WebP images are allowed.");
        }

        // Random server-side storage id; the client never names files.
        string storageName =
            Guid.NewGuid().ToString("N") +
            ImageFormatValidator.ExtensionFor(contentType!);

        string finalPath = Path.Combine(_rootDirectory, storageName);
        string tempPath = Path.Combine(
            _rootDirectory, $".tmp-{Guid.NewGuid():N}.part");

        try
        {
            await File.WriteAllBytesAsync(tempPath, content, cancellationToken);
            File.Move(tempPath, finalPath);
        }
        catch
        {
            // Upload interruption / IO failure: never leave a partial
            // file behind, at either path.
            TryDelete(tempPath);
            TryDelete(finalPath);
            throw;
        }

        return new StoredFile(storageName, contentType!, content.LongLength);
    }

    public async Task<(byte[] Content, string ContentType)?> LoadAsync(
        string storageName,
        CancellationToken cancellationToken = default)
    {
        ValidateStorageName(storageName);

        string path = Path.Combine(_rootDirectory, storageName);

        if (!File.Exists(path))
            return null;

        byte[] content = await File.ReadAllBytesAsync(path, cancellationToken);

        string contentType = storageName switch
        {
            var n when n.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) =>
                AvatarContentTypes.Jpeg,
            var n when n.EndsWith(".png", StringComparison.OrdinalIgnoreCase) =>
                AvatarContentTypes.Png,
            var n when n.EndsWith(".webp", StringComparison.OrdinalIgnoreCase) =>
                AvatarContentTypes.Webp,
            _ => throw new FileValidationException(
                "unsupported_format",
                "Stored avatar has an unrecognized extension.")
        };

        return (content, contentType);
    }

    public Task<bool> DeleteAsync(
        string storageName,
        CancellationToken cancellationToken = default)
    {
        ValidateStorageName(storageName);

        string path = Path.Combine(_rootDirectory, storageName);

        if (!File.Exists(path))
            return Task.FromResult(false);

        File.Delete(path);
        return Task.FromResult(true);
    }

    /// <summary>
    /// Storage ids must be exactly 32 lowercase hex characters followed
    /// by one of the known image extensions (.jpg/.png → 36 chars,
    /// .webp → 37 chars). Anything else (including path separators,
    /// "..", drive letters) is rejected before any path is built.
    /// </summary>
    private static void ValidateStorageName(string storageName)
    {
        if (string.IsNullOrEmpty(storageName) ||
            storageName.Length is < 36 or > 37 ||
            storageName[32] != '.' ||
            !IsKnownExtension(storageName.AsSpan(32)) ||
            !IsAllHexDigits(storageName.AsSpan(0, 32)))
        {
            throw new ArgumentException(
                "Invalid storage name.", nameof(storageName));
        }
    }

    private static bool IsKnownExtension(ReadOnlySpan<char> extension) =>
        extension.SequenceEqual(".jpg") ||
        extension.SequenceEqual(".png") ||
        extension.SequenceEqual(".webp");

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

    private static void TryDelete(string path)
    {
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
