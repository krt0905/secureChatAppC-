namespace Chat.Server.Core.Profiles;

/// <summary>
/// Public view of a user profile (M3-T3, SRS USER-01/USER-02).
/// Username is immutable and lives on the account; display name is
/// editable by the owner only. Avatar is reference-only for now
/// (upload is a later task); bio is stored but not yet editable (P1).
/// </summary>
public sealed record UserProfileRecord(
    long UserId,
    string Username,
    string DisplayName,
    string? AvatarPath,
    string? Bio);

/// <summary>
/// Server-side privacy/account settings row (SDD §2 user_settings).
/// Theme, window geometry and notification sound are client-local
/// preferences and intentionally absent (hybrid settings architecture).
/// </summary>
public sealed record UserSettingsRecord(
    long UserId,
    bool NotificationsEnabled,
    bool ShowOnlineStatus,
    bool ShowReadReceipts,
    string FriendRequestVisibility);

/// <summary>
/// Profile persistence contract (M3-T3). Implemented by
/// <c>EfUserProfileRepository</c> (Chat.Server.Infrastructure).
/// </summary>
public interface IUserProfileRepository
{
    /// <summary>
    /// Returns the profile for the given account id, or null when the
    /// account (or its profile row) does not exist.
    /// </summary>
    Task<UserProfileRecord?> GetByUserIdAsync(
        long userId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the profile for the given (normalized) username, or null
    /// when the account does not exist.
    /// </summary>
    Task<UserProfileRecord?> GetByUsernameAsync(
        string username,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Updates the display name of the given account. Returns false
    /// when the account or its profile row does not exist.
    /// </summary>
    Task<bool> UpdateDisplayNameAsync(
        long userId,
        string displayName,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Replaces the avatar reference of the given account with the
    /// server-side storage id of the NEWLY stored file (M3-T4). The
    /// caller invokes this only AFTER the file was successfully
    /// stored, so a failed upload can never leave an invalid avatar
    /// reference. Returns the previous storage id (so the caller can
    /// delete the old file after the swap) or null when there was no
    /// previous avatar; returns null-with-false semantics via the
    /// boolean when the account or profile row does not exist.
    /// </summary>
    Task<(bool Success, string? PreviousStorageName)> UpdateAvatarPathAsync(
        long userId,
        string storageName,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Searches for users whose username or display name partially
    /// matches the query, case-insensitively (M4-T1, P0 USER-04).
    /// Returns at most <paramref name="maxResults"/> profiles in
    /// deterministic order (username ascending, ordinal), excluding
    /// the given requesting account. Only public data is returned.
    /// </summary>
    Task<IReadOnlyList<UserProfileRecord>> SearchAsync(
        string query,
        string excludeNormalizedUsername,
        int maxResults,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the server-side privacy/account settings row for the
    /// given account id (M4-T2), or null when the account (or its
    /// settings row) does not exist. Callers treat a null result as
    /// the column default (friend_request_visibility = EVERYONE).
    /// </summary>
    Task<UserSettingsRecord?> GetSettingsAsync(
        long userId,
        CancellationToken cancellationToken = default);
}
