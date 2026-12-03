namespace Chat.Server.Core.Auth;

/// <summary>
/// Username normalization shared by all repository implementations
/// (Npgsql and EF Core). Kept in Core so both layers use the exact
/// same rule: trim, then uppercase invariant.
/// </summary>
public static class AccountNormalizer
{
    public static string NormalizeUsername(string username) =>
        username.Trim().ToUpperInvariant();
}
