using Chat.Server.Core.Auth;
using Chat.Server.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Chat.Server.Tests;

/// <summary>
/// M3-T3.1 integration tests for the BackfillUserProfilesAndSettings
/// migration. Verifies that an account without a profile/settings row
/// gets one, that pre-existing (customized) rows are preserved, that
/// the backfill SQL is idempotent, and that credentials remain valid.
///
/// The backfill SQL is executed scoped to this class's synthetic
/// account only (same INSERT ... WHERE NOT EXISTS semantics as the
/// migration) so concurrent test classes sharing the database are
/// never affected. Skipped entirely when CHATAPP_TEST_DB is not set.
/// </summary>
public sealed class ProfileBackfillIntegrationTests : IAsyncLifetime
{
    private const string EnvVar = "CHATAPP_TEST_DB";

    // Same statements as the migration Up(), additionally scoped to a
    // single account id so the test never mutates other tests' rows.
    private const string BackfillProfilesSql = """
        INSERT INTO public.user_profiles (user_id, display_name, avatar_path, bio, updated_at)
        SELECT a."Id", a.username, NULL, NULL, NOW()
        FROM public.accounts a
        WHERE a."Id" = {0}
          AND NOT EXISTS (
            SELECT 1 FROM public.user_profiles p
            WHERE p.user_id = a."Id")
        """;

    private const string BackfillSettingsSql = """
        INSERT INTO public.user_settings
            (user_id, notifications_enabled, show_online_status,
             show_read_receipts, friend_request_visibility, updated_at)
        SELECT a."Id", TRUE, TRUE, TRUE, 'EVERYONE', NOW()
        FROM public.accounts a
        WHERE a."Id" = {0}
          AND NOT EXISTS (
            SELECT 1 FROM public.user_settings s
            WHERE s.user_id = a."Id")
        """;

    private readonly string? _connectionString =
        Environment.GetEnvironmentVariable(EnvVar);

    private IDbContextFactory<ChatDbContext>? _factory;
    private EfAccountRepository? _accounts;
    private PasswordHasher? _hasher;

    private readonly string _username = $"bf_{Guid.NewGuid():N}"[..16];
    private readonly string _password = "Backfill-Test-Passw0rd!";

    public async Task InitializeAsync()
    {
        if (_connectionString is null)
            return;

        _factory = new DbContextFactoryStub(_connectionString);
        _accounts = new EfAccountRepository(_factory);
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

    /// <summary>Runs the migration's backfill SQL scoped to one account.</summary>
    private async Task RunBackfillAsync(long accountId)
    {
        await using var context = await _factory!.CreateDbContextAsync();
        await context.Database.ExecuteSqlRawAsync(
            string.Format(BackfillProfilesSql, accountId));
        await context.Database.ExecuteSqlRawAsync(
            string.Format(BackfillSettingsSql, accountId));
    }

    // ------------------------------------------------------------------
    // Backfill behavior
    // ------------------------------------------------------------------

    [Fact]
    public async Task AccountWithoutProfile_GetsOne_FromBackfill()
    {
        SkipIfNoDatabase();

        // Simulate a pre-M3-T3 account: insert the account row only,
        // bypassing the repository's atomic profile/settings creation.
        long accountId = await InsertBareAccountAsync();

        await RunBackfillAsync(accountId);

        await using var context = await _factory!.CreateDbContextAsync();
        var profile = await context.UserProfiles
            .SingleOrDefaultAsync(p => p.UserId == accountId);

        Assert.NotNull(profile);
        Assert.Equal(_username, profile!.DisplayName);
        Assert.Null(profile.AvatarPath);
        Assert.Null(profile.Bio);
    }

    [Fact]
    public async Task AccountWithoutSettings_GetsDefaults_FromBackfill()
    {
        SkipIfNoDatabase();

        long accountId = await InsertBareAccountAsync();

        await RunBackfillAsync(accountId);

        await using var context = await _factory!.CreateDbContextAsync();
        var settings = await context.UserSettings
            .SingleOrDefaultAsync(s => s.UserId == accountId);

        Assert.NotNull(settings);
        Assert.True(settings!.NotificationsEnabled);
        Assert.True(settings.ShowOnlineStatus);
        Assert.True(settings.ShowReadReceipts);
        Assert.Equal("EVERYONE", settings.FriendRequestVisibility);
    }

    [Fact]
    public async Task Backfill_IsIdempotent_NoDuplicateRows()
    {
        SkipIfNoDatabase();

        long accountId = await InsertBareAccountAsync();

        await RunBackfillAsync(accountId);
        await RunBackfillAsync(accountId); // second run must insert nothing

        await using var context = await _factory!.CreateDbContextAsync();
        Assert.Single(await context.UserProfiles
            .Where(p => p.UserId == accountId).ToListAsync());
        Assert.Single(await context.UserSettings
            .Where(s => s.UserId == accountId).ToListAsync());
    }

    [Fact]
    public async Task Backfill_PreservesCustomizedDisplayName()
    {
        SkipIfNoDatabase();

        long accountId = await InsertBareAccountAsync();

        // Give the account a customized profile before backfilling.
        await using (var context = await _factory!.CreateDbContextAsync())
        {
            context.UserProfiles.Add(new UserProfileEntity
            {
                UserId = accountId,
                DisplayName = "Custom Name",
                AvatarPath = "/avatars/custom.png",
                Bio = "custom bio",
                UpdatedAt = DateTimeOffset.UtcNow
            });
            await context.SaveChangesAsync();
        }

        await RunBackfillAsync(accountId);

        await using var verify = await _factory!.CreateDbContextAsync();
        var profile = await verify.UserProfiles
            .SingleAsync(p => p.UserId == accountId);

        // Existing row untouched — backfill must not overwrite.
        Assert.Equal("Custom Name", profile.DisplayName);
        Assert.Equal("/avatars/custom.png", profile.AvatarPath);
        Assert.Equal("custom bio", profile.Bio);
    }

    [Fact]
    public async Task Backfill_PreservesExistingSettings()
    {
        SkipIfNoDatabase();

        long accountId = await InsertBareAccountAsync();

        await using (var context = await _factory!.CreateDbContextAsync())
        {
            context.UserSettings.Add(new UserSettingsEntity
            {
                UserId = accountId,
                NotificationsEnabled = false,
                ShowOnlineStatus = false,
                ShowReadReceipts = false,
                FriendRequestVisibility = "NOBODY",
                UpdatedAt = DateTimeOffset.UtcNow
            });
            await context.SaveChangesAsync();
        }

        await RunBackfillAsync(accountId);

        await using var verify = await _factory!.CreateDbContextAsync();
        var settings = await verify.UserSettings
            .SingleAsync(s => s.UserId == accountId);

        Assert.False(settings.NotificationsEnabled);
        Assert.False(settings.ShowOnlineStatus);
        Assert.False(settings.ShowReadReceipts);
        Assert.Equal("NOBODY", settings.FriendRequestVisibility);
    }

    [Fact]
    public async Task Backfill_DoesNotModifyUsernamesOrPasswordHashes()
    {
        SkipIfNoDatabase();

        Assert.True(await _accounts!.RegisterAsync(
            _username, _password, _hasher!));

        var before = await _accounts!.FindByUsernameAsync(_username);
        Assert.NotNull(before);

        await RunBackfillAsync(before!.Id);

        var after = await _accounts!.FindByUsernameAsync(_username);
        Assert.NotNull(after);
        Assert.Equal(before.Username, after!.Username);
        Assert.Equal(before.NormalizedUsername, after.NormalizedUsername);
        Assert.Equal(before.PasswordHash, after.PasswordHash);
        Assert.Equal(before.PasswordSalt, after.PasswordSalt);
        Assert.Equal(before.PasswordIterations, after.PasswordIterations);

        // Credentials remain valid after the backfill.
        Assert.True(_hasher!.VerifyPassword(
            _password,
            after.PasswordSalt,
            after.PasswordHash,
            after.PasswordIterations));
    }

    [Fact]
    public async Task Migration_IsRecordedInHistory_ExactlyOnce()
    {
        SkipIfNoDatabase();

        await using var context = await _factory!.CreateDbContextAsync();
        var applied = await context.Database.GetAppliedMigrationsAsync();

        Assert.Equal(1, applied.Count(m =>
            m == "20261206090000_BackfillUserProfilesAndSettings"));
    }

    [Fact]
    public async Task Backfill_CoversAccountMissingBothProfileAndSettings()
    {
        SkipIfNoDatabase();

        long accountId = await InsertBareAccountAsync();

        await RunBackfillAsync(accountId);

        await using var context = await _factory!.CreateDbContextAsync();
        Assert.True(await context.UserProfiles
            .AnyAsync(p => p.UserId == accountId));
        Assert.True(await context.UserSettings
            .AnyAsync(s => s.UserId == accountId));
    }

    // ------------------------------------------------------------------
    // Helpers: bare account rows (pre-M3-T3 shape, no profile/settings)
    // ------------------------------------------------------------------

    private async Task<long> InsertBareAccountAsync()
    {
        await using var context = await _factory!.CreateDbContextAsync();
        var account = new AccountEntity
        {
            Username = _username,
            NormalizedUsername = _username.ToUpperInvariant(),
            PasswordHash = new byte[] { 1, 2, 3 },
            PasswordSalt = new byte[] { 4, 5, 6 },
            PasswordIterations = 600_000,
            CreatedAt = DateTimeOffset.UtcNow
        };
        context.Accounts.Add(account);
        await context.SaveChangesAsync();
        return account.Id;
    }
}
