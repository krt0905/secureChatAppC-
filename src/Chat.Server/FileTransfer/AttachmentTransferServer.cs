using System.IO;
using System.Net.Security;
using System.Text;
using Chat.Protocol;
using Chat.Server.Core.Files;
using Chat.Server.Infrastructure;
using Microsoft.Extensions.Logging;

namespace Chat.Server.FileTransfer;

/// <summary>
/// Streaming attachment transfer handler (M6-T2c).
///
/// Handles one attachment upload or download on the dedicated TLS
/// file-transfer channel, reusing the SAME wire protocol as
/// <see cref="FileTransferServer"/> (token frame → kind frame → status
/// byte → payload frames). The kind frame value "attachment_upload" /
/// "attachment_download" selects this handler; avatar kinds
/// ("upload"/"download") keep their existing behavior unchanged.
///
/// Streaming contract (D2/D3):
/// - Upload: after the header validates against
///   <see cref="FileTransferLimits.MaxAttachmentBytes"/>, the payload
///   is exposed to <see cref="IAttachmentStorage.SaveAsync"/> through
///   <see cref="BoundedPayloadStream"/>, which delivers EXACTLY the
///   declared byte count and throws
///   <see cref="EndOfStreamException"/> on premature EOF. A truncated
///   upload therefore never reaches promotion as a complete file.
/// - Download: the stored file is opened via
///   <see cref="IAttachmentStorage.OpenReadAsync"/> and streamed with
///   <see cref="FileTransferFraming.WriteFromStreamAsync"/> — the file
///   is never fully buffered in memory.
///
/// Authorization note (M6-T2d seam): token redemption proves the peer
/// holds a single-use token issued on the authenticated chat
/// connection, but conversation-level authorization for attachments
/// does NOT exist yet. This handler is therefore reachable only via
/// the internal/test seam (direct construction or DI); no public JSON
/// message handler issues attachment tokens in M6-T2c. M6-T2d must
/// add the transfer-time authorization recheck at the point marked
/// AUTHORIZATION-SEAM below, before any payload byte is read or sent.
/// </summary>
public sealed class AttachmentTransferServer
{
    /// <summary>Wire kind value selecting a streaming attachment upload.</summary>
    public const string KindAttachmentUpload = "attachment_upload";

    /// <summary>Wire kind value selecting a streaming attachment download.</summary>
    public const string KindAttachmentDownload = "attachment_download";

    private readonly IFileTransferTokenService _tokens;
    private readonly IAttachmentStorage _storage;
    private readonly ILogger<AttachmentTransferServer> _logger;
    private readonly TransferAdmissionPolicy _admission;
    private readonly TransferTimeoutPolicy _timeouts;
    private readonly string _storageRoot;

    public AttachmentTransferServer(
        IFileTransferTokenService tokens,
        IAttachmentStorage storage,
        ILogger<AttachmentTransferServer> logger,
        TransferAdmissionPolicy? admission = null,
        string? storageRoot = null,
        TransferTimeoutPolicy? timeouts = null)
    {
        _tokens = tokens;
        _storage = storage;
        _logger = logger;
        _admission = admission ?? new TransferAdmissionPolicy();
        _timeouts = timeouts ?? new TransferTimeoutPolicy();
        _storageRoot = storageRoot
            ?? (storage as FileSystemAttachmentStorage)?.RootDirectory
            ?? AppContext.BaseDirectory;
    }

    /// <summary>
    /// Handles one attachment transfer connection end to end. The TLS
    /// handshake must already be complete; the stream is owned by the
    /// caller, which disposes it.
    /// </summary>
    public async Task HandleConnectionAsync(
        SslStream stream,
        CancellationToken cancellationToken)
    {
        // Control phase (D4): token frame + kind frame + redemption +
        // initial status are bounded by the control-phase budget. The
        // payload phase gets its own idle/total budgets below.
        using var controlCts = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken);
        controlCts.CancelAfter(_timeouts.ControlPhase);

        try
        {
            await HandleControlPhaseAsync(stream, controlCts.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Control phase exceeded its budget: connection discarded.
            _logger.LogInformation(
                "Attachment transfer rejected: control phase timed out.");
        }
    }

    private async Task HandleControlPhaseAsync(
        SslStream stream,
        CancellationToken cancellationToken)
    {
        // 1. Read the transfer token (length-prefixed, small cap).
        int? tokenLength = await FileTransferFraming.ReadHeaderAsync(
            stream, maxBytes: 256, cancellationToken);

        if (tokenLength is null)
            return;

        byte[] tokenBytes = await FileTransferFraming.ReadPayloadAsync(
            stream, tokenLength.Value, cancellationToken);

        string token = Encoding.UTF8.GetString(tokenBytes);

        // 2. Read the requested kind.
        int? kindLength = await FileTransferFraming.ReadHeaderAsync(
            stream, maxBytes: 32, cancellationToken);

        if (kindLength is null)
            return;

        byte[] kindBytes = await FileTransferFraming.ReadPayloadAsync(
            stream, kindLength.Value, cancellationToken);

        string kind = Encoding.UTF8.GetString(kindBytes);

        // 3. Single-use redemption: unknown/expired/reused/wrong-kind
        //    tokens are all rejected identically. The raw token value
        //    is NEVER logged.
        FileTransferTicket? ticket = _tokens.Redeem(token, kind);

        if (ticket is null)
        {
            await WriteStatusAsync(stream, rejected: true, cancellationToken);
            _logger.LogWarning(
                "Attachment transfer rejected: invalid or expired token ({Kind}).",
                kind);
            return;
        }

        if (kind == KindAttachmentUpload)
        {
            await WriteStatusAsync(stream, rejected: false, cancellationToken);
            await HandleUploadAsync(stream, ticket, cancellationToken);
        }
        else if (kind == KindAttachmentDownload)
        {
            await HandleDownloadAsync(stream, ticket, cancellationToken);
        }
        else
        {
            await WriteStatusAsync(stream, rejected: true, cancellationToken);
            _logger.LogWarning(
                "Attachment transfer rejected: unknown kind ({Kind}).",
                kind);
        }
    }

    private async Task HandleUploadAsync(
        SslStream stream,
        FileTransferTicket ticket,
        CancellationToken cancellationToken)
    {
        // 4. Read the payload header with the 100 MiB attachment cap.
        //    Oversized/zero headers are rejected by the framing layer
        //    before any allocation.
        int? length;

        try
        {
            length = await FileTransferFraming.ReadHeaderAsync(
                stream, FileTransferLimits.MaxAttachmentBytes, cancellationToken);
        }
        catch (InvalidDataException)
        {
            await WriteStatusAsync(stream, rejected: true, cancellationToken);
            _logger.LogInformation(
                "Attachment upload rejected for {Username}: invalid transfer size.",
                ticket.Username);
            return;
        }

        if (length is null)
        {
            await WriteStatusAsync(stream, rejected: true, cancellationToken);
            return;
        }

        // 5. Admission control (D7): bound concurrent payload work.
        //    The lease is acquired BEFORE any payload byte is read and
        //    released in a finally block on every path. Excess
        //    transfers get the same rejected status byte as invalid
        //    tokens (the wire cannot distinguish "busy"); the
        //    throttling is logged server-side.
        TransferLease? lease = await _admission.TryAcquireAsync(
            TimeSpan.FromSeconds(5), cancellationToken);

        if (lease is null)
        {
            await WriteStatusAsync(stream, rejected: true, cancellationToken);
            _logger.LogInformation(
                "Attachment upload rejected for {Username}: transfer slots busy.",
                ticket.Username);
            return;
        }

        try
        {
            await HandleUploadPayloadAsync(stream, ticket, length.Value, cancellationToken);
        }
        finally
        {
            lease.Dispose();
        }
    }

    private async Task HandleUploadPayloadAsync(
        SslStream stream,
        FileTransferTicket ticket,
        long declaredLength,
        CancellationToken cancellationToken)
    {
        // 5a. Disk-capacity gate (D8): verify the storage volume can
        //    hold one max-size upload plus reserve BEFORE staging.
        //    Undeterminable capacity fails closed.
        if (!DiskCapacityGate.HasFreeSpace(
                _storageRoot, FileTransferLimits.MinFreeDiskBytes))
        {
            await WriteStatusAsync(stream, rejected: true, cancellationToken);
            _logger.LogWarning(
                "Attachment upload rejected for {Username}: insufficient disk capacity.",
                ticket.Username);
            return;
        }

        // 5b. Payload phase (D4): the payload is bounded by an IDLE
        //    timeout (reset on every progress) AND a TOTAL budget
        //    (never reset). A slow-but-active transfer survives; a
        //    stalled one is reaped deterministically.
        using var totalCts = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken);
        totalCts.CancelAfter(_timeouts.PayloadTotal);

        using var idleCts = new CancellationTokenSource();
        using var idleTimer = new System.Threading.Timer(
            _ => idleCts.Cancel(),
            null, _timeouts.PayloadIdle, Timeout.InfiniteTimeSpan);

        // Every successful read resets ONLY the idle deadline.
        using var progressStream = new IdleResetStream(
            stream, idleTimer, _timeouts.PayloadIdle);

        using var payloadCts = CancellationTokenSource.CreateLinkedTokenSource(
            totalCts.Token, idleCts.Token, cancellationToken);

        // 5c. Disk-capacity gate (D8): verify the storage volume can
        //    hold one max-size upload plus reserve BEFORE staging.
        //    Undeterminable capacity fails closed.
        if (!DiskCapacityGate.HasFreeSpace(
                _storageRoot, FileTransferLimits.MinFreeDiskBytes))
        {
            await WriteStatusAsync(stream, rejected: true, cancellationToken);
            _logger.LogWarning(
                "Attachment upload rejected for {Username}: insufficient disk capacity.",
                ticket.Username);
            return;
        }

        // 5d. Stream the payload into storage through the bounded
        //    adapter. The adapter delivers EXACTLY the declared byte
        //    count; premature EOF surfaces as EndOfStreamException
        //    inside SaveAsync, so a truncated upload can never be
        //    promoted as a complete file.
        //
        //    AUTHORIZATION-SEAM (M6-T2d): the transfer-time
        //    authorization recheck (conversation membership, quota,
        //    per-user limits) belongs HERE — after token redemption,
        //    admission and header validation, BEFORE the first
        //    payload byte is consumed into staging.
        StoredAttachment stored;

        try
        {
            await using var payload = new BoundedPayloadStream(
                progressStream, declaredLength, leaveOpen: true);

            // The original filename is metadata only; the transport
            // does not carry one in M6-T2c, so a neutral placeholder
            // with an allowed extension (.txt) is used. Documents are
            // not magic-byte sniffed (M6-T2a scope), so any payload
            // passes content validation; the real filename and its
            // extension arrive with the attachment metadata message in
            // M6-T2d, which re-validates the type policy.
            stored = await _storage.SaveAsync(
                payload, "attachment.txt", cancellationToken);
        }
        catch (FileValidationException ex)
        {
            await WriteStatusAsync(stream, rejected: true, cancellationToken);
            _logger.LogInformation(
                "Attachment upload rejected for {Username}: {Code}.",
                ticket.Username, ex.ErrorCode);
            return;
        }
        catch (EndOfStreamException)
        {
            // Peer disconnected mid-payload; the staging file was
            // already cleaned up by the storage layer. Nothing was
            // promoted, so the failure is safe to report generically.
            await WriteStatusAsync(stream, rejected: true, cancellationToken);
            _logger.LogInformation(
                "Attachment upload rejected for {Username}: truncated payload.",
                ticket.Username);
            return;
        }
        catch (OperationCanceledException) when (idleCts.IsCancellationRequested)
        {
            // Idle budget exceeded: no bytes arrived for the idle
            // window. The transfer is reaped; nothing was promoted.
            await WriteStatusAsync(stream, rejected: true, cancellationToken);
            _logger.LogInformation(
                "Attachment upload rejected for {Username}: idle timeout.",
                ticket.Username);
            return;
        }
        catch (OperationCanceledException) when (totalCts.IsCancellationRequested)
        {
            // Total budget exceeded: absolute ceiling for one upload.
            await WriteStatusAsync(stream, rejected: true, cancellationToken);
            _logger.LogInformation(
                "Attachment upload rejected for {Username}: total budget exceeded.",
                ticket.Username);
            return;
        }

        // 6. Final ok. M6-T2d will persist the metadata row (including
        //    stored.Sha256) and only then confirm; in M6-T2c the
        //    promoted file is the durable result.
        await WriteStatusAsync(stream, rejected: false, cancellationToken);

        _logger.LogInformation(
            "Attachment stored for {Username} as {StorageName} ({Bytes} bytes).",
            ticket.Username, stored.StorageName, stored.SizeBytes);
    }

    private async Task HandleDownloadAsync(
        SslStream stream,
        FileTransferTicket ticket,
        CancellationToken cancellationToken)
    {
        // The ticket carries the storage id to download in M6-T2d
        // (issued after conversation authorization). In M6-T2c the
        // token service has no attachment-aware ticket payload, so the
        // download path is exercised through the test seam where the
        // ticket username maps to a stored attachment via the test's
        // own token issuance. The production download flow (metadata
        // lookup → authorization → OpenReadAsync) is completed in
        // M6-T2d; here we reject downloads that do not resolve.
        //
        // AUTHORIZATION-SEAM (M6-T2d): the download authorization
        // recheck (conversation membership for the attachment) belongs
        // HERE — before OpenReadAsync and before any byte is sent.
        await WriteStatusAsync(stream, rejected: true, cancellationToken);
        _logger.LogInformation(
            "Attachment download rejected for {Username}: not available until M6-T2d.",
            ticket.Username);
    }

    private static async Task WriteStatusAsync(
        Stream stream,
        bool rejected,
        CancellationToken cancellationToken)
    {
        byte[] status = [(byte)(rejected ? 1 : 0)];
        await stream.WriteAsync(status, cancellationToken);
        await stream.FlushAsync(cancellationToken);
    }
}

/// <summary>
/// Read-side wrapper that resets the payload idle deadline on every
/// successful read (M6-T2c, D4). Progress resets ONLY the idle
/// deadline — never the total budget. Reads are forwarded verbatim;
/// the wrapper never buffers.
/// </summary>
internal sealed class IdleResetStream : Stream
{
    private readonly Stream _inner;
    private readonly System.Threading.Timer _idleTimer;
    private readonly TimeSpan _idleTimeout;

    public IdleResetStream(
        Stream inner,
        System.Threading.Timer idleTimer,
        TimeSpan idleTimeout)
    {
        _inner = inner;
        _idleTimer = idleTimer;
        _idleTimeout = idleTimeout;
    }

    private void ResetIdle()
        => _idleTimer.Change(_idleTimeout, Timeout.InfiniteTimeSpan);

    public override bool CanRead => _inner.CanRead;
    public override bool CanSeek => false;
    public override bool CanWrite => _inner.CanWrite;
    public override long Length => _inner.Length;
    public override long Position
    {
        get => _inner.Position;
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        int read = _inner.Read(buffer, offset, count);
        if (read > 0)
            ResetIdle();
        return read;
    }

    public override async ValueTask<int> ReadAsync(
        Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        int read = await _inner.ReadAsync(buffer, cancellationToken);
        if (read > 0)
            ResetIdle();
        return read;
    }

    public override void Write(byte[] buffer, int offset, int count)
        => _inner.Write(buffer, offset, count);

    public override async Task WriteAsync(
        byte[] buffer, int offset, int count,
        CancellationToken cancellationToken = default)
        => await _inner.WriteAsync(buffer, offset, count, cancellationToken);

    public override void Flush() => _inner.Flush();

    public override long Seek(long offset, SeekOrigin origin)
        => throw new NotSupportedException();

    public override void SetLength(long value)
        => throw new NotSupportedException();
}
