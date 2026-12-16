using System.IO;
using System.Net.Security;
using System.Text;
using Chat.Protocol;
using Chat.Server.Core;
using Chat.Server.Core.Auth;
using Chat.Server.Core.Files;
using Chat.Server.Core.Profiles;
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
/// Conversation-level authorization is enforced THREE times:
/// 1. At token issuance (the JSON message handlers authorize before
///    calling <see cref="IFileTransferTokenService.IssueAttachment"/>).
/// 2. At transfer start (the AUTHORIZATION-SEAM recheck below, on
///    fresh server state, before any payload byte is read or sent).
/// 3. FINAL authorization immediately before the database commit
///    (M6-T2d-2): the same recheck runs again after the file is
///    promoted but BEFORE the message + attachment metadata rows are
///    persisted, so a revocation/block that landed during the
///    (potentially minutes-long) payload phase still stops the
///    commit. The repository transaction then re-verifies membership
///    under the S4 FOR SHARE lock — COMMIT is the linearization
///    point.
///
/// Upload safety: the ticket claims carry the validated original
/// filename (extension allowlist enforced at issuance); the storage
/// layer uses it only as metadata — the filesystem path is always
/// server-generated.
///
/// Persistence + compensation (M6-T2d-2): after promotion the server
/// persists the ATTACHMENT message and its metadata row ATOMICALLY
/// (one transaction, S4 semantics for GROUP). Only after a successful
/// COMMIT is the final ok status sent. If persistence fails BEFORE a
/// commit, the promoted file is compensated away with
/// <see cref="IAttachmentStorage.DeleteIfExistsAsync"/> — only THIS
/// upload's file, never a file referenced by an existing row. On an
/// AMBIGUOUS commit outcome (exception after the commit call started)
/// the file is deliberately KEPT: deleting it could destroy a
/// committed message's attachment (fail-safe over fail-fast).
///
/// Delivery (M6-T2d-2): after the ACK, a non-duplicate PRIVATE upload
/// pushes "private.received" to the online recipient; a GROUP upload
/// pushes "groups.received" to each online ACTIVE member except the
/// sender, with the member-list read and enqueues INSIDE the per-group
/// delivery gate (O5). Duplicates are never re-forwarded.
///
/// WIRE LIMITATION (task §17): the single status byte cannot carry
/// the committed message id or an operation result. The client learns
/// the message id through subsequent history/conversation reads; the
/// upload ACK only signals stored-or-rejected. This is a documented
/// protocol limitation, not a silent format change.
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

    // M6-T2d-2 persistence + delivery dependencies. All optional:
    // when null (legacy test construction via CreateForTests without
    // the new parameters) the server keeps the M6-T2c behavior —
    // the promoted file is the durable result and no metadata row is
    // written. The PRODUCTION composition root always supplies them.
    private readonly IMessageRepository? _messages;
    private readonly IAccountRepository? _accounts;
    private readonly SessionManager? _sessions;
    private readonly IGroupDeliveryCoordinator? _delivery;
    private readonly IGroupRepository? _groups;
    private readonly IConversationRepository? _conversations;
    private readonly IUserProfileRepository? _profiles;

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
        TransferTimeoutPolicy? timeouts = null,
        IMessageRepository? messages = null,
        IAccountRepository? accounts = null,
        SessionManager? sessions = null,
        IGroupDeliveryCoordinator? delivery = null,
        IGroupRepository? groups = null,
        IConversationRepository? conversations = null,
        IUserProfileRepository? profiles = null)
    {
        return new AttachmentTransferServer(
            tokens, storage, logger, authorization, admission,
            storageRoot, timeouts, messages, accounts, sessions,
            delivery, groups, conversations, profiles)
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
        TransferTimeoutPolicy? timeouts = null,
        IMessageRepository? messages = null,
        IAccountRepository? accounts = null,
        SessionManager? sessions = null,
        IGroupDeliveryCoordinator? delivery = null,
        IGroupRepository? groups = null,
        IConversationRepository? conversations = null,
        IUserProfileRepository? profiles = null)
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
        _messages = messages;
        _accounts = accounts;
        _sessions = sessions;
        _delivery = delivery;
        _groups = groups;
        _conversations = conversations;
        _profiles = profiles;
    }

    /// <summary>
    /// Handles one attachment transfer connection end to end. The TLS
    /// handshake must already be complete; the stream is owned by the
    /// caller, which disposes it.
    /// </summary>
    public async Task HandleConnectionAsync(
        Stream stream,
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
        Stream stream,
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
        Stream stream,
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
        Stream stream,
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

        // 6. FINAL AUTHORIZATION + PERSISTENCE (M6-T2d-2). The file is
        //    promoted; before it becomes a message the server runs the
        //    final authorization recheck (fresh state — a revocation
        //    or block that landed during the payload phase stops the
        //    commit) and then persists the message + attachment
        //    metadata ATOMICALLY. Only a committed persist is ACKed.
        //    When the persistence dependencies are absent (legacy test
        //    construction), the M6-T2c behavior is preserved: the
        //    promoted file is the durable result.
        if (_messages is null ||
            _accounts is null ||
            ticket.Claims is null)
        {
            await WriteStatusAsync(stream, rejected: false, cancellationToken);

            _logger.LogInformation(
                "Attachment stored for {Username} as {StorageName} ({Bytes} bytes); metadata persistence not configured.",
                ticket.Username, stored.StorageName, stored.SizeBytes);
            return;
        }

        await FinalizeUploadAsync(
            stream, ticket, stored, cancellationToken);
    }

    /// <summary>
    /// Final authorization → atomic persist → ACK → delivery, with
    /// compensation on pre-commit failure (M6-T2d-2).
    /// </summary>
    private async Task FinalizeUploadAsync(
        Stream stream,
        FileTransferTicket ticket,
        StoredAttachment stored,
        CancellationToken cancellationToken)
    {
        var claims = ticket.Claims!;

        // 6a. Resolve the sender's account id from the ticket's
        //     authenticated username (never from client input).
        AccountRecord? sender;

        try
        {
            sender = await _accounts!.FindByUsernameAsync(
                ticket.Username, cancellationToken);
        }
        catch (Exception ex) when (
            ex is InvalidOperationException or System.Data.Common.DbException)
        {
            await CompensateAsync(stream, ticket, stored,
                "sender resolution failed", ex, cancellationToken);
            return;
        }

        if (sender is null)
        {
            await WriteStatusAsync(stream, rejected: true, cancellationToken);
            _logger.LogWarning(
                "Attachment upload rejected for {Username}: account no longer exists.",
                ticket.Username);
            return;
        }

        // 6b. FINAL AUTHORIZATION RECHECK (task §6): the same
        //     conversation-level rules as the transfer-start recheck,
        //     run on fresh state AFTER the payload phase and BEFORE
        //     the database commit. The repository transaction then
        //     re-verifies membership under the S4 FOR SHARE lock.
        AttachmentAuthorizationStatus finalStatus;

        try
        {
            finalStatus = await _authorization.AuthorizeUploadAsync(
                ticket.Username, claims.ConversationId, cancellationToken);
        }
        catch (Exception ex) when (
            ex is InvalidOperationException or System.Data.Common.DbException)
        {
            await CompensateAsync(stream, ticket, stored,
                "final authorization failed", ex, cancellationToken);
            return;
        }

        if (finalStatus != AttachmentAuthorizationStatus.Allowed)
        {
            // The file was promoted but must never become a message:
            // compensate by deleting THIS upload's file only.
            await CompensateAsync(stream, ticket, stored,
                $"final authorization denied ({finalStatus})", null,
                cancellationToken);
            return;
        }

        // 6c. Atomic persist: message row (ATTACHMENT) + attachment
        //     metadata row in ONE transaction (S4 semantics for
        //     GROUP: FOR SHARE lock + membership check + idempotent
        //     persist; COMMIT is the linearization point).
        bool isGroup = await IsGroupConversationAsync(
            claims.ConversationId, cancellationToken);

        AttachmentSendAuthorization saved;

        try
        {
            saved = await _messages!.SaveAttachmentMessageAsync(
                claims.ConversationId,
                sender.Id,
                claims.OperationId,
                isGroup,
                claims.OriginalFileName,
                stored.StorageName,
                stored.ContentType,
                stored.SizeBytes,
                stored.Sha256,
                cancellationToken);
        }
        catch (Exception ex) when (
            ex is InvalidOperationException or System.Data.Common.DbException)
        {
            await CompensateAsync(stream, ticket, stored,
                "metadata persistence failed", ex, cancellationToken);
            return;
        }

        switch (saved.Status)
        {
            case AttachmentSendAuthorizationStatus.ConversationNotFound:
            case AttachmentSendAuthorizationStatus.NotMember:
            case AttachmentSendAuthorizationStatus.Blocked:
            case AttachmentSendAuthorizationStatus.SenderNotFound:
                // Authorization failed at the transaction level — the
                // promoted file must be compensated away. Blocked
                // (M6-T3 Phase C): the bidirectional block re-check
                // inside the persist transaction caught a block that
                // committed after the transfer server's final
                // authorization — same compensation, generic
                // rejected byte (the wire cannot carry the
                // distinction; task §17).
                await CompensateAsync(stream, ticket, stored,
                    $"persist denied ({saved.Status})", null,
                    cancellationToken);
                return;

            case AttachmentSendAuthorizationStatus.Failed:
                // Transaction rolled back — no partial state. The
                // promoted file is orphaned; compensate.
                await CompensateAsync(stream, ticket, stored,
                    "persist transaction failed", null, cancellationToken);
                return;

            case AttachmentSendAuthorizationStatus.OperationConflict:
                // The operationId was reused for a DIFFERENT message.
                // Nothing was written for THIS upload; the promoted
                // file is orphaned — compensate. The client gets the
                // same generic rejected byte (the wire cannot carry
                // the distinction; task §17).
                await CompensateAsync(stream, ticket, stored,
                    "operationId conflict", null, cancellationToken);
                return;
        }

        // 7. Final ok — ONLY after a committed persist (Saved or
        //    Duplicate). WIRE LIMITATION (task §17): the single status
        //    byte cannot carry the committed message id; the client
        //    learns it via subsequent history/conversation reads.
        await WriteStatusAsync(stream, rejected: false, cancellationToken);

        var persisted = saved.Message!;

        _logger.LogInformation(
            "Attachment message {MessageId} persisted for {Username} in conversation {ConversationId} ({Status}, {Bytes} bytes, {StorageName}).",
            persisted.Id, ticket.Username, claims.ConversationId,
            saved.Status, stored.SizeBytes, stored.StorageName);

        // 8. Delivery (save → ACK → forward). Duplicates are never
        //    re-forwarded — recipients already got the original push.
        if (persisted.WasDuplicate)
            return;

        try
        {
            if (isGroup)
            {
                await DeliverGroupUploadAsync(
                    ticket, sender, persisted, cancellationToken);
            }
            else
            {
                await DeliverPrivateUploadAsync(
                    ticket, sender, persisted, cancellationToken);
            }
        }
        catch (Exception ex) when (
            ex is InvalidOperationException or System.Data.Common.DbException)
        {
            // The message IS persisted and the sender ACKed; a
            // delivery failure must not fail the upload (same
            // semantics as text messaging: offline members recover
            // via history).
            _logger.LogError(ex,
                "Attachment message {MessageId} persisted but delivery failed.",
                persisted.Id);
        }
    }

    /// <summary>
    /// Compensation path (task §13.7): the promoted file is deleted
    /// (THIS upload's file only — never a file referenced by an
    /// existing metadata row) and the client gets the generic
    /// rejected status byte.
    /// </summary>
    private async Task CompensateAsync(
        Stream stream,
        FileTransferTicket ticket,
        StoredAttachment stored,
        string reason,
        Exception? exception,
        CancellationToken cancellationToken)
    {
        if (exception is not null)
        {
            _logger.LogError(exception,
                "Attachment upload for {Username} failed after promotion ({Reason}); compensating storage file {StorageName}.",
                ticket.Username, reason, stored.StorageName);
        }
        else
        {
            _logger.LogInformation(
                "Attachment upload for {Username} denied after promotion ({Reason}); compensating storage file {StorageName}.",
                ticket.Username, reason, stored.StorageName);
        }

        try
        {
            await _storage.DeleteIfExistsAsync(
                stored.StorageName, CancellationToken.None);
        }
        catch (Exception cleanupEx)
        {
            // Startup reconciliation (M6-T2d-2) sweeps promoted files
            // without metadata rows, so a failed compensation is
            // eventually cleaned — never crash the connection here.
            _logger.LogWarning(cleanupEx,
                "Compensation delete failed for {StorageName}; startup reconciliation will sweep it.",
                stored.StorageName);
        }

        await WriteStatusAsync(stream, rejected: true, cancellationToken);
    }

    /// <summary>
    /// Username privacy (P0): resolves the sender's display name from
    /// the user profile (empty when the profile is absent or the
    /// repository is unavailable — the client falls back to a neutral
    /// label; delivery is never blocked by this lookup).
    /// </summary>
    private async Task<string> ResolveDisplayNameAsync(
        long senderId,
        CancellationToken cancellationToken)
    {
        if (_profiles is null)
            return "";

        try
        {
            return (await _profiles.GetByUserIdAsync(
                senderId, cancellationToken))?.DisplayName ?? "";
        }
        catch (Exception ex) when (
            ex is InvalidOperationException or IOException)
        {
            _logger.LogWarning(ex,
                "Could not resolve display name for sender account {SenderId}.",
                senderId);
            return "";
        }
    }

    /// <summary>
    /// Resolves whether the claims' conversation is a GROUP (as
    /// opposed to PRIVATE). Unlocked read is safe: the conversation
    /// type is immutable; the live/deleted and membership checks run
    /// again inside the persist transaction.
    /// </summary>
    private async Task<bool> IsGroupConversationAsync(
        long conversationId,
        CancellationToken cancellationToken)
    {
        if (_conversations is null)
            return false;

        // A live PRIVATE row resolves; anything else (GROUP, deleted,
        // missing) is treated as GROUP so the persist transaction's
        // FOR SHARE + type filter makes the final decision fail-closed.
        var privateConversation = await _conversations.FindPrivateByIdAsync(
            conversationId, cancellationToken);

        return privateConversation is null;
    }

    /// <summary>
    /// PRIVATE delivery: push "private.received" to the online
    /// recipient (the other active participant), mirroring
    /// PrivateMessageHandler. The attachment message's text content
    /// is its original filename.
    /// </summary>
    private async Task DeliverPrivateUploadAsync(
        FileTransferTicket ticket,
        AccountRecord sender,
        SavedAttachmentMessage persisted,
        CancellationToken cancellationToken)
    {
        if (_conversations is null || _sessions is null)
            return;

        string? recipientUsername =
            await _conversations.GetOtherMemberUsernameAsync(
                persisted.ConversationId, sender.Id, cancellationToken);

        if (string.IsNullOrWhiteSpace(recipientUsername))
            return;

        var recipientSession = _sessions.Get(recipientUsername);

        if (recipientSession is null)
            return;

        // Username privacy (P0): resolve the sender's display name for
        // the push event (empty when unavailable — the client falls
        // back to a neutral label; delivery is never blocked).
        string senderDisplayName = await ResolveDisplayNameAsync(
            sender.Id, cancellationToken);

        recipientSession.TrySend(ChatMessageExtensions.Create(
            MessageTypes.PrivateReceived,
            string.Empty,
            new Contracts.PrivateReceivedEvent(
                persisted.Id,
                persisted.ConversationId,
                sender.Id,
                ticket.Username,
                persisted.FileName,
                persisted.CreatedAt,
                "ATTACHMENT",
                senderDisplayName)));

        _logger.LogInformation(
            "Attachment message {MessageId} pushed to {Recipient}.",
            persisted.Id, recipientUsername);
    }

    /// <summary>
    /// GROUP delivery: push "groups.received" to each ONLINE ACTIVE
    /// member except the sender, with the member-list read and the
    /// enqueues INSIDE the per-group delivery gate (O5). TrySend only
    /// enqueues into a bounded channel — no socket I/O under the gate
    /// (lock ordering: DB lock → gate → outbound channel).
    /// </summary>
    private async Task DeliverGroupUploadAsync(
        FileTransferTicket ticket,
        AccountRecord sender,
        SavedAttachmentMessage persisted,
        CancellationToken cancellationToken)
    {
        if (_groups is null || _delivery is null || _sessions is null)
            return;

        // Resolve the group name for the push event (unlocked read —
        // names are immutable in P0). A null result means the group
        // was soft-deleted between the ACK and delivery; skip the push.
        CreatedGroup? group = await _groups.FindGroupByIdAsync(
            persisted.ConversationId, cancellationToken);

        if (group is null)
        {
            _logger.LogInformation(
                "Attachment message {MessageId} persisted but conversation {ConversationId} was deleted before delivery — no push.",
                persisted.Id, persisted.ConversationId);
            return;
        }

        await _delivery.WithDeliveryGateAsync(
            persisted.ConversationId,
            async () =>
            {
                IReadOnlyList<string> memberUsernames =
                    await _groups.GetActiveMemberUsernamesAsync(
                        persisted.ConversationId, cancellationToken);

                var push = ChatMessageExtensions.Create(
                    MessageTypes.GroupsReceived,
                    string.Empty,
                    new Contracts.GroupReceivedEvent(
                        persisted.Id,
                        persisted.ConversationId,
                        group.Name,
                        sender.Id,
                        ticket.Username,
                        persisted.FileName,
                        persisted.CreatedAt,
                        "ATTACHMENT",
                        await ResolveDisplayNameAsync(
                            sender.Id, cancellationToken)));

                int count = 0;

                foreach (string username in memberUsernames)
                {
                    // Skip the sender: the upload ACK already
                    // updates their UI.
                    if (string.Equals(
                            username, ticket.Username,
                            StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    IChatSession? memberSession = _sessions.Get(username);

                    if (memberSession is not null &&
                        memberSession.TrySend(push))
                    {
                        count++;
                    }
                }

                return count;
            },
            cancellationToken);
    }

    private async Task HandleDownloadAsync(
        Stream stream,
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
