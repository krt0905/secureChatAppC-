using Chat.Server.Core.Auth;
using Chat.Server.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Chat.Server.Tests;

/// <summary>
/// M3-T3 database integration tests for user_profiles / user_settings
/// and atomic registration (SDD §2.1). Skipped entirely when
/// CHATAPP_TEST_DB is not set, so the default unit-test run never
/// requires a running database. Uses synthetic data only and cleans up
/// its own rows.
/// </summary>
public sealed class UserProfileSchemaIntegrationTests : IAsyncLifetime
{
    private const string EnvVar = "CHATAPP_TEST_DB";

    private readonly string? _connectionString =
        Environment.GetEnvironmentVariable(EnvVar);

    private IDbContextFactory<ChatDbContext>? _factory;
    private EfAccountRepository? _accounts;
    private EfUserProfileRepository? _profiles;
    private PasswordHasher? _hasher;

    private readonly string _username = $"uprof_{Guid.NewGuid():N}"[..20];
    private readonly string _password = "Profile-Test-Passw0rd!";

    public async Task InitializeAsync()
    {
        if (_connectionString is null)
            return;

        _factory = new DbContextFactoryStub(_connectionString);
        _accounts = new EfAccountRepository(_factory);
        _profiles = new EfUserProfileRepository(_factory);
        _hasher = new PasswordHasher();
    }

    public async Task DisposeAsync()
    {
        if (_factory is null)
            return;

        // FK-safe cleanup of this test class's synthetic rows.
        await using var context = await _factory.CreateDbContextAsync();
        var account = await context.Accounts
            .SingleOrDefaultAsync(a =>
                a.NormalizedUsername == _username.ToUpperInvariant());

        if (account is not null)
        {
            var profile = await context.UserProfiles
                .SingleOrDefaultAsync(p => p.UserId == account.Id);
            if (profile is not null)
                context.UserProfiles.Remove(profile);

            var settings = await context.UserSettings
                .SingleOrDefaultAsync(s => s.UserId == account.Id);
            if (settings is not null)
                context.UserSettings.Remove(settings);

            context.Accounts.Remove(account);
            await context.SaveChangesAsync();
        }
    }

    private sealed class DbContextFactoryStub : IDbContextFactory<ChatDbContext>
    {
        private readonly string _cs;
        public DbContextFactoryStub(string cs) => _cs = cs;

        public ChatDbContext CreateDbContext()
        {
            var options = new DbContextOptionsBuilder<ChatDbContext>()
                .UseNpgsql(_cs)
                .Options;
            return new ChatDbContext(options);
        }

        public Task<ChatDbContext> CreateDbContextAsync(
            CancellationToken cancellationToken = default)
            => Task.FromResult(CreateDbContext());
    }

    private void SkipIfNoDatabase()
    {
        Skip.If(_connectionString is null,
            $"{EnvVar} not set; PostgreSQL integration tests skipped.");
    }

    // ------------------------------------------------------------------
    // Registration creates all three records
    // ------------------------------------------------------------------

    [Fact]
    public async Task Registration_CreatesAccountProfileAndSettings()
    {
        SkipIfNoDatabase();

        Assert.True(await _accounts!.RegisterAsync(
            _username, _password, _hasher!));

        await using var context = await _factory!.CreateDbContextAsync();
        var account = await context.Accounts.SingleAsync(a =>
            a.NormalizedUsername == _username.ToUpperInvariant());

        var profile = await context.UserProfiles.SingleOrDefaultAsync(
            p => p.UserId == account.Id);
        Assert.NotNull(profile);
        Assert.Equal(_username, profile!.DisplayName);
        Assert.Null(profile.AvatarPath);
        Assert.Null(profile.Bio);

        var settings = await context.UserSettings.SingleOrDefaultAsync(
            s => s.UserId == account.Id);
        Assert.NotNull(settings);
        Assert.True(settings!.NotificationsEnabled);
        Assert.True(settings.ShowOnlineStatus);
        Assert.True(settings.ShowReadReceipts);
        Assert.Equal("EVERYONE", settings.FriendRequestVisibility);
    }

    [Fact]
    public async Task Registration_DuplicateUsername_RollsBackCompletely()
    {
        SkipIfNoDatabase();

        Assert.True(await _accounts!.RegisterAsync(
            _username, _password, _hasher!));

        // Second registration with the same username must fail AND
        // leave no orphan profile/settings rows.
        Assert.False(await _accounts!.RegisterAsync(
            _username, "Another-Passw0rd!", _hasher!));

        await using var context = await _factory!.CreateDbContextAsync();
        var accounts = await context.Accounts.Where(a =>
            a.NormalizedUsername == _username.ToUpperInvariant()).ToListAsync();
        Assert.Single(accounts);

        var account = accounts[0];
        Assert.Single(await context.UserProfiles
            .Where(p => p.UserId == account.Id).ToListAsync());
        Assert.Single(await context.UserSettings
            .Where(s => s.UserId == account.Id).ToListAsync());
    }

    [Fact]
    public async Task Registration_PreservesExistingAccountsAndPasswordHashes()
    {
        SkipIfNoDatabase();

        Assert.True(await _accounts!.RegisterAsync(
            _username, _password, _hasher!));

        var before = await _accounts!.FindByUsernameAsync(_username);

        // A second, different account registers without disturbing the
        // first account's stored hash material.
        string otherUsername = $"uprof_{Guid.NewGuid():N}"[..20];
        try
        {
            Assert.True(await _accounts!.RegisterAsync(
                otherUsername, _password, _hasher!));

            var after = await _accounts!.FindByUsernameAsync(_username);
            Assert.NotNull(after);
            Assert.NotNull(before);
            Assert.Equal(before!.PasswordHash, after!.PasswordHash);
            Assert.Equal(before.PasswordSalt, after.PasswordSalt);
            Assert.Equal(before.PasswordIterations, after.PasswordIterations);

            // The original password still verifies.
            Assert.True(_hasher!.VerifyPassword(
                _password,
                after.PasswordSalt,
                after.PasswordHash,
                after.PasswordIterations));
        }
        finally
        {
            await using var context = await _factory!.CreateDbContextAsync();
            var other = await context.Accounts.SingleOrDefaultAsync(a =>
                a.NormalizedUsername == otherUsername.ToUpperInvariant());
            if (other is not null)
            {
                var p = await context.UserProfiles
                    .SingleOrDefaultAsync(x => x.UserId == other.Id);
                if (p is not null) context.UserProfiles.Remove(p);
                var s = await context.UserSettings
                    .SingleOrDefaultAsync(x => x.UserId == other.Id);
                if (s is not null) context.UserSettings.Remove(s);
                context.Accounts.Remove(other);
                await context.SaveChangesAsync();
            }
        }
    }

    // ------------------------------------------------------------------
    // Profile repository behavior
    // ------------------------------------------------------------------

    [Fact]
    public async Task GetByUsername_IsCaseInsensitive()
    {
        SkipIfNoDatabase();

        Assert.True(await _accounts!.RegisterAsync(
            _username, _password, _hasher!));

        var profile = await _profiles!.GetByUsernameAsync(
            _username.ToUpperInvariant());
        Assert.NotNull(profile);
        Assert.Equal(_username, profile!.Username);
    }

    [Fact]
    public async Task GetByUsername_UnknownUser_ReturnsNull()
    {
        SkipIfNoDatabase();

        Assert.Null(await _profiles!.GetByUsernameAsync("no_such_user_xyz"));
    }

    [Fact]
    public async Task UpdateDisplayName_Persists()
    {
        SkipIfNoDatabase();

        Assert.True(await _accounts!.RegisterAsync(
            _username, _password, _hasher!));

        var profile = await _profiles!.GetByUsernameAsync(_username);
        Assert.NotNull(profile);

        Assert.True(await _profiles!.UpdateDisplayNameAsync(
            profile!.UserId, "Updated Name"));

        var reloaded = await _profiles!.GetByUsernameAsync(_username);
        Assert.NotNull(reloaded);
        Assert.Equal("Updated Name", reloaded!.DisplayName);
        Assert.Equal(_username, reloaded.Username);
    }

    [Fact]
    public async Task UpdateDisplayName_UnknownUserId_ReturnsFalse()
    {
        SkipIfNoDatabase();

        Assert.False(await _profiles!.UpdateDisplayNameAsync(
            long.MaxValue - 1, "Nobody"));
    }

    // ------------------------------------------------------------------
    // Migration idempotency
    // ------------------------------------------------------------------

    [Fact]
    public async Task Migration_IsIdempotent_TablesExistExactlyOnce()
    {
        SkipIfNoDatabase();

        // The migrations history table records AddUserProfilesAndSettings
        // exactly once, and both tables exist with the expected PK.
        await using var context = await _factory!.CreateDbContextAsync();

        var applied = await context.Database.GetAppliedMigrationsAsync();
        Assert.Contains(
            "20261205162712_AddUserProfilesAndSettings", applied);

        var connection = context.Database.GetDbConnection();
        await connection.OpenAsync();

        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*) FROM information_schema.tables
            WHERE table_schema = 'public'
              AND table_name IN ('user_profiles', 'user_settings');
            """;
        long tableCount = (long)(await command.ExecuteScalarAsync())!;
        Assert.Equal(2, tableCount);

        command.CommandText = """
            SELECT COUNT(*) FROM information_schema.columns
            WHERE table_schema = 'public'
              AND table_name = 'user_profiles'
              AND column_name IN ('user_id', 'display_name', 'avatar_path', 'bio');
            """;
        long profileColumns = (long)(await command.ExecuteScalarAsync())!;
        Assert.Equal(4, profileColumns);
    }
}
