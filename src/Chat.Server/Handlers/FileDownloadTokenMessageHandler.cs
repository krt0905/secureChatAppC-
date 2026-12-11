using Chat.Protocol;
using Chat.Server.Core.Files;
using Microsoft.Extensions.Logging;
using System.Text.Json;

namespace Chat.Server.Handlers;

/// <summary>
/// Handles "file.download_token" (M6-T2d-1, P0 MEDIA-03/04).
///
/// This envelope travels on the MAIN authenticated chat connection and
/// returns a single-use, 60-second, CLAIM-BOUND transfer token for the
/// dedicated file-transfer TLS connection. Identity is proven via the
/// session (never via a payload field).
///
/// Authorization point 1 of 2 (task §3): the message + conversation
/// check runs HERE, before the token is issued, via
/// <see cref="IAttachmentAuthorizationService.AuthorizeDownloadAsync"/>.
/// The same service re-checks at transfer start (authorization point
/// 2), so a membership/block/soft-delete change between issuance and
/// redemption is always observed.
///
/// Claim binding: the token embeds the message id, the conversation
/// scope, the server-resolved storage name and the attachment
/// metadata. The client never supplies a storage name — the storage
/// reference is resolved server-side from the message row.
///
/// SECURITY: the response NEVER contains the storage name or any other
/// internal claim.
/// </summary>
public class FileDownloadTokenMessageHandler : MessageHandlerBase
{
    private readonly IFileTransferTokenService _tokens;
    private readonly IAttachmentAuthorizationService _authorization;
    private readonly FileTransferEndpointOptions _endpoint;

    public override string MessageType =>
        MessageTypes.FileDownloadToken;

    public FileDownloadTokenMessageHandler(
        IFileTransferTokenService tokens,
        IAttachmentAuthorizationService authorization,
        ILogger<FileDownloadTokenMessageHandler> logger,
        FileTransferEndpointOptions endpointOptions)
        : base(logger)
    {
        _tokens = tokens;
        _authorization = authorization;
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

        Contracts.FileDownloadTokenRequest? request;

        try
        {
            request = message.GetPayload<Contracts.FileDownloadTokenRequest>();
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            request = null;
        }

        if (request is null || request.MessageId <= 0)
        {
            SendTokenResult(context, message.RequestId,
                false, Contracts.FileTokenStatus.InvalidRequest,
                "Malformed download token request.");
            return;
        }

        // AUTHORIZATION POINT 1 (task §3): message + conversation-level
        // check BEFORE the token is issued. Fresh server state on every
        // call. The storage name stays server-side.
        (AttachmentAuthorizationStatus Status, string? StorageName) check;

        try
        {
            check = await _authorization.AuthorizeDownloadAsync(
                context.AuthenticatedUsername!,
                request.MessageId,
                context.CancellationToken);
        }
        catch (Exception ex) when (
            ex is InvalidOperationException or System.Data.Common.DbException)
        {
            Logger.LogError(ex,
                "Attachment download authorization failed for {Username} for message {MessageId}.",
                context.AuthenticatedUsername, request.MessageId);

            SendTokenResult(context, message.RequestId,
                false, Contracts.FileTokenStatus.Unavailable,
                "Could not prepare the download. Please try again.");
            return;
        }

        if (check.Status != AttachmentAuthorizationStatus.Allowed ||
            check.StorageName is null)
        {
            Logger.LogInformation(
                "Attachment download token denied for {Username} for message {MessageId}: {Status}.",
                context.AuthenticatedUsername, request.MessageId, check.Status);

            SendTokenResult(context, message.RequestId,
                false, FileUploadTokenMessageHandler.MapStatus(check.Status),
                "Download not allowed.");
            return;
        }

        // Issue the CLAIM-BOUND ticket. The claims are frozen here —
        // the binary phase cannot address any other message or file.
        // The storage name is embedded in the claims (server-side only;
        // it is never echoed to the client). The download recheck at
        // transfer start re-resolves the scope from the message id, so
        // the conversation/filename/size fields are informational here.
        FileTransferTicket ticket = _tokens.IssueAttachment(
            context.AuthenticatedUsername!,
            FileTransferTokenService.KindAttachmentDownload,
            AttachmentTransferClaims.ForDownload(
                conversationId: 0,
                messageId: request.MessageId,
                originalFileName: string.Empty,
                contentType: string.Empty,
                sizeBytes: 0,
                storageName: check.StorageName));

        Logger.LogInformation(
            "Issued attachment download token for {Username} for message {MessageId}.",
            context.AuthenticatedUsername, request.MessageId);

        SendTokenResult(context, message.RequestId,
            true, Contracts.FileTokenStatus.Ok, "Download token issued.",
            ticket.Token, _endpoint.AdvertisedHost, _endpoint.Port);
    }

    private void SendTokenResult(
        IMessageContext context,
        string requestId,
        bool success,
        string errorCode,
        string messageText,
        string? transferToken = null,
        string? host = null,
        int? port = null)
    {
        context.TrySend(ChatMessageExtensions.Create(
            MessageTypes.FileTokenResult,
            requestId,
            new Contracts.FileTokenResult(
                success, errorCode, messageText,
                transferToken, host, port,
                null, null, null, Guid.Empty)));
    }
}
