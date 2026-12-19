using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using Chat.Protocol;
using Chat.Server.Core.Auth;
using Chat.Server.Core.Friends;
using Chat.Server.Core.Profiles;
using Microsoft.Extensions.Logging;

namespace Chat.Server.Handlers;

/// <summary>
/// Handles "users.get_profile" and "users.update_profile" (M3-T3,
/// SRS USER-01/USER-02, SDD §5 UserProfileService).
///
/// Authorization model (SRS §3.13: only the account owner edits):
/// - get_profile: any authenticated user may view any profile, but the
///   BIOLOGY section (birth date, gender, address, phone) is
///   friends-only: it is returned ONLY to the owner, or to an ACCEPTED
///   friend while the owner's share_bio_with_friends flag is on.
///   Strangers, pending requests and former friends receive the public
///   fields only — biology is nulled out BEFORE serialization, and the
///   sharing flag itself is never sent to non-owners. The check
///   re-runs on every fetch (no caching). The requested username is
///   normalized the same way as login, so an unknown username and a
///   missing profile produce the identical "not_found" response (no
///   account enumeration).
/// - update_profile: the display name AND biology of the CALLER's own
///   profile can be changed; there is no way to address another
///   user's profile, so cross-user edits are impossible by
///   construction (the target id always resolves from the
///   authenticated identity, never from the payload).
/// - unauthenticated connections receive "unauthorized" before any
///   data access.
///
/// Validation: display name must be 1-100 characters after trimming
/// (column is varchar(100)); it may contain any non-control
/// characters, unlike usernames. Biology fields are all optional:
/// birth date uses the exact dd/MM/yyyy form and must not be in the
/// future; gender/address/phone are bounded, control-char-free text
/// (phone keeps leading '0'/'+'); an empty string clears a field,
/// null leaves it unchanged.
/// </summary>
public class UserProfileMessageHandler : MessageHandlerBase
{
    public const int MaxDisplayNameLength = 100;
    public const int MaxGenderLength = 32;
    public const int MaxAddressLength = 200;
    public const int MaxPhoneNumberLength = 32;

    /// <summary>Exact wire/storage format for birth dates.</summary>
    public const string BirthDateFormat = "dd/MM/yyyy";

    private readonly IUserProfileRepository _profiles;
    private readonly IFriendRepository _friends;
    private readonly IAccountRepository _accounts;

    public override string MessageType => MessageTypes.UsersGetProfile;

    public UserProfileMessageHandler(
        IUserProfileRepository profiles,
        IFriendRepository friends,
        IAccountRepository accounts,
        ILogger<UserProfileMessageHandler> logger)
        : base(logger)
    {
        _profiles = profiles;
        _friends = friends;
        _accounts = accounts;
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

        // Biology visibility (friends-only): the owner always sees the
        // full section; everyone else only when they share an ACCEPTED
        // friendship AND the owner's sharing flag is currently on. The
        // flag itself is returned to the owner only. The check runs on
        // EVERY fetch — a viewer who was authorized earlier is not
        // trusted afterwards (friend removed / sharing turned off).
        bool isOwner = string.Equals(
            profile.Username,
            context.AuthenticatedUsername,
            StringComparison.OrdinalIgnoreCase);

        string? birthDate = null;
        string? gender = null;
        string? address = null;
        string? phoneNumber = null;
        bool? shareBioWithFriends = null;

        if (isOwner)
        {
            birthDate = profile.BirthDate?.ToString(
                BirthDateFormat, CultureInfo.InvariantCulture);
            gender = profile.Gender;
            address = profile.Address;
            phoneNumber = profile.PhoneNumber;
            shareBioWithFriends = profile.ShareBioWithFriends;
        }
        else
        {
            var caller = await FindAccountSafeAsync(
                context.AuthenticatedUsername!, context, message.RequestId);

            if (caller is null)
            {
                // The authenticated identity has no account row; fail
                // closed rather than leaking any profile data.
                SendProfileResult(
                    context, message.RequestId,
                    false, "unauthorized",
                    "Authentication required.");
                return;
            }

            bool isFriend = await AreFriendsSafeAsync(
                caller.Id, profile.UserId, context, message.RequestId);

            if (isFriend && profile.ShareBioWithFriends)
            {
                birthDate = profile.BirthDate?.ToString(
                    BirthDateFormat, CultureInfo.InvariantCulture);
                gender = profile.Gender;
                address = profile.Address;
                phoneNumber = profile.PhoneNumber;
                // shareBioWithFriends stays null: the flag is private
                // to the owner.
            }
        }

        SendProfileResult(
            context, message.RequestId,
            true, "ok", "Profile loaded.",
            profile.Username, profile.DisplayName,
            profile.AvatarPath, profile.Bio,
            birthDate, gender, address, phoneNumber,
            shareBioWithFriends);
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

        // Biology validation runs BEFORE any write so a bad field
        // rejects the whole request (no partial saves).
        DateOnly? birthDate = null;
        string? gender = null;
        string? address = null;
        string? phoneNumber = null;

        bool biologyTouched =
            request.BirthDate is not null ||
            request.Gender is not null ||
            request.Address is not null ||
            request.PhoneNumber is not null ||
            request.ShareBioWithFriends is not null;

        if (request.BirthDate is not null)
        {
            string raw = request.BirthDate.Trim();

            if (raw.Length == 0)
            {
                birthDate = null; // explicit clear
            }
            else if (!DateOnly.TryParseExact(
                         raw, BirthDateFormat,
                         CultureInfo.InvariantCulture,
                         DateTimeStyles.None,
                         out var parsed))
            {
                SendProfileResult(
                    context, message.RequestId,
                    false, "invalid_birth_date",
                    $"Birth date must use the {BirthDateFormat} format.");
                return;
            }
            else if (parsed > DateOnly.FromDateTime(DateTime.UtcNow))
            {
                SendProfileResult(
                    context, message.RequestId,
                    false, "invalid_birth_date",
                    "Birth date cannot be in the future.");
                return;
            }
            else
            {
                birthDate = parsed;
            }
        }

        if (request.Gender is not null)
        {
            gender = request.Gender.Trim();

            if (gender.Length > MaxGenderLength || gender.Any(char.IsControl))
            {
                SendProfileResult(
                    context, message.RequestId,
                    false, "invalid_gender",
                    $"Gender must contain at most {MaxGenderLength} characters.");
                return;
            }

            if (gender.Length == 0)
                gender = null; // explicit clear
        }

        if (request.Address is not null)
        {
            address = request.Address.Trim();

            if (address.Length > MaxAddressLength || address.Any(char.IsControl))
            {
                SendProfileResult(
                    context, message.RequestId,
                    false, "invalid_address",
                    $"Address must contain at most {MaxAddressLength} characters.");
                return;
            }

            if (address.Length == 0)
                address = null; // explicit clear
        }

        if (request.PhoneNumber is not null)
        {
            phoneNumber = request.PhoneNumber.Trim();

            // Leading '0'/'+' are preserved; only digits and common
            // phone separators are accepted.
            if (phoneNumber.Length > MaxPhoneNumberLength ||
                phoneNumber.Any(c =>
                    char.IsControl(c) ||
                    !(char.IsDigit(c) || c is '+' or '-' or '(' or ')' or ' ')))
            {
                SendProfileResult(
                    context, message.RequestId,
                    false, "invalid_phone",
                    $"Phone number must contain at most {MaxPhoneNumberLength} digits and separators (+ - ( ) space).");
                return;
            }

            if (phoneNumber.Length == 0)
                phoneNumber = null; // explicit clear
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

            if (updated && biologyTouched)
            {
                // Null biology fields mean "unchanged": fall back to the
                // currently stored values before the full-row replace.
                updated = await _profiles.UpdateBiologyAsync(
                    own.UserId,
                    request.BirthDate is not null
                        ? birthDate
                        : own.BirthDate,
                    request.Gender is not null ? gender : own.Gender,
                    request.Address is not null ? address : own.Address,
                    request.PhoneNumber is not null
                        ? phoneNumber
                        : own.PhoneNumber,
                    request.ShareBioWithFriends
                        ?? own.ShareBioWithFriends,
                    context.CancellationToken);
            }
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
            "User {Username} updated profile (display name{Biology}).",
            context.AuthenticatedUsername,
            biologyTouched ? " + biology" : "");

        // Re-read so the response reflects the authoritative stored
        // state (owner always receives the full biology section back).
        UserProfileRecord? fresh = await _profiles.GetByUsernameAsync(
            context.AuthenticatedUsername!, context.CancellationToken);

        fresh ??= own with { DisplayName = displayName };

        SendProfileResult(
            context, message.RequestId,
            true, "updated", "Profile updated.",
            fresh.Username, fresh.DisplayName,
            fresh.AvatarPath, fresh.Bio,
            fresh.BirthDate?.ToString(BirthDateFormat, CultureInfo.InvariantCulture),
            fresh.Gender, fresh.Address, fresh.PhoneNumber,
            fresh.ShareBioWithFriends);
    }

    private async Task<AccountRecord?> FindAccountSafeAsync(
        string username,
        IMessageContext context,
        string requestId)
    {
        try
        {
            return await _accounts.FindByUsernameAsync(
                username, context.CancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbException)
        {
            Logger.LogError(ex,
                "Profile account lookup failed for {Username}.", username);

            SendProfileResult(
                context, requestId,
                false, "unavailable",
                "Could not load the profile. Please try again.");
            return null;
        }
    }

    private async Task<bool> AreFriendsSafeAsync(
        long callerId,
        long targetId,
        IMessageContext context,
        string requestId)
    {
        try
        {
            return await _friends.AreFriendsAsync(
                callerId, targetId, context.CancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbException)
        {
            Logger.LogError(ex,
                "Profile friendship check failed between {CallerId} and {TargetId}.",
                callerId, targetId);

            // Fail closed: on a lookup error the biology section is
            // simply omitted (the public fields are still returned).
            return false;
        }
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
        string? bio = null,
        string? birthDate = null,
        string? gender = null,
        string? address = null,
        string? phoneNumber = null,
        bool? shareBioWithFriends = null)
    {
        context.TrySend(ChatMessageExtensions.Create(
            MessageTypes.UsersProfileResult,
            requestId,
            new Contracts.UsersProfileResult(
                success, errorCode, messageText,
                username, displayName, avatarPath, bio,
                birthDate, gender, address, phoneNumber,
                shareBioWithFriends)));
    }
}
