namespace Chat.Server.Auth;

/// <summary>
/// Account persistence contract used by <see cref="AuthenticationService"/>.
/// Implemented by <see cref="AccountRepository"/> (Npgsql) today; a future
/// EF Core implementation (M2) will replace it without touching callers.
/// </summary>
public interface IAccountRepository
{
    Task<bool> RegisterAsync(
        string username,
        string password,
        PasswordHasher hasher,
        CancellationToken cancellationToken = default);

    Task<AccountRecord?> FindByUsernameAsync(
        string username,
        CancellationToken cancellationToken = default);
}
