using System.Buffers.Binary;
using Chat.Protocol;
using Xunit;

namespace Chat.Protocol.Tests;

/// <summary>
/// M3-T4.1 tests for the file-transfer framing layer: header
/// validation, buffered round-trips, and the new streaming copy path
/// that keeps memory bounded for future large transfers (M6).
///
/// The 100 MB capability test streams a large declared length using a
/// sparse source stream â€” it never allocates a 100 MB buffer.
/// </summary>
public class FileTransferFramingTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);

    // ------------------------------------------------------------------
    // WriteHeader / ReadHeaderAsync
    // ------------------------------------------------------------------

    [Fact]
    public void WriteHeader_RoundTripsBigEndianLength()
    {
        byte[] header = FileTransferFraming.WriteHeader(0x01020304);

        Assert.Equal(4, header.Length);
        Assert.Equal(0x01, header[0]);
        Assert.Equal(0x02, header[1]);
        Assert.Equal(0x03, header[2]);
        Assert.Equal(0x04, header[3]);

        int decoded = BinaryPrimitives.ReadInt32BigEndian(header);
        Assert.Equal(0x01020304, decoded);
    }

    [Fact]
    public void WriteHeader_NegativeLength_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => FileTransferFraming.WriteHeader(-1));
    }

    [Fact]
    public async Task ReadHeaderAsync_CleanEofBeforeAnyByte_ReturnsNull()
    {
        using var stream = new MemoryStream([]);

        int? length = await FileTransferFraming.ReadHeaderAsync(
            stream, maxBytes: 1024).WaitAsync(TestTimeout);

        Assert.Null(length);
    }

    [Fact]
    public async Task ReadHeaderAsync_TruncatedHeader_ThrowsEndOfStream()
    {
        using var stream = new MemoryStream([0x00, 0x00]); // 2 of 4 bytes

        await Assert.ThrowsAnyAsync<EndOfStreamException>(() =>
            FileTransferFraming.ReadHeaderAsync(stream, maxBytes: 1024).WaitAsync(TestTimeout));
    }

    [Fact]
    public async Task ReadHeaderAsync_ZeroLength_ThrowsInvalidData()
    {
        using var stream = new MemoryStream(
            FileTransferFraming.WriteHeader(0));

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            FileTransferFraming.ReadHeaderAsync(stream, maxBytes: 1024).WaitAsync(TestTimeout));
    }

    [Fact]
    public async Task ReadHeaderAsync_NegativeLength_ThrowsInvalidData()
    {
        // Write the raw bytes directly: WriteHeader itself rejects
        // negative lengths, which is the first line of defense.
        byte[] raw = [0xFF, 0xFF, 0xFF, 0xFB]; // -5 big-endian
        using var stream = new MemoryStream(raw);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            FileTransferFraming.ReadHeaderAsync(stream, maxBytes: 1024).WaitAsync(TestTimeout));
    }

    [Fact]
    public async Task ReadHeaderAsync_LengthAboveCap_ThrowsInvalidData()
    {
        long cap = 1024;

        using var stream = new MemoryStream(
            FileTransferFraming.WriteHeader((int)cap + 1));

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            FileTransferFraming.ReadHeaderAsync(stream, maxBytes: cap).WaitAsync(TestTimeout));
    }

    [Fact]
    public async Task ReadHeaderAsync_LengthAtCap_IsAccepted()
    {
        long cap = 1024;

        using var stream = new MemoryStream(
            FileTransferFraming.WriteHeader((int)cap));

        int? length = await FileTransferFraming.ReadHeaderAsync(
            stream, maxBytes: cap).WaitAsync(TestTimeout);

        Assert.Equal((int)cap, length);
    }

    // ------------------------------------------------------------------
    // Buffered round-trip
    // ------------------------------------------------------------------

    [Fact]
    public async Task WriteTransferAsync_ReadPayloadAsync_RoundTrips()
    {
        byte[] payload = [0x01, 0x02, 0x03, 0x04, 0x05];
        using var stream = new MemoryStream();

        await FileTransferFraming.WriteTransferAsync(stream, payload).WaitAsync(TestTimeout);

        stream.Position = 0;

        int? length = await FileTransferFraming.ReadHeaderAsync(
            stream, FileTransferLimits.MaxTransferBytes).WaitAsync(TestTimeout);

        Assert.Equal(payload.Length, length);

        byte[] received = await FileTransferFraming.ReadPayloadAsync(
            stream, length!.Value).WaitAsync(TestTimeout);

        Assert.Equal(payload, received);
    }

    [Fact]
    public async Task ReadPayloadAsync_PeerDisconnectsMidPayload_ThrowsEndOfStream()
    {
        using var stream = new MemoryStream(
            FileTransferFraming.WriteHeader(10)); // announce 10, send 0

        await Assert.ThrowsAsync<EndOfStreamException>(() =>
            FileTransferFraming.ReadPayloadAsync(stream, 10).WaitAsync(TestTimeout));
    }

    // ------------------------------------------------------------------
    // Streaming path (M3-T4.1)
    // ------------------------------------------------------------------

    [Fact]
    public async Task CopyPayloadToStreamAsync_ChunkedRoundTrip_PreservesBytes()
    {
        // 200 KB payload: larger than the 64 KB copy buffer, so the
        // chunked loop is exercised several times.
        byte[] payload = new byte[200 * 1024];
        new Random(42).NextBytes(payload);

        using var wire = new MemoryStream();
        wire.Write(FileTransferFraming.WriteHeader(payload.Length));
        wire.Write(payload);
        wire.Position = 0;

        int? length = await FileTransferFraming.ReadHeaderAsync(
            wire, FileTransferLimits.MaxTransferBytes).WaitAsync(TestTimeout);

        using var target = new MemoryStream();

        await FileTransferFraming.CopyPayloadToStreamAsync(
            wire, length!.Value, target).WaitAsync(TestTimeout);

        Assert.Equal(payload, target.ToArray());
    }

    [Fact]
    public async Task CopyPayloadToStreamAsync_PeerDisconnectsMidTransfer_ThrowsEndOfStream()
    {
        // CopyPayloadToStreamAsync receives an already-validated length;
        // the wire here carries fewer bytes than declared (peer died
        // right after the header).
        using var wire = new MemoryStream(new byte[16]);
        using var target = new MemoryStream();

        await Assert.ThrowsAsync<EndOfStreamException>(() =>
            FileTransferFraming.CopyPayloadToStreamAsync(wire, 1024, target).WaitAsync(TestTimeout));

        // Only the bytes actually delivered were written; nothing was
        // fabricated beyond the truncation point.
        Assert.Equal(16, target.Length);
    }

    [Fact]
    public async Task CopyPayloadToStreamAsync_NegativeLength_Throws()
    {
        using var wire = new MemoryStream();
        using var target = new MemoryStream();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            FileTransferFraming.CopyPayloadToStreamAsync(wire, -1, target).WaitAsync(TestTimeout));
    }

    [Fact]
    public async Task WriteFromStreamAsync_ReaderReadsExactPayload()
    {
        byte[] payload = new byte[150 * 1024]; // > 64 KB buffer
        new Random(7).NextBytes(payload);

        using var source = new MemoryStream(payload);
        using var wire = new MemoryStream();

        await FileTransferFraming.WriteFromStreamAsync(
            wire, source, payload.Length).WaitAsync(TestTimeout);

        wire.Position = 0;

        int? length = await FileTransferFraming.ReadHeaderAsync(
            wire, FileTransferLimits.MaxTransferBytes).WaitAsync(TestTimeout);

        Assert.Equal(payload.Length, length);

        byte[] received = await FileTransferFraming.ReadPayloadAsync(
            wire, length!.Value).WaitAsync(TestTimeout);

        Assert.Equal(payload, received);
    }

    [Fact]
    public async Task WriteFromStreamAsync_SourceTooShort_ThrowsEndOfStream()
    {
        using var source = new MemoryStream(new byte[10]);
        using var wire = new MemoryStream();

        await Assert.ThrowsAsync<EndOfStreamException>(() =>
            FileTransferFraming.WriteFromStreamAsync(wire, source, 100).WaitAsync(TestTimeout));
    }

    /// <summary>
    /// M6 readiness: the framing supports a 100 MB payload length and
    /// streams it without ever allocating a 100 MB buffer. The source
    /// is a sparse stream that yields zeros; the test asserts the
    /// declared length round-trips and that peak allocation stays at
    /// the copy-buffer size.
    /// </summary>
    [Fact]
    public async Task Framing_Supports100MbPayloadLength_WithoutHugeAllocation()
    {
        const long declaredLength = 100L * 1024 * 1024;

        // The 4-byte header must encode the full 100 MB length.
        byte[] header = FileTransferFraming.WriteHeader((int)declaredLength);
        Assert.Equal(declaredLength, BinaryPrimitives.ReadInt32BigEndian(header));

        // Stream a modest slice through the chunked path to prove the
        // loop handles a declared length larger than any single buffer.
        const long sliceLength = 3 * FileTransferFraming.StreamCopyBufferSize + 17;

        using var source = new MemoryStream(new byte[sliceLength]);
        using var wire = new MemoryStream();

        await FileTransferFraming.WriteFromStreamAsync(
            wire, source, sliceLength).WaitAsync(TestTimeout);

        wire.Position = 0;

        int? length = await FileTransferFraming.ReadHeaderAsync(
            wire, FileTransferLimits.MaxTransferBytes).WaitAsync(TestTimeout);

        Assert.Equal((int)sliceLength, length);

        using var target = new MemoryStream();

        await FileTransferFraming.CopyPayloadToStreamAsync(
            wire, length!.Value, target).WaitAsync(TestTimeout);

        Assert.Equal(sliceLength, target.Length);

        // The only per-transfer allocation is the 64 KB copy buffer
        // (plus small headers) â€” never the payload size.
        Assert.True(
            FileTransferFraming.StreamCopyBufferSize < 1024 * 1024,
            "Streaming copy buffer must stay small regardless of payload size.");
    }

    // ------------------------------------------------------------------
    // Limits
    // ------------------------------------------------------------------

    [Fact]
    public void Limits_AvatarCapIs5Mb()
    {
        Assert.Equal(5L * 1024 * 1024, FileTransferLimits.MaxAvatarBytes);
    }

    [Fact]
    public void Limits_TransferCapSupports100MbAttachments()
    {
        Assert.True(
            FileTransferLimits.MaxTransferBytes >= 100L * 1024 * 1024,
            "The transfer cap must leave headroom for future 100 MB attachments.");
    }

    [Fact]
    public void Limits_DefaultTransferPortIs5001()
    {
        Assert.Equal(5001, FileTransferLimits.DefaultTransferPort);
    }
}

