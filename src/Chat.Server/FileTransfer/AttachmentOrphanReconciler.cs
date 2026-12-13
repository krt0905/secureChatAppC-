using Chat.Server.Core;
using Chat.Server.Core.Files;
using Chat.Server.Infrastructure;
using Microsoft.Extensions.Logging;

namespace Chat.Server.FileTransfer;

/// <summary>
/// STARTUP-ONLY orphan reconciliation for promoted attachment files
/// (M6 review finding 2, decision D8 — no periodic cleanup).
///
/// A promoted file can exist without a committed metadata row when:
/// - the process crashed between promotion and the persist COMMIT, or
/// - a compensation delete failed after a denied/failed persist.
///
/// Safety contract:
/// - The database is consulted FIRST. If the metadata query fails,
///   the sweep FAILS CLOSED: nothing is deleted.
/// - Every file whose storage name appears in ANY committed
///   attachments row is PRESERVED (including soft-deleted messages —
///   the row still references the file).
/// - Only files OLDER than a conservative age threshold are deleted,
///   so an in-flight upload (promoted moments ago, persist not yet
///   committed) is never touched. The threshold must exceed the
///   longest possible upload persist window (payload total budget is
///   75 minutes; the default here is 24 hours).
/// - The sweep runs ONCE at startup, BEFORE the transfer listeners
///   accept connections, so no concurrent upload can be in progress.
/// </summary>
public sealed class AttachmentOrphanReconciler
{
    /// <summary>
    /// Conservative default age threshold. A promoted file younger
    /// than this is never deleted, even when it has no metadata row.
    /// </summary>
    public static readonly TimeSpan DefaultAgeThreshold = TimeSpan.FromHours(24);

    private readonly IAttachmentStorage _storage;
    private readonly IMessageRepository _messages;
    private readonly ILogger<AttachmentOrphanReconciler> _logger;

    public AttachmentOrphanReconciler(
        IAttachmentStorage storage,
        IMessageRepository messages,
        ILogger<AttachmentOrphanReconciler> logger)
    {
        _storage = storage;
        _messages = messages;
        _logger = logger;
    }

    /// <summary>
    /// Runs the reconciliation once. Returns the number of orphaned
    /// promoted files deleted. Throws when the database is unavailable
    /// (fail closed — the caller decides whether startup continues).
    /// </summary>
    public async Task<int> ReconcileAsync(
        TimeSpan? ageThreshold = null,
        CancellationToken cancellationToken = default)
    {
        TimeSpan threshold = ageThreshold ?? DefaultAgeThreshold;
        DateTimeOffset cutoff = DateTimeOffset.UtcNow - threshold;

        // 1. Consult the database FIRST. Any failure here propagates —
        //    the caller must not delete anything when metadata state is
        //    unknown (fail closed).
        IReadOnlyList<string> referenced =
            await _messages.GetReferencedAttachmentStorageNamesAsync(
                cancellationToken);

        var referencedSet = referenced.ToHashSet(StringComparer.Ordinal);

        // 2. Enumerate promoted files (final storage tree only).
        IReadOnlyList<string> stored =
            await _storage.ListStoredNamesAsync(cancellationToken);

        int deleted = 0;

        string? rootDirectory =
            (_storage as FileSystemAttachmentStorage)?.RootDirectory;

        foreach (string storageName in stored)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (referencedSet.Contains(storageName))
                continue; // committed metadata references it — preserve

            // 3. Conservative age check: only delete files old enough
            //    that no in-flight upload can still be persisting them.
            //    An unreadable/unknown timestamp is treated as too
            //    young (preserve — fail safe).
            DateTimeOffset? lastWrite = ProbeLastWriteUtc(rootDirectory, storageName);

            if (lastWrite is null || lastWrite.Value >= cutoff)
                continue;

            try
            {
                if (await _storage.DeleteIfExistsAsync(
                        storageName, CancellationToken.None))
                {
                    deleted++;
                    _logger.LogInformation(
                        "Orphan reconciliation deleted unreferenced attachment file {StorageName}.",
                        storageName);
                }
            }
            catch (Exception ex) when (
                ex is IOException or UnauthorizedAccessException
                    or ArgumentException)
            {
                _logger.LogWarning(ex,
                    "Orphan reconciliation could not delete {StorageName}; it will be retried at the next startup.",
                    storageName);
            }
        }

        return deleted;
    }

    /// <summary>
    /// Returns the promoted file's last-write UTC timestamp, or null
    /// when the file cannot be located or the timestamp is unreadable.
    /// The partition layout (root/{2-hex-shard}/{storageName}) is the
    /// storage implementation's own documented layout; a missing or
    /// unreadable file yields null (preserve).
    /// </summary>
    private static DateTimeOffset? ProbeLastWriteUtc(
        string? rootDirectory,
        string storageName)
    {
        if (string.IsNullOrEmpty(rootDirectory))
            return null;

        try
        {
            string path = Path.Combine(
                rootDirectory, storageName[..2], storageName);

            if (!File.Exists(path))
                return null;

            return File.GetLastWriteTimeUtc(path);
        }
        catch (Exception ex) when (
            ex is IOException or UnauthorizedAccessException
                or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }
}
