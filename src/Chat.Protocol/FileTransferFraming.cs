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
    /// changing the framing contract.
    /// </summary>
    public const long MaxTransferBytes = 64 * 1024 * 1024;

    /// <summary>Transfer token lifetime.</summary>
    public static readonly TimeSpan TokenLifetime = TimeSpan.FromSeconds(60);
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
}
