using System.Text.Json;
using Chat.Protocol;
using Chat.Server.Core.Files;
using Chat.Server.Core.Profiles;
using Microsoft.Extensions.Logging;

namespace Chat.Server.Handlers;

/// <summary>
/// Handles "users.avatar_download_token" (M3-T4, P0 USER-03).
///
/// Server-side authorization (requirement 11): any authenticated user
/// may download any existing avatar (public profile data, same rule as
/// users.get_profile), but the requested username is normalized the
/// same way as login and an unknown user or a user without an avatar
/// produces the identical "not_found" response — no account
/// enumeration. The token is single-use and consumed by the file
/// connection; it grants access to exactly one download.
/// </summary>
public class AvatarDownloadTokenMessageHandler : MessageHandlerBase
{
    private readonly IFileTransferTokenService _tokens;
    private readonly IUserProfileRepository _profiles;
    private readonly string _transferHost;
    private readonly int _transferPort;

    public override string MessageType =>
        MessageTypes.UsersAvatarDownloadToken;

    public AvatarDownloadTokenMessageHandler(
        IFileTransferTokenService tokens,
        IUserProfileRepository profiles,
        ILogger<AvatarDownloadTokenMessageHandler> logger,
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

        // Optional payload: absent/empty username means "my avatar".
        string? requestedUsername = null;

        if (message.Payload.ValueKind == JsonValueKind.Object &&
            message.TryGetPayload<Contracts.UsersAvatarDownloadToken>(
                out var request))
        {
            requestedUsername = request.Username;
        }

        string effectiveUsername =
            string.IsNullOrWhiteSpace(requestedUsername)
                ? context.AuthenticatedUsername!
                : requestedUsername.Trim();

        UserProfileRecord? profile;

        try
        {
            profile = await _profiles.GetByUsernameAsync(
                effectiveUsername, context.CancellationToken);
        }
        catch (Exception ex) when (
            ex is InvalidOperationException or System.Data.Common.DbException)
        {
            Logger.LogError(ex,
                "Avatar download token request failed for {Username}.",
                effectiveUsername);

            SendTokenResult(context, message.RequestId,
                false, "unavailable",
                "Could not prepare the download. Please try again.");
            return;
        }

        // Identical response for unknown users, users without a
        // profile row and users without an avatar: no enumeration.
        if (profile is null || profile.AvatarPath is null)
        {
            SendTokenResult(context, message.RequestId,
                false, "not_found", "Avatar not found.");
            return;
        }

        FileTransferTicket ticket = _tokens.Issue(
            profile.Username,
            FileTransferTokenService.KindDownload);

        SendTokenResult(context, message.RequestId,
            true, "ok", "Download token issued.",
            ticket.Token, _transferHost, _transferPort,
            profile.AvatarPath, null, null);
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
