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
                p.Bio
            })
            .SingleOrDefaultAsync(cancellationToken);

        return row is null
            ? null
            : new UserProfileRecord(
                row.UserId,
                row.Username,
                row.DisplayName,
                row.AvatarPath,
                row.Bio);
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
                p.Bio
            })
            .SingleOrDefaultAsync(cancellationToken);

        return row is null
            ? null
            : new UserProfileRecord(
                row.UserId,
                row.Username,
                row.DisplayName,
                row.AvatarPath,
                row.Bio);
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
    /// M4-T1: partial, case-insensitive search over username and
    /// display name. The query is executed in the database
    /// (parameterized EF.Functions.ILike — never an in-memory scan),
    /// the requesting user is excluded, results are ordered
    /// deterministically by username (ordinal) and capped at
    /// maxResults. Only public columns are projected.
    /// </summary>
    public async Task<IReadOnlyList<UserProfileRecord>> SearchAsync(
        string query,
        string excludeNormalizedUsername,
        int maxResults,
        CancellationToken cancellationToken = default)
    {
        string normalizedQuery = AccountNormalizer.NormalizeUsername(query);
        string normalizedExcluded =
            AccountNormalizer.NormalizeUsername(excludeNormalizedUsername);
        string pattern = $"%{normalizedQuery}%";

        await using var context =
            await _contextFactory.CreateDbContextAsync(cancellationToken);

        List<UserProfileRecord> rows = await context.UserProfiles
            .AsNoTracking()
            .Where(p =>
                p.User.NormalizedUsername != normalizedExcluded &&
                (EF.Functions.ILike(p.User.NormalizedUsername, pattern) ||
                 EF.Functions.ILike(p.DisplayName, pattern)))
            .OrderBy(p => p.User.Username)
            .Take(maxResults)
            .Select(p => new UserProfileRecord(
                p.UserId,
                p.User.Username,
                p.DisplayName,
                p.AvatarPath,
                p.Bio))
            .ToListAsync(cancellationToken);

        return rows;
    }
}
