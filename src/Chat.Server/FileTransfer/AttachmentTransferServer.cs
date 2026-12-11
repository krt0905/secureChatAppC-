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
/// Authorization (M6-T2d-1): token redemption proves the peer holds
/// a single-use token issued on the authenticated chat connection;
/// the token is CLAIM-BOUND (conversation, message, filename, size).
/// Conversation-level authorization is enforced TWICE:
/// 1. At token issuance (the JSON message handlers authorize before
///    calling <see cref="IFileTransferTokenService.IssueAttachment"/>).
/// 2. At transfer start (the AUTHORIZATION-SEAM recheck below, on
///    fresh server state, before any payload byte is read or sent).
/// The transfer-start recheck is the authorization linearization
/// point; revocation after it does not abort an in-flight transfer.
///
/// Upload safety: the ticket claims carry the validated original
/// filename (extension allowlist enforced at issuance); the storage
/// layer uses it only as metadata — the filesystem path is always
/// server-generated. Metadata persistence (attachment row INSERT) is
/// M6-T2d-2 scope and is intentionally NOT implemented here.
/// </summary>
public sealed class AttachmentTransferServer
{
    /// <summary>Wire kind value selecting a streaming attachment upload.</summary>
    public const string KindAttachmentUpload = "attachment_upload";

    /// <summary>Wire kind value selecting a streaming attachment download.</summary>
    public const string KindAttachmentDownload = "attachment_download";

    private readonly IFileTransferTokenService _tokens;
    private readonly IAttachmentStorage _storage;
    private readonly IAttachmentAuthorizationService _authorization;
    private readonly ILogger<AttachmentTransferServer> _logger;
    private readonly TransferAdmissionPolicy _admission;
    private readonly TransferTimeoutPolicy _timeouts;
    private readonly string _storageRoot;

    /// <summary>
    /// INTERNAL TEST-ONLY seam (M6-T2d-1). The former public mutable
    /// property <c>AllowPromotingUploadsForTests</c> was retired: a
    /// public settable production bypass is no longer part of the
    /// API. Tests construct the server through this internal factory
    /// instead; production composition roots can never enable the
    /// promoting path.
    /// </summary>
    internal bool AllowPromotingUploadsForTests { get; private set; }

    /// <summary>
    /// INTERNAL test factory: enables the promoting upload path for
    /// loopback/timeout/admission tests only. Production code must
    /// use the public constructor, which leaves the seam disabled —
    /// uploads are then rejected unless a claim-bound token passes
    /// the transfer-start authorization recheck.
    /// </summary>
    internal static AttachmentTransferServer CreateForTests(
        IFileTransferTokenService tokens,
        IAttachmentStorage storage,
        ILogger<AttachmentTransferServer> logger,
        IAttachmentAuthorizationService authorization,
        TransferAdmissionPolicy? admission = null,
        string? storageRoot = null,
        TransferTimeoutPolicy? timeouts = null)
    {
        return new AttachmentTransferServer(
            tokens, storage, logger, authorization, admission,
            storageRoot, timeouts)
        {
            AllowPromotingUploadsForTests = true
        };
    }

    public AttachmentTransferServer(
        IFileTransferTokenService tokens,
        IAttachmentStorage storage,
        ILogger<AttachmentTransferServer> logger,
        IAttachmentAuthorizationService authorization,
        TransferAdmissionPolicy? admission = null,
        string? storageRoot = null,
        TransferTimeoutPolicy? timeouts = null)
    {
        _tokens = tokens;
        _storage = storage;
        _authorization = authorization;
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
        // payload phase gets its own idle/total budgets below and must
        // NOT inherit this deadline (a 100 MiB transfer can take
        // longer than 30 s on a real network).
        using var controlCts = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken);
        controlCts.CancelAfter(_timeouts.ControlPhase);

        try
        {
            await HandleControlPhaseAsync(stream, controlCts.Token, cancellationToken);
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
        CancellationToken controlToken,
        CancellationToken connectionToken)
    {
        // 1. Read the transfer token (length-prefixed, small cap).
        int? tokenLength = await FileTransferFraming.ReadHeaderAsync(
            stream, maxBytes: 256, controlToken);

        if (tokenLength is null)
            return;

        byte[] tokenBytes = await FileTransferFraming.ReadPayloadAsync(
            stream, tokenLength.Value, controlToken);

        string token = Encoding.UTF8.GetString(tokenBytes);

        // 2. Read the requested kind.
        int? kindLength = await FileTransferFraming.ReadHeaderAsync(
            stream, maxBytes: 32, controlToken);

        if (kindLength is null)
            return;

        byte[] kindBytes = await FileTransferFraming.ReadPayloadAsync(
            stream, kindLength.Value, controlToken);

        string kind = Encoding.UTF8.GetString(kindBytes);

        // 3. Single-use redemption: unknown/expired/reused/wrong-kind
        //    tokens are all rejected identically. The raw token value
        //    is NEVER logged.
        FileTransferTicket? ticket = _tokens.Redeem(token, kind);

        if (ticket is null)
        {
            await WriteStatusAsync(stream, rejected: true, controlToken);
            _logger.LogWarning(
                "Attachment transfer rejected: invalid or expired token ({Kind}).",
                kind);
            return;
        }

        if (kind == KindAttachmentUpload)
        {
            await WriteStatusAsync(stream, rejected: false, controlToken);

            // The payload phase must NOT inherit the control-phase
            // budget: it has its own idle/total budgets. Pass the
            // connection token (unbounded here) downstream.
            await HandleUploadAsync(stream, ticket, connectionToken);
        }
        else if (kind == KindAttachmentDownload)
        {
            await HandleDownloadAsync(stream, ticket, connectionToken);
        }
        else
        {
            await WriteStatusAsync(stream, rejected: true, controlToken);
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
        // 4. Claim-bound ticket (M6-T2d-1): attachment kinds MUST carry
        //    claims. A null-claims ticket for an attachment kind cannot
        //    be produced by IssueAttachment (fail-closed), so reaching
        //    here means a forged/legacy ticket — reject.
        if (ticket.Claims is null)
        {
            await WriteStatusAsync(stream, rejected: true, cancellationToken);
            _logger.LogWarning(
                "Attachment upload rejected for {Username}: ticket has no attachment claims.",
                ticket.Username);
            return;
        }

        // 5. TRANSFER-START AUTHORIZATION RECHECK (M6-T2d-1). This is
        //    the authorization linearization point for uploads: it
        //    runs on FRESH server state (membership, block status,
        //    conversation existence) AFTER token redemption and BEFORE
        //    the admission lease, the size header and the first payload
        //    byte. Revocation after this point does not abort an
        //    in-flight transfer (task §14 E/F).
        AttachmentAuthorizationStatus status =
            await _authorization.AuthorizeUploadAsync(
                ticket.Username, ticket.Claims.ConversationId,
                cancellationToken);

        if (status != AttachmentAuthorizationStatus.Allowed)
        {
            await WriteStatusAsync(stream, rejected: true, cancellationToken);
            _logger.LogInformation(
                "Attachment upload denied for {Username} in conversation {ConversationId}: {Status}.",
                ticket.Username, ticket.Claims.ConversationId, status);
            return;
        }

        // 6. Read the payload header with the 100 MiB attachment cap.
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

        // 7. Admission control (D7): bound concurrent payload work.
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
            await HandleUploadPayloadAsync(
                stream, ticket, length.Value, cancellationToken);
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

        // 5c. Stream the payload into storage through the bounded
        //    adapter. The adapter delivers EXACTLY the declared byte
        //    count; premature EOF surfaces as EndOfStreamException
        //    inside SaveAsync, so a truncated upload can never be
        //    promoted as a complete file.
        //
        //    AUTHORIZATION-SEAM (M6-T2d-1): the transfer-start
        //    recheck has ALREADY run in HandleUploadAsync (before the
        //    admission lease and the size header). Nothing here reads
        //    authorization state again — the linearization point is
        //    upstream, before the first payload byte is consumed.
        StoredAttachment stored;

        try
        {
            await using var payload = new BoundedPayloadStream(
                progressStream, declaredLength, leaveOpen: true);

            // The ticket claims carry the validated original filename
            // (extension allowlist was enforced at token issuance).
            // The storage layer uses it ONLY as metadata for the type
            // policy; the filesystem path is always server-generated.
            stored = await _storage.SaveAsync(
                payload, ticket.Claims.OriginalFileName, payloadCts.Token);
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
        // 1. Claim-bound ticket (M6-T2d-1): attachment downloads MUST
        //    carry claims with a message id. A null-claims ticket for
        //    an attachment kind cannot be produced by IssueAttachment
        //    (fail-closed), so reaching here means a forged/legacy
        //    ticket — reject.
        if (ticket.Claims?.MessageId is not long messageId)
        {
            await WriteStatusAsync(stream, rejected: true, cancellationToken);
            _logger.LogWarning(
                "Attachment download rejected for {Username}: ticket has no message claim.",
                ticket.Username);
            return;
        }

        // 2. TRANSFER-START AUTHORIZATION RECHECK (M6-T2d-1). This is
        //    the authorization linearization point for downloads: it
        //    runs on FRESH server state (message existence, conversation
        //    membership, block status, history access) AFTER token
        //    redemption and BEFORE the storage file is opened and
        //    before any byte is sent. Revocation after this point does
        //    not abort an in-flight transfer (task §14 E/F).
        (AttachmentAuthorizationStatus Status, string? StorageName) check =
            await _authorization.AuthorizeDownloadAsync(
                ticket.Username, messageId, cancellationToken);

        if (check.Status != AttachmentAuthorizationStatus.Allowed ||
            check.StorageName is null)
        {
            await WriteStatusAsync(stream, rejected: true, cancellationToken);
            _logger.LogInformation(
                "Attachment download denied for {Username} (message {MessageId}): {Status}.",
                ticket.Username, messageId, check.Status);
            return;
        }

        // 3. Open the stored file. The storage name comes from the
        //    server-side attachment row (never client input); the
        //    storage layer validates it against path traversal.
        AttachmentReadStream? stored;

        try
        {
            stored = await _storage.OpenReadAsync(
                check.StorageName, cancellationToken);
        }
        catch (ArgumentException)
        {
            stored = null;
        }

        if (stored is null)
        {
            await WriteStatusAsync(stream, rejected: true, cancellationToken);
            _logger.LogInformation(
                "Attachment download rejected for {Username}: stored file missing ({StorageName}).",
                ticket.Username, check.StorageName);
            return;
        }

        await using (stored.Content)
        {
            // 4. Final ok, then content type (length-prefixed) and the
            //    raw bytes, streamed in chunks — the file is never
            //    fully buffered in memory (same wire format as avatars).
            await WriteStatusAsync(stream, rejected: false, cancellationToken);

            byte[] typeBytes = Encoding.UTF8.GetBytes(stored.ContentType);
            await FileTransferFraming.WriteTransferAsync(
                stream, typeBytes, cancellationToken);
            await FileTransferFraming.WriteFromStreamAsync(
                stream, stored.Content, stored.SizeBytes, cancellationToken);
        }

        _logger.LogInformation(
            "Attachment downloaded for {Username} ({StorageName}, {Bytes} bytes).",
            ticket.Username, stored.StorageName, stored.SizeBytes);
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
