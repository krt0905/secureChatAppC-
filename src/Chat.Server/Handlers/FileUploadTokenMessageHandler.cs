using Chat.Protocol;
using Chat.Server.Core.Auth;
using Chat.Server.Core.Files;
using Microsoft.Extensions.Logging;
using System.Text.Json;

namespace Chat.Server.Handlers;

/// <summary>
/// Handles "file.upload_token" (M6-T2d-1, P0 MEDIA-03/04).
///
/// This envelope travels on the MAIN authenticated chat connection and
/// returns a single-use, 60-second, CLAIM-BOUND transfer token for the
/// dedicated file-transfer TLS connection. Identity is proven via the
/// session (never via a payload field).
///
/// Authorization point 1 of 2 (task §3): the conversation-level check
/// runs HERE, before the token is issued, via
/// <see cref="IAttachmentAuthorizationService.AuthorizeUploadAsync"/>.
/// The same service re-checks at transfer start (authorization point
/// 2), so a membership/block/soft-delete change between issuance and
/// redemption is always observed.
///
/// Claim binding: the token embeds the conversation id, the client
/// idempotency operationId, the validated original filename and the
/// declared size. None of them can be changed after issuance; the
/// binary phase cannot address any other conversation or file.
///
/// Filename/type/size policy (D5/D6): the extension must be on the
/// approved allowlist and the declared size within
/// <see cref="AttachmentTypePolicy.MaxAttachmentBytes"/>. The filename
/// is metadata only — it never becomes a filesystem path.
/// </summary>
public class FileUploadTokenMessageHandler : MessageHandlerBase
{
    private readonly IFileTransferTokenService _tokens;
    private readonly IAttachmentAuthorizationService _authorization;
    private readonly IAccountRepository _accounts;
    private readonly FileTransferEndpointOptions _endpoint;

    public override string MessageType =>
        MessageTypes.FileUploadToken;

    public FileUploadTokenMessageHandler(
        IFileTransferTokenService tokens,
        IAttachmentAuthorizationService authorization,
        IAccountRepository accounts,
        ILogger<FileUploadTokenMessageHandler> logger,
        FileTransferEndpointOptions endpointOptions)
        : base(logger)
    {
        _tokens = tokens;
        _authorization = authorization;
        _accounts = accounts;
        _endpoint = endpointOptions;
    }

    public override async Task HandleAsync(
        IMessageContext context,
        ChatMessage message)
    {
        if (!context.IsAuthenticated ||
            string.IsNullOrEmpty(context.AuthenticatedUsername))
        {
            SendTokenResult(context, message.RequestId,
                false, Contracts.FileTokenStatus.Unauthorized,
                "Authentication required.");
            return;
        }

        Contracts.FileUploadTokenRequest? request;

        try
        {
            request = message.GetPayload<Contracts.FileUploadTokenRequest>();
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            request = null;
        }

        if (request is null ||
            request.ConversationId <= 0 ||
            string.IsNullOrWhiteSpace(request.OriginalFileName) ||
            request.DeclaredSizeBytes <= 0 ||
            request.OperationId == Guid.Empty)
        {
            SendTokenResult(context, message.RequestId,
                false, Contracts.FileTokenStatus.InvalidRequest,
                "Malformed upload token request.");
            return;
        }

        // Filename sanity: reject control characters and path
        // separators. The name is metadata only, but it must not be
        // able to smuggle path structure into logs or metadata rows.
        string fileName = request.OriginalFileName.Trim();

        if (fileName.IndexOfAny(
                ['/', '\\', '\0', '\n', '\r', '\t']) >= 0 ||
            fileName.Any(char.IsControl))
        {
            SendTokenResult(context, message.RequestId,
                false, Contracts.FileTokenStatus.InvalidFileName,
                "Invalid file name.");
            return;
        }

        // Type policy (D5): extension allowlist, enforced at issuance.
        string extension = AttachmentTypePolicy.GetExtension(fileName);

        if (!AttachmentTypePolicy.IsAllowed(extension))
        {
            SendTokenResult(context, message.RequestId,
                false, Contracts.FileTokenStatus.UnsupportedFileType,
                "File type not allowed.");
            return;
        }

        // Size policy (D6): 100 MiB cap, enforced at issuance.
        if (request.DeclaredSizeBytes > AttachmentTypePolicy.MaxAttachmentBytes)
        {
            SendTokenResult(context, message.RequestId,
                false, Contracts.FileTokenStatus.FileTooLarge,
                "File exceeds the maximum attachment size.");
            return;
        }

        // Resolve the caller's account id for logging/consistency; the
        // authorization service re-resolves from the username itself.
        try
        {
            _ = await _accounts.FindByUsernameAsync(
                context.AuthenticatedUsername!, context.CancellationToken);
        }
        catch (Exception ex) when (
            ex is InvalidOperationException or System.Data.Common.DbException)
        {
            Logger.LogError(ex,
                "Attachment upload token request failed for {Username}.",
                context.AuthenticatedUsername);

            SendTokenResult(context, message.RequestId,
                false, Contracts.FileTokenStatus.Unavailable,
                "Could not prepare the upload. Please try again.");
            return;
        }

        // AUTHORIZATION POINT 1 (task §3): conversation-level check
        // BEFORE the token is issued. Fresh server state on every call.
        AttachmentAuthorizationStatus status;

        try
        {
            status = await _authorization.AuthorizeUploadAsync(
                context.AuthenticatedUsername!,
                request.ConversationId,
                context.CancellationToken);
        }
        catch (Exception ex) when (
            ex is InvalidOperationException or System.Data.Common.DbException)
        {
            Logger.LogError(ex,
                "Attachment upload authorization failed for {Username} in conversation {ConversationId}.",
                context.AuthenticatedUsername, request.ConversationId);

            SendTokenResult(context, message.RequestId,
                false, Contracts.FileTokenStatus.Unavailable,
                "Could not prepare the upload. Please try again.");
            return;
        }

        if (status != AttachmentAuthorizationStatus.Allowed)
        {
            Logger.LogInformation(
                "Attachment upload token denied for {Username} in conversation {ConversationId}: {Status}.",
                context.AuthenticatedUsername, request.ConversationId, status);

            SendTokenResult(context, message.RequestId,
                false, MapStatus(status),
                "Upload not allowed.");
            return;
        }

        // Issue the CLAIM-BOUND ticket. The claims are frozen here —
        // the binary phase cannot change conversation, filename, size
        // or operationId.
        FileTransferTicket ticket = _tokens.IssueAttachment(
            context.AuthenticatedUsername!,
            FileTransferTokenService.KindAttachmentUpload,
            AttachmentTransferClaims.ForUpload(
                request.ConversationId,
                request.OperationId,
                fileName,
                AttachmentTypePolicy.NormalizeExtension(extension),
                request.DeclaredSizeBytes));

        Logger.LogInformation(
            "Issued attachment upload token for {Username} in conversation {ConversationId}.",
            context.AuthenticatedUsername, request.ConversationId);

        SendTokenResult(context, message.RequestId,
            true, Contracts.FileTokenStatus.Ok, "Upload token issued.",
            ticket.Token, _endpoint.AdvertisedHost, _endpoint.Port,
            null, null, request.ConversationId, request.OperationId);
    }

    internal static string MapStatus(AttachmentAuthorizationStatus status) =>
        status switch
        {
            AttachmentAuthorizationStatus.Allowed =>
                Contracts.FileTokenStatus.Ok,
            AttachmentAuthorizationStatus.Unauthorized =>
                Contracts.FileTokenStatus.Unauthorized,
            AttachmentAuthorizationStatus.ConversationNotFound =>
                Contracts.FileTokenStatus.ConversationNotFound,
            AttachmentAuthorizationStatus.NotMember =>
                Contracts.FileTokenStatus.NotMember,
            AttachmentAuthorizationStatus.AttachmentNotFound =>
                Contracts.FileTokenStatus.AttachmentNotFound,
            AttachmentAuthorizationStatus.Blocked =>
                Contracts.FileTokenStatus.Blocked,
            _ => Contracts.FileTokenStatus.Unavailable,
        };

    private void SendTokenResult(
        IMessageContext context,
        string requestId,
        bool success,
        string errorCode,
        string messageText,
        string? transferToken = null,
        string? host = null,
        int? port = null,
        string? contentType = null,
        long? sizeBytes = null,
        long? conversationId = null,
        Guid operationId = default)
    {
        context.TrySend(ChatMessageExtensions.Create(
            MessageTypes.FileTokenResult,
            requestId,
            new Contracts.FileTokenResult(
                success, errorCode, messageText,
                transferToken, host, port,
                contentType, sizeBytes, conversationId, operationId)));
    }
}
