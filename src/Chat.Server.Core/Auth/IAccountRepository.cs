namespace Chat.Server.Core.Auth;

/// <summary>
/// Account persistence contract used by <see cref="AuthenticationService"/>.
/// Implemented by the Npgsql <c>AccountRepository</c> (Chat.Server) today;
/// the EF Core implementation (M2, Chat.Server.Infrastructure) replaces it
/// without touching callers.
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
