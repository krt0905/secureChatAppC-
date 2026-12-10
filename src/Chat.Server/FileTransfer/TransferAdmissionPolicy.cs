using Chat.Protocol;

namespace Chat.Server.FileTransfer;

/// <summary>
/// Admission control for streaming attachment transfers (M6-T2c, D7).
///
/// Bounds concurrent attachment payload work with a
/// <see cref="SemaphoreSlim"/> so 100 MiB uploads cannot exhaust
/// server memory or disk I/O. The permit is acquired BEFORE any
/// payload byte is read and released in a finally block on every path
/// (success, rejection, cancellation, disconnect).
///
/// Wire-protocol limitation (documented, not worked around): the
/// single status byte cannot distinguish "busy" from a generic
/// rejection. Excess transfers receive the same rejected status byte
/// as invalid tokens; clients treat it as a retryable failure. The
/// rejection is logged server-side so operators can see throttling.
/// </summary>
public sealed class TransferAdmissionPolicy : IAsyncDisposable
{
    private readonly SemaphoreSlim _slots;
    private readonly int _maxConcurrent;

    public TransferAdmissionPolicy(int maxConcurrent
        = FileTransferLimits.DefaultMaxConcurrentTransfers)
    {
        if (maxConcurrent < 1)
            throw new ArgumentOutOfRangeException(nameof(maxConcurrent));

        _maxConcurrent = maxConcurrent;
        _slots = new SemaphoreSlim(maxConcurrent, maxConcurrent);
    }

    /// <summary>Configured maximum concurrent attachment transfers.</summary>
    public int MaxConcurrent => _maxConcurrent;

    /// <summary>Currently available slots (diagnostics/tests only).</summary>
    public int AvailableSlots => _slots.CurrentCount;

    /// <summary>
    /// Attempts to acquire an admission slot. Returns a disposable
    /// lease on success, or null when all slots are busy and the wait
    /// would exceed <paramref name="waitTimeout"/> — the caller must
    /// then reject the transfer deterministically.
    /// </summary>
    public async Task<TransferLease?> TryAcquireAsync(
        TimeSpan waitTimeout,
        CancellationToken cancellationToken)
    {
        bool acquired = await _slots.WaitAsync(waitTimeout, cancellationToken);

        return acquired
            ? new TransferLease(_slots)
            : null;
    }

    public async ValueTask DisposeAsync()
    {
        _slots.Dispose();
        await Task.CompletedTask;
    }
}

/// <summary>
/// Disposable admission lease; releasing it returns the slot.
/// </summary>
public sealed class TransferLease : IDisposable
{
    private SemaphoreSlim? _slots;

    internal TransferLease(SemaphoreSlim slots) => _slots = slots;

    public void Dispose()
    {
        SemaphoreSlim? slots = _slots;
        _slots = null;
        slots?.Release();
    }
}

/// <summary>
/// Disk-capacity gate for attachment uploads (M6-T2c, D8).
///
/// Before staging an upload the server verifies that the volume
/// hosting the attachment storage root has at least
/// <see cref="FileTransferLimits.MinFreeDiskBytes"/> free (one
/// max-size upload plus a conservative reserve). When free space
/// cannot be determined (exotic volume, permission failure) the check
/// FAILS CLOSED: the upload is rejected rather than accepted blindly.
/// </summary>
public static class DiskCapacityGate
{
    /// <summary>
    /// Returns true when the volume containing
    /// <paramref name="storageRoot"/> has at least
    /// <paramref name="minFreeBytes"/> free. Returns false when the
    /// check fails or the value cannot be determined (fail closed).
    /// </summary>
    public static bool HasFreeSpace(string storageRoot, long minFreeBytes)
    {
        try
        {
            var root = new DirectoryInfo(storageRoot);
            DriveInfo drive = DriveInfo.GetDrives()
                .First(d => root.FullName.StartsWith(
                    d.Name, StringComparison.OrdinalIgnoreCase));

            return drive.AvailableFreeSpace >= minFreeBytes;
        }
        catch (Exception ex) when (
            ex is IOException or
            UnauthorizedAccessException or
            InvalidOperationException or
            ArgumentException)
        {
            // Undeterminable capacity: fail closed.
            return false;
        }
    }
}
