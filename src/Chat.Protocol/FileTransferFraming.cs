using System.Buffers.Binary;

namespace Chat.Protocol;

/// <summary>
/// Limits for the dedicated binary file-transfer channel (M3-T4).
/// </summary>
public static class FileTransferLimits
{
    /// <summary>Maximum avatar size accepted by the server (5 MB).</summary>
    public const long MaxAvatarBytes = 5 * 1024 * 1024;

    /// <summary>
    /// Hard cap on any single file-transfer payload. Avatars are capped
    /// at <see cref="MaxAvatarBytes"/>; the extra headroom exists so a
    /// future M6 attachment type can raise the per-type limit without
    /// changing the framing contract. 128 MB covers the anticipated
    /// 100 MB attachment ceiling with margin (M3-T4.1).
    /// </summary>
    public const long MaxTransferBytes = 128 * 1024 * 1024;

    /// <summary>Transfer token lifetime.</summary>
    public static readonly TimeSpan TokenLifetime = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Default TCP port of the dedicated file-transfer listener. The
    /// server may override it via configuration (CHATAPP_TRANSFER_PORT);
    /// this constant is only the documented fallback.
    /// </summary>
    public const int DefaultTransferPort = 5001;

    /// <summary>
    /// Maximum attachment payload: exactly 100 MiB (M6-T2c, MEDIA-08 /
    /// NFR-PERF-06). Enforced by the attachment transport before any
    /// payload byte is read; <see cref="MaxTransferBytes"/> stays the
    /// wire-level hard ceiling.
    /// </summary>
    public const long MaxAttachmentBytes = 104857600;

    /// <summary>
    /// Handshake/control phase budget (M6-T2c, D4): TLS handshake +
    /// token read + kind read + redemption + initial status must
    /// complete within this window. The payload phase uses its own
    /// idle/total policy (<see cref="PayloadIdleTimeout"/> and
    /// <see cref="PayloadTotalTimeout"/>).
    /// </summary>
    public static readonly TimeSpan ControlPhaseTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Payload-phase idle timeout (M6-T2c, D4): a transfer is aborted
    /// when no bytes arrive for this long. Progress resets ONLY the
    /// idle deadline, never the total budget.
    /// </summary>
    public static readonly TimeSpan PayloadIdleTimeout = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Payload-phase total budget (M6-T2c, D4): conservative default
    /// sized for 100 MiB on a slow link (~1.4 MB/s). Configurable via
    /// CHATAPP_TRANSFER_TOTAL_BUDGET_MINUTES; never unbounded.
    /// </summary>
    public static readonly TimeSpan PayloadTotalTimeout = TimeSpan.FromMinutes(75);

    /// <summary>
    /// Default maximum concurrent attachment transfers (M6-T2c, D7).
    /// Configurable via CHATAPP_TRANSFER_MAX_CONCURRENT.
    /// </summary>
    public const int DefaultMaxConcurrentTransfers = 4;

    /// <summary>
    /// Minimum free disk space (bytes) that must remain available on
    /// the attachment volume before an upload is accepted (M6-T2c):
    /// one max-size upload plus a conservative reserve.
    /// </summary>
    public const long MinFreeDiskBytes = MaxAttachmentBytes + 512L * 1024 * 1024;
}

/// <summary>
/// Wire format of the dedicated file-transfer TLS connection (M3-T4).
///
/// This channel deliberately does NOT use <see cref="MessageFraming"/>:
/// the JSON chat framing caps messages at 1 MiB, and binary image data
/// must never travel through the JSON chat channel (M3-T4 constraint).
/// Instead each transfer is a single raw stream:
///
///   4-byte big-endian payload length (int32)
///   payload bytes (exactly that many)
///
/// The payload for an upload is the raw image bytes; for a download it
/// is the stored image bytes. Authentication happens once per
/// connection via a single-use transfer token (see
/// FileTransferProtocol), after which exactly one transfer occurs and
/// the connection is closed.
/// </summary>
public static class FileTransferFraming
{
    private const int HeaderSize = 4;

    /// <summary>Writes a 4-byte big-endian length header.</summary>
    public static byte[] WriteHeader(int length)
    {
        if (length < 0)
            throw new ArgumentOutOfRangeException(nameof(length));

        byte[] header = new byte[HeaderSize];
        BinaryPrimitives.WriteInt32BigEndian(header, length);
        return header;
    }

    /// <summary>
    /// Reads the 4-byte big-endian length header. Returns the payload
    /// length, or null on a clean EOF before any byte arrived.
    /// Throws InvalidDataException for a non-positive or oversized
    /// length, and EndOfStreamException for a truncated header.
    /// </summary>
    public static async Task<int?> ReadHeaderAsync(
        Stream stream,
        long maxBytes,
        CancellationToken cancellationToken = default)
    {
        byte[] header = new byte[HeaderSize];

        int totalRead = 0;
        while (totalRead < HeaderSize)
        {
            int read = await stream.ReadAsync(
                header.AsMemory(totalRead), cancellationToken);

            if (read == 0)
            {
                if (totalRead == 0)
                    return null;

                throw new EndOfStreamException(
                    "Connection closed in the middle of a transfer header.");
            }

            totalRead += read;
        }

        int length = BinaryPrimitives.ReadInt32BigEndian(header);

        if (length <= 0 || length > maxBytes)
            throw new InvalidDataException("Invalid transfer size.");

        return length;
    }

    /// <summary>
    /// Reads exactly <paramref name="length"/> payload bytes into a new
    /// buffer. Throws EndOfStreamException when the peer disconnects
    /// mid-transfer (the caller uses this to clean up partial files).
    /// </summary>
    public static async Task<byte[]> ReadPayloadAsync(
        Stream stream,
        int length,
        CancellationToken cancellationToken = default)
    {
        byte[] payload = new byte[length];
        int totalRead = 0;

        while (totalRead < length)
        {
            int read = await stream.ReadAsync(
                payload.AsMemory(totalRead), cancellationToken);

            if (read == 0)
                throw new EndOfStreamException(
                    "Connection closed in the middle of a transfer.");

            totalRead += read;
        }

        return payload;
    }

    /// <summary>
    /// Writes one complete transfer: length header + payload.
    /// </summary>
    public static async Task WriteTransferAsync(
        Stream stream,
        byte[] payload,
        CancellationToken cancellationToken = default)
    {
        byte[] header = WriteHeader(payload.Length);
        await stream.WriteAsync(header, cancellationToken);
        await stream.WriteAsync(payload, cancellationToken);
        await stream.FlushAsync(cancellationToken);
    }

    // ------------------------------------------------------------------
    // Streaming path (M3-T4.1)
    //
    // The buffered helpers above are fine for 5 MB avatars, but a future
    // 100 MB attachment (M6) must never be materialized as one byte[] —
    // neither on the wire nor in memory. The helpers below copy a
    // payload in fixed-size chunks between the transfer stream and any
    // Stream (typically a FileStream), keeping memory bounded regardless
    // of payload size. The wire format is unchanged.
    // ------------------------------------------------------------------

    /// <summary>Chunk size for streaming copies (64 KB).</summary>
    public const int StreamCopyBufferSize = 64 * 1024;

    /// <summary>
    /// Reads a payload of exactly <paramref name="length"/> bytes (the
    /// length must already have been validated via
    /// <see cref="ReadHeaderAsync"/>) and copies it to
    /// <paramref name="target"/> in chunks. Memory use is bounded by
    /// <see cref="StreamCopyBufferSize"/> no matter how large the
    /// payload is. Throws <see cref="EndOfStreamException"/> when the
    /// peer disconnects mid-transfer.
    /// </summary>
    public static async Task CopyPayloadToStreamAsync(
        Stream stream,
        long length,
        Stream target,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);

        byte[] buffer = new byte[StreamCopyBufferSize];
        long remaining = length;

        while (remaining > 0)
        {
            int chunk = (int)Math.Min(buffer.Length, remaining);

            int read = await stream.ReadAsync(
                buffer.AsMemory(0, chunk), cancellationToken);

            if (read == 0)
                throw new EndOfStreamException(
                    "Connection closed in the middle of a transfer.");

            await target.WriteAsync(
                buffer.AsMemory(0, read), cancellationToken);

            remaining -= read;
        }

        await target.FlushAsync(cancellationToken);
    }

    /// <summary>
    /// Writes a complete transfer (length header + payload) where the
    /// payload is streamed from <paramref name="source"/> in chunks.
    /// <paramref name="length"/> is the exact payload size; the source
    /// must provide exactly that many bytes. Memory use is bounded by
    /// <see cref="StreamCopyBufferSize"/>.
    /// <para>R7-02: when <paramref name="progress"/> is provided it is
    /// invoked after EVERY chunk written to the network stream with the
    /// cumulative byte count — real transfer progress, never simulated.
    /// The callback must be cheap (it runs on the upload path); the
    /// caller is responsible for throttling UI updates.</para>
    /// </summary>
    public static async Task WriteFromStreamAsync(
        Stream stream,
        Stream source,
        long length,
        CancellationToken cancellationToken = default,
        IProgress<long>? progress = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);

        // The 4-byte length header is an int32; the framing therefore
        // supports payloads up to 2 GB (far beyond the 100 MB M6 target).
        byte[] header = WriteHeader(checked((int)length));
        await stream.WriteAsync(header, cancellationToken);

        byte[] buffer = new byte[StreamCopyBufferSize];
        long remaining = length;
        long transferred = 0;

        while (remaining > 0)
        {
            int chunk = (int)Math.Min(buffer.Length, remaining);

            int read = await source.ReadAsync(
                buffer.AsMemory(0, chunk), cancellationToken);

            if (read == 0)
                throw new EndOfStreamException(
                    "Source stream ended before the payload was complete.");

            await stream.WriteAsync(
                buffer.AsMemory(0, read), cancellationToken);

            remaining -= read;
            transferred += read;
            progress?.Report(transferred);
        }

        await stream.FlushAsync(cancellationToken);
    }
}
