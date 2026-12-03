using Chat.Server.Core;
using Chat.Server.Core.Auth;
using Microsoft.EntityFrameworkCore;

namespace Chat.Server.Infrastructure;

/// <summary>
/// EF Core implementation of <see cref="IAccountRepository"/>.
/// Behavior-identical to the Npgsql implementation it replaces:
/// same normalization, same unique-violation → false mapping for
/// duplicate registration, same record shape.
/// </summary>
public sealed class EfAccountRepository : IAccountRepository
{
    private readonly IDbContextFactory<ChatDbContext> _contextFactory;

    public EfAccountRepository(
        IDbContextFactory<ChatDbContext> contextFactory)
    {
        _contextFactory = contextFactory;
    }

    public async Task<bool> RegisterAsync(
        string username,
        string password,
        PasswordHasher hasher,
        CancellationToken cancellationToken = default)
    {
        string normalized = AccountNormalizer.NormalizeUsername(username);
        var (hash, salt, iterations) = hasher.HashPassword(password);

        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);

        var account = new AccountEntity
        {
            Username = username,
            NormalizedUsername = normalized,
            PasswordHash = hash,
            PasswordSalt = salt,
            PasswordIterations = iterations,
            CreatedAt = DateTimeOffset.UtcNow
        };

        context.Accounts.Add(account);

        try
        {
            await context.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateException ex)
            when (ex.InnerException is Npgsql.PostgresException pg &&
                  pg.SqlState == "23505")
        {
            // Username đã tồn tại.
            return false;
        }
    }

    public async Task<AccountRecord?> FindByUsernameAsync(
        string username,
        CancellationToken cancellationToken = default)
    {
        string normalized = AccountNormalizer.NormalizeUsername(username);

        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);

        AccountEntity? account = await context.Accounts
            .AsNoTracking()
            .SingleOrDefaultAsync(
                a => a.NormalizedUsername == normalized,
                cancellationToken);

        if (account is null)
            return null;

        return new AccountRecord(
            account.Id,
            account.Username,
            account.NormalizedUsername,
            account.PasswordHash,
            account.PasswordSalt,
            account.PasswordIterations);
    }
}
