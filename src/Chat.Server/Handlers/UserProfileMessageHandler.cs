using System.Data.Common;
using System.Text.Json;
using Chat.Protocol;
using Chat.Server.Core.Profiles;
using Microsoft.Extensions.Logging;

namespace Chat.Server.Handlers;

/// <summary>
/// Handles "users.get_profile" and "users.update_profile" (M3-T3,
/// SRS USER-01/USER-02, SDD §5 UserProfileService).
///
/// Authorization model (SRS §3.13: only the account owner edits):
/// - get_profile: any authenticated user may view any profile; the
///   requested username is normalized the same way as login, so an
///   unknown username and a missing profile produce the identical
///   "not_found" response (no account enumeration).
/// - update_profile: the display name of the CALLER's own profile can
///   be changed; there is no way to address another user's profile,
///   so cross-user edits are impossible by construction.
/// - unauthenticated connections receive "unauthorized" before any
///   data access.
///
/// Validation: display name must be 1-100 characters after trimming
/// (column is varchar(100)); it may contain any non-control
/// characters, unlike usernames.
/// </summary>
public class UserProfileMessageHandler : MessageHandlerBase
{
    public const int MaxDisplayNameLength = 100;

    private readonly IUserProfileRepository _profiles;

    public override string MessageType => MessageTypes.UsersGetProfile;

    public UserProfileMessageHandler(
        IUserProfileRepository profiles,
        ILogger<UserProfileMessageHandler> logger)
        : base(logger)
    {
        _profiles = profiles;
    }

    public override async Task HandleAsync(
        IMessageContext context,
        ChatMessage message)
    {
        // Server-side authorization: profile data requires an
        // authenticated connection.
        if (!context.IsAuthenticated ||
            string.IsNullOrEmpty(context.AuthenticatedUsername))
        {
            SendProfileResult(
                context, message.RequestId,
                false, "unauthorized",
                "Authentication required.");
            return;
        }

        if (message.Type == MessageTypes.UsersUpdateProfile)
        {
            await HandleUpdateAsync(context, message);
            return;
        }

        await HandleGetAsync(context, message);
    }

    private async Task HandleGetAsync(
        IMessageContext context,
        ChatMessage message)
    {
        // Payload is optional: an empty object means "my profile".
        // Deserialized through the contract (case-insensitive) so the
        // camelCase wire property binds to the DTO.
        string? requestedUsername = null;

        if (message.Payload.ValueKind == JsonValueKind.Object &&
            message.TryGetPayload<Contracts.UsersGetProfile>(
                out var getProfile))
        {
            requestedUsername = getProfile.Username;
        }

        // Own profile resolves through the authenticated identity, never
        // through a client-supplied name.
        string effectiveUsername = string.IsNullOrWhiteSpace(requestedUsername)
            ? context.AuthenticatedUsername!
            : requestedUsername.Trim();

        UserProfileRecord? profile;

        try
        {
            profile = await _profiles.GetByUsernameAsync(
                effectiveUsername, context.CancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbException)
        {
            Logger.LogError(ex,
                "Loading profile failed for {Username}.", effectiveUsername);

            SendProfileResult(
                context, message.RequestId,
                false, "unavailable",
                "Could not load the profile. Please try again.");
            return;
        }

        if (profile is null)
        {
            // Identical response for unknown users and users without a
            // profile row: no account enumeration.
            SendProfileResult(
                context, message.RequestId,
                false, "not_found",
                "Profile not found.");
            return;
        }

        SendProfileResult(
            context, message.RequestId,
            true, "ok", "Profile loaded.",
            profile.Username, profile.DisplayName,
            profile.AvatarPath, profile.Bio);
    }

    private async Task HandleUpdateAsync(
        IMessageContext context,
        ChatMessage message)
    {
        if (!TryGetPayload<Contracts.UsersUpdateProfile>(
                message, out var request,
                nameof(Contracts.UsersUpdateProfile.DisplayName)) ||
            request!.DisplayName is null)
        {
            SendProfileResult(
                context, message.RequestId,
                false, "invalid_request",
                "Display name is required.");
            return;
        }

        string displayName = request.DisplayName.Trim();

        if (displayName.Length is < 1 or > MaxDisplayNameLength ||
            displayName.Any(char.IsControl))
        {
            SendProfileResult(
                context, message.RequestId,
                false, "invalid_display_name",
                $"Display name must contain 1 to {MaxDisplayNameLength} characters.");
            return;
        }

        // The caller can only ever update their own profile: the target
        // id comes from the authenticated identity, not the payload.
        UserProfileRecord? own =
            await _profiles.GetByUsernameAsync(
                context.AuthenticatedUsername!, context.CancellationToken);

        if (own is null)
        {
            SendProfileResult(
                context, message.RequestId,
                false, "not_found",
                "Profile not found.");
            return;
        }

        bool updated;

        try
        {
            updated = await _profiles.UpdateDisplayNameAsync(
                own.UserId, displayName, context.CancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbException)
        {
            Logger.LogError(ex,
                "Updating profile failed for {Username}.",
                context.AuthenticatedUsername);

            SendProfileResult(
                context, message.RequestId,
                false, "unavailable",
                "Could not update the profile. Please try again.");
            return;
        }

        if (!updated)
        {
            SendProfileResult(
                context, message.RequestId,
                false, "not_found",
                "Profile not found.");
            return;
        }

        Logger.LogInformation(
            "User {Username} updated display name to {DisplayName}.",
            context.AuthenticatedUsername, displayName);

        SendProfileResult(
            context, message.RequestId,
            true, "updated", "Display name updated.",
            own.Username, displayName,
            own.AvatarPath, own.Bio);
    }

    private void SendProfileResult(
        IMessageContext context,
        string requestId,
        bool success,
        string errorCode,
        string messageText,
        string? username = null,
        string? displayName = null,
        string? avatarPath = null,
        string? bio = null)
    {
        context.TrySend(ChatMessageExtensions.Create(
            MessageTypes.UsersProfileResult,
            requestId,
            new Contracts.UsersProfileResult(
                success, errorCode, messageText,
                username, displayName, avatarPath, bio)));
    }
}
