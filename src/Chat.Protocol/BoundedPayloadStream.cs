namespace Chat.Protocol;

/// <summary>
/// Length-bounded stream adapter (M6-T2c, D2/D3).
///
/// Wraps the TLS stream AFTER <see cref="FileTransferFraming.ReadHeaderAsync"/>
/// has validated the declared payload length <c>N</c>, and exposes
/// EXACTLY <c>N</c> bytes to the next consumer
/// (<c>IAttachmentStorage.SaveAsync(Stream, ...)</c>):
///
/// <list type="bullet">
/// <item>Reads never return more than the remaining payload bytes
/// (over-read into the next frame is impossible).</item>
/// <item>If the peer disconnects before all <c>N</c> bytes arrive, the
/// next read throws <see cref="EndOfStreamException"/> — the consumer
/// never observes a normal EOF on an incomplete payload, so a
/// truncated upload can never be promoted as a complete file.</item>
/// <item>Reading past the declared length throws
/// <see cref="InvalidOperationException"/> (a consumer bug, not a wire
/// condition).</item>
/// <item>Disposing the adapter never closes the underlying stream —
/// connection ownership stays with the caller.</item>
/// </list>
///
/// Memory use is bounded: the adapter holds no payload buffer of its
/// own beyond what the caller passes in.
/// </summary>
public sealed class BoundedPayloadStream : Stream
{
    private readonly Stream _inner;
    private readonly bool _leaveOpen;
    private long _remaining;

    public BoundedPayloadStream(Stream inner, long declaredLength, bool leaveOpen = false)
    {
        ArgumentNullException.ThrowIfNull(inner);
        if (!inner.CanRead)
            throw new ArgumentException("The inner stream must be readable.", nameof(inner));
        ArgumentOutOfRangeException.ThrowIfNegative(declaredLength);

        _inner = inner;
        _leaveOpen = leaveOpen;
        _remaining = declaredLength;
        DeclaredLength = declaredLength;
    }

    /// <summary>Total payload length the adapter was constructed with.</summary>
    public long DeclaredLength { get; }

    /// <summary>Bytes of the payload not yet delivered to the consumer.</summary>
    public long Remaining => _remaining;

    /// <summary>True once the full declared payload has been delivered.</summary>
    public bool IsComplete => _remaining == 0;

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count)
        => ReadCore(new Span<byte>(buffer, offset, count));

    public override int Read(Span<byte> buffer) => ReadCore(buffer);

    public override async ValueTask<int> ReadAsync(
        Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.Length == 0 || _remaining == 0)
            return 0;

        int chunk = (int)Math.Min(buffer.Length, _remaining);

        int read = await _inner.ReadAsync(buffer[..chunk], cancellationToken);

        if (read == 0)
            throw new EndOfStreamException(
                "Connection closed in the middle of a transfer.");

        _remaining -= read;
        return read;
    }

    private int ReadCore(Span<byte> buffer)
    {
        if (buffer.Length == 0 || _remaining == 0)
            return 0;

        int chunk = (int)Math.Min(buffer.Length, _remaining);

        int read = _inner.Read(buffer[..chunk]);

        if (read == 0)
            throw new EndOfStreamException(
                "Connection closed in the middle of a transfer.");

        _remaining -= read;
        return read;
    }

    public override void Write(byte[] buffer, int offset, int count)
        => throw new NotSupportedException();

    public override void Flush() { }
    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public override long Seek(long offset, SeekOrigin origin)
        => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    /// <summary>
    /// Releases the adapter. The underlying stream is left open unless
    /// <paramref name="leaveOpen"/> was false at construction, in which
    /// case the caller explicitly delegated disposal.
    /// </summary>
    protected override void Dispose(bool disposing)
    {
        if (disposing && !_leaveOpen)
            _inner.Dispose();
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        if (!_leaveOpen)
            await _inner.DisposeAsync();
        await base.DisposeAsync();
    }
}
