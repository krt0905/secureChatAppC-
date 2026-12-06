using Chat.Protocol;
using Chat.Server.Core.Files;
using Chat.Server.Core.Profiles;
using Microsoft.Extensions.Logging;

namespace Chat.Server.Handlers;

/// <summary>
/// Handles "users.avatar_upload_token" (M3-T4, P0 USER-03).
///
/// This envelope travels on the MAIN authenticated chat connection and
/// returns a single-use, 60-second transfer token for the dedicated
/// file-transfer TLS connection. The token is the handoff between the
/// two connections: identity is proven here via the session (never via
/// a payload field), so the file connection never sees credentials.
///
/// Authorization model mirrors UserProfileMessageHandler: the target is
/// ALWAYS the caller's own profile — there is no way to address
/// another user's avatar, so unauthorized modification is impossible
/// by construction. Unauthenticated connections receive "unauthorized".
/// </summary>
public class AvatarUploadTokenMessageHandler : MessageHandlerBase
{
    private readonly IFileTransferTokenService _tokens;
    private readonly IUserProfileRepository _profiles;
    private readonly string _transferHost;
    private readonly int _transferPort;

    public override string MessageType =>
        MessageTypes.UsersAvatarUploadToken;

    public AvatarUploadTokenMessageHandler(
        IFileTransferTokenService tokens,
        IUserProfileRepository profiles,
        ILogger<AvatarUploadTokenMessageHandler> logger,
        string transferHost = "127.0.0.1",
        int transferPort = 5001)
        : base(logger)
    {
        _tokens = tokens;
        _profiles = profiles;
        _transferHost = transferHost;
        _transferPort = transferPort;
    }

    public override async Task HandleAsync(
        IMessageContext context,
        ChatMessage message)
    {
        if (!context.IsAuthenticated ||
            string.IsNullOrEmpty(context.AuthenticatedUsername))
        {
            SendTokenResult(context, message.RequestId,
                false, "unauthorized", "Authentication required.");
            return;
        }

        // The upload target is the caller's own profile; verify the
        // profile row exists before issuing a token.
        UserProfileRecord? own;

        try
        {
            own = await _profiles.GetByUsernameAsync(
                context.AuthenticatedUsername!, context.CancellationToken);
        }
        catch (Exception ex) when (
            ex is InvalidOperationException or System.Data.Common.DbException)
        {
            Logger.LogError(ex,
                "Avatar token request failed for {Username}.",
                context.AuthenticatedUsername);

            SendTokenResult(context, message.RequestId,
                false, "unavailable",
                "Could not prepare the upload. Please try again.");
            return;
        }

        if (own is null)
        {
            SendTokenResult(context, message.RequestId,
                false, "not_found", "Profile not found.");
            return;
        }

        FileTransferTicket ticket = _tokens.Issue(
            context.AuthenticatedUsername!,
            FileTransferTokenService.KindUpload);

        Logger.LogInformation(
            "Issued avatar upload token for {Username}.",
            context.AuthenticatedUsername);

        SendTokenResult(context, message.RequestId,
            true, "ok", "Upload token issued.",
            ticket.Token, _transferHost, _transferPort,
            own.AvatarPath, null, null);
    }

    private void SendTokenResult(
        IMessageContext context,
        string requestId,
        bool success,
        string errorCode,
        string messageText,
        string? transferToken = null,
        string? host = null,
        int? port = null,
        string? avatarPath = null,
        string? contentType = null,
        long? sizeBytes = null)
    {
        context.TrySend(ChatMessageExtensions.Create(
            MessageTypes.UsersAvatarTokenResult,
            requestId,
            new Contracts.UsersAvatarTokenResult(
                success, errorCode, messageText,
                transferToken, host, port,
                avatarPath, contentType, sizeBytes)));
    }
}
