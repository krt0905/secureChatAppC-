using Chat.Server.Core.Auth;
using Chat.Server.Core.Profiles;
using Microsoft.EntityFrameworkCore;

namespace Chat.Server.Infrastructure;

/// <summary>
/// EF Core implementation of <see cref="IUserProfileRepository"/> (M3-T3).
/// Reads/writes user_profiles joined with accounts for the immutable
/// username. Follows the same per-operation DbContext pattern as
/// <see cref="EfAccountRepository"/>.
/// </summary>
public sealed class EfUserProfileRepository : IUserProfileRepository
{
    private readonly IDbContextFactory<ChatDbContext> _contextFactory;

    public EfUserProfileRepository(
        IDbContextFactory<ChatDbContext> contextFactory)
    {
        _contextFactory = contextFactory;
    }

    public async Task<UserProfileRecord?> GetByUserIdAsync(
        long userId,
        CancellationToken cancellationToken = default)
    {
        await using var context =
            await _contextFactory.CreateDbContextAsync(cancellationToken);

        var row = await context.UserProfiles
            .AsNoTracking()
            .Where(p => p.UserId == userId)
            .Select(p => new
            {
                p.UserId,
                p.User.Username,
                p.DisplayName,
                p.AvatarPath,
                p.Bio,
                p.BirthDate,
                p.Gender,
                p.Address,
                p.PhoneNumber,
                p.ShareBioWithFriends
            })
            .SingleOrDefaultAsync(cancellationToken);

        return row is null
            ? null
            : new UserProfileRecord(
                row.UserId,
                row.Username,
                row.DisplayName,
                row.AvatarPath,
                row.Bio,
                row.BirthDate,
                row.Gender,
                row.Address,
                row.PhoneNumber,
                row.ShareBioWithFriends);
    }

    public async Task<UserProfileRecord?> GetByUsernameAsync(
        string username,
        CancellationToken cancellationToken = default)
    {
        string normalized = AccountNormalizer.NormalizeUsername(username);

        await using var context =
            await _contextFactory.CreateDbContextAsync(cancellationToken);

        var row = await context.UserProfiles
            .AsNoTracking()
            .Where(p => p.User.NormalizedUsername == normalized)
            .Select(p => new
            {
                p.UserId,
                p.User.Username,
                p.DisplayName,
                p.AvatarPath,
                p.Bio,
                p.BirthDate,
                p.Gender,
                p.Address,
                p.PhoneNumber,
                p.ShareBioWithFriends
            })
            .SingleOrDefaultAsync(cancellationToken);

        return row is null
            ? null
            : new UserProfileRecord(
                row.UserId,
                row.Username,
                row.DisplayName,
                row.AvatarPath,
                row.Bio,
                row.BirthDate,
                row.Gender,
                row.Address,
                row.PhoneNumber,
                row.ShareBioWithFriends);
    }

    public async Task<bool> UpdateDisplayNameAsync(
        long userId,
        string displayName,
        CancellationToken cancellationToken = default)
    {
        await using var context =
            await _contextFactory.CreateDbContextAsync(cancellationToken);

        var profile = await context.UserProfiles
            .SingleOrDefaultAsync(p => p.UserId == userId, cancellationToken);

        if (profile is null)
            return false;

        profile.DisplayName = displayName;
        profile.UpdatedAt = DateTimeOffset.UtcNow;

        try
        {
            await context.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            // Profile row deleted concurrently.
            return false;
        }
    }

    /// <summary>
    /// Biology section update (owner-only; the handler resolves the
    /// target id from the authenticated identity). Replaces the whole
    /// biology set in one write so partial saves can never leave a
    /// half-updated row. Null fields clear the stored value.
    /// </summary>
    public async Task<bool> UpdateBiologyAsync(
        long userId,
        DateOnly? birthDate,
        string? gender,
        string? address,
        string? phoneNumber,
        bool shareBioWithFriends,
        CancellationToken cancellationToken = default)
    {
        await using var context =
            await _contextFactory.CreateDbContextAsync(cancellationToken);

        var profile = await context.UserProfiles
            .SingleOrDefaultAsync(p => p.UserId == userId, cancellationToken);

        if (profile is null)
            return false;

        profile.BirthDate = birthDate;
        profile.Gender = gender;
        profile.Address = address;
        profile.PhoneNumber = phoneNumber;
        profile.ShareBioWithFriends = shareBioWithFriends;
        profile.UpdatedAt = DateTimeOffset.UtcNow;

        try
        {
            await context.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            // Profile row deleted concurrently.
            return false;
        }
    }

    /// <summary>
    /// M3-T4: persists the avatar storage id AFTER the file was stored
    /// successfully (requirement 9/10: a failed upload must never leave
    /// an invalid avatar reference). Returns the previous storage id so
    /// the caller can delete the old file only after the DB swap
    /// succeeded — the reverse order would leave the DB pointing at a
    /// deleted file.
    /// </summary>
    public async Task<(bool Success, string? PreviousStorageName)>
        UpdateAvatarPathAsync(
            long userId,
            string storageName,
            CancellationToken cancellationToken = default)
    {
        await using var context =
            await _contextFactory.CreateDbContextAsync(cancellationToken);

        var profile = await context.UserProfiles
            .SingleOrDefaultAsync(p => p.UserId == userId, cancellationToken);

        if (profile is null)
            return (false, null);

        string? previous = profile.AvatarPath;
        profile.AvatarPath = storageName;
        profile.UpdatedAt = DateTimeOffset.UtcNow;

        try
        {
            await context.SaveChangesAsync(cancellationToken);
            return (true, previous);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Profile row deleted concurrently.
            return (false, null);
        }
    }

    /// <summary>
    /// Privacy update (post-M6 username-privacy audit): partial,
    /// case-insensitive search over the DISPLAY NAME only. The login
    /// username and its normalized form are never matched and never
    /// used as a fallback — user discovery must not disclose login
    /// usernames. The query is executed in the database
    /// (parameterized EF.Functions.ILike — never an in-memory scan),
    /// the requesting user is excluded by their normalized identity
    /// (identity filtering, not search matching), results are ordered
    /// deterministically by username (ordinal) and capped at
    /// maxResults. Only public columns are projected.
    /// </summary>
    /// <remarks>
    /// M4-T1 final verification: the user input is treated as a
    /// LITERAL substring. PostgreSQL LIKE/ILIKE wildcard characters
    /// (<c>%</c>, <c>_</c>) and the escape character (<c>\</c>) in the
    /// query are escaped before the pattern is built, so a search for
    /// "100%" matches the literal text "100%" and not "100" followed
    /// by anything.
    /// </remarks>
    public async Task<IReadOnlyList<UserProfileRecord>> SearchAsync(
        string query,
        string excludeNormalizedUsername,
        int maxResults,
        CancellationToken cancellationToken = default)
    {
        // Display-name matching uses the raw trimmed query: ILIKE is
        // already case-insensitive, and upper-casing (username
        // normalization) must not distort display-name matching.
        string pattern = $"%{EscapeLikePattern(query)}%";

        await using var context =
            await _contextFactory.CreateDbContextAsync(cancellationToken);

        // The escape character must be passed explicitly: EF.Functions.ILike
        // with only two arguments emits "ILIKE ... ESCAPE ''" (escaping
        // disabled), which would treat our backslash escapes as literal
        // backslashes and break literal wildcard matching.
        //
        // Privacy: the WHERE clause matches DisplayName ONLY. The
        // username / NormalizedUsername columns are never matched and
        // never used as a fallback. normalizedExcluded is used purely
        // to exclude the requesting user's own account (identity
        // filtering), never as a search term.
        List<UserProfileRecord> rows = await context.UserProfiles
            .AsNoTracking()
            .Where(p =>
                p.User.NormalizedUsername !=
                    AccountNormalizer.NormalizeUsername(excludeNormalizedUsername) &&
                EF.Functions.ILike(p.DisplayName, pattern, @"\"))
            .OrderBy(p => p.User.Username)
            .Take(maxResults)
            .Select(p => new UserProfileRecord(
                p.UserId,
                p.User.Username,
                p.DisplayName,
                p.AvatarPath,
                p.Bio,
                p.BirthDate,
                p.Gender,
                p.Address,
                p.PhoneNumber,
                p.ShareBioWithFriends))
            .ToListAsync(cancellationToken);

        return rows;
    }

    /// <summary>
    /// Escapes PostgreSQL LIKE/ILIKE wildcard characters so the user
    /// input matches as a literal substring. <c>%</c> (any sequence),
    /// <c>_</c> (any single character) and the escape character
    /// <c>\</c> itself are prefixed with a backslash. The escaped
    /// pattern is still passed as an ADO.NET parameter — escaping only
    /// changes LIKE semantics, never the parameterization.
    /// </summary>
    public static string EscapeLikePattern(string input) =>
        input
            .Replace(@"\", @"\\", StringComparison.Ordinal)
            .Replace(@"%", @"\%", StringComparison.Ordinal)
            .Replace(@"_", @"\_", StringComparison.Ordinal);

    /// <summary>
    /// M4-T2: reads the server-side privacy/account settings row.
    /// Returns null when the account or its settings row does not
    /// exist; callers treat null as the column default (EVERYONE).
    /// </summary>
    public async Task<UserSettingsRecord?> GetSettingsAsync(
        long userId,
        CancellationToken cancellationToken = default)
    {
        await using var context =
            await _contextFactory.CreateDbContextAsync(cancellationToken);

        var row = await context.UserSettings
            .AsNoTracking()
            .Where(s => s.UserId == userId)
            .Select(s => new UserSettingsRecord(
                s.UserId,
                s.NotificationsEnabled,
                s.ShowOnlineStatus,
                s.ShowReadReceipts,
                s.FriendRequestVisibility))
            .SingleOrDefaultAsync(cancellationToken);

        return row;
    }
}
