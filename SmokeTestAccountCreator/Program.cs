// M4-T2 final verification helper: creates five smoke-test accounts in
// securechat_test using the REAL PasswordHasher parameters so the hashes
// match exactly what AuthenticationService expects at login.
//
// Pair 1: m4v_a / m4v_b  (accept flow)
// Pair 2: m4v_c / m4v_d  (reject + cooldown flow)
// Third:  m4v_e          (security checks: cannot respond to others' requests)
//
// Usage: dotnet run --project PfxDiagnostic (temporary reuse) — no.
// This is a standalone console script compiled on the fly:
//   dotnet script is unavailable, so this file is executed via
//   `dotnet run --project <this dir>` only if a csproj exists.
// Instead it is referenced by SmokeTestAccountCreator.csproj.

using System.Security.Cryptography;
using Npgsql;

const string connectionString =
    "Host=localhost;Port=5432;Database=securechat_test;Username=postgres;Password=nhom9@123_abc";

const int Iterations = 600_000;
const int SaltSize = 16;
const int HashSize = 32;

(string username, string password)[] accounts =
[
    ("m4v_a", "M4Verify!pass1"),
    ("m4v_b", "M4Verify!pass2"),
    ("m4v_c", "M4Verify!pass3"),
    ("m4v_d", "M4Verify!pass4"),
    ("m4v_e", "M4Verify!pass5")
];

await using var connection = new NpgsqlConnection(connectionString);
await connection.OpenAsync();

foreach (var (username, password) in accounts)
{
    byte[] salt = RandomNumberGenerator.GetBytes(SaltSize);
    byte[] hash = Rfc2898DeriveBytes.Pbkdf2(
        password, salt, Iterations, HashAlgorithmName.SHA256, HashSize);

    await using var insert = new NpgsqlCommand(@"
INSERT INTO accounts (username, normalized_username, password_hash, password_salt, password_iterations)
VALUES (@u, UPPER(@u), @h, @s, @i)
ON CONFLICT (normalized_username) DO UPDATE
SET password_hash = EXCLUDED.password_hash,
    password_salt = EXCLUDED.password_salt,
    password_iterations = EXCLUDED.password_iterations
RETURNING ""Id"";", connection);

    insert.Parameters.AddWithValue("u", username);
    insert.Parameters.AddWithValue("h", hash);
    insert.Parameters.AddWithValue("s", salt);
    insert.Parameters.AddWithValue("i", Iterations);

    object? id = await insert.ExecuteScalarAsync();

    await using var profile = new NpgsqlCommand(@"
INSERT INTO user_profiles (user_id, display_name)
VALUES (@id, @u)
ON CONFLICT (user_id) DO NOTHING;", connection);

    profile.Parameters.AddWithValue("id", id!);
    profile.Parameters.AddWithValue("u", username);

    await profile.ExecuteNonQueryAsync();

    await using var settings = new NpgsqlCommand(@"
INSERT INTO user_settings (user_id, notifications_enabled, show_online_status, show_read_receipts, friend_request_visibility)
VALUES (@id, TRUE, TRUE, TRUE, 'EVERYONE')
ON CONFLICT (user_id) DO NOTHING;", connection);

    settings.Parameters.AddWithValue("id", id!);

    await settings.ExecuteNonQueryAsync();

    Console.WriteLine($"Ready: {username} (user_id={id}) with password {password}");
}
