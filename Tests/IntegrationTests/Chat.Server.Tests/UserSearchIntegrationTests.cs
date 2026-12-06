using Chat.Server.Core;
using Chat.Server.Core.Auth;
using Chat.Server.Core.Profiles;
using Chat.Server.Handlers;
using Chat.Server.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Chat.Server.Tests;

/// <summary>
/// M4-T1 integration tests for EfUserProfileRepository.SearchAsync
/// against a real PostgreSQL database. Skipped entirely when
/// CHATAPP_TEST_DB is not set, so the default unit-test run never
/// requires a running database. Uses synthetic data only and cleans
/// up its own rows (FK-safe order: profiles → settings → accounts).
/// </summary>
public sealed class UserSearchIntegrationTests : IAsyncLifetime
{
    private const string EnvVar = "CHATAPP_TEST_DB";

    private readonly string? _connectionString =
        Environment.GetEnvironmentVariable(EnvVar);

    private IDbContextFactory<ChatDbContext>? _factory;
    private EfAccountRepository? _accounts;
    private EfUserProfileRepository? _profiles;
    private PasswordHasher? _hasher;

    // Unique prefix per test-class instance so concurrent xUnit
    // classes sharing the database never collide.
    private readonly string _prefix = $"srch{Guid.NewGuid():N}"[..10];
    private readonly string _selfName;
    private readonly string _password = "Search-Test-Passw0rd!";

    public UserSearchIntegrationTests()
    {
        _selfName = $"{_prefix}self";
    }

    public async Task InitializeAsync()
    {
        if (_connectionString is null)
            return;

        _factory = new DbContextFactoryStub(_connectionString);
        _accounts = new EfAccountRepository(_factory);
        _profiles = new EfUserProfileRepository(_factory);
        _hasher = new PasswordHasher();

        // The requesting user (excluded from all search results).
        Assert.True(await _accounts!.RegisterAsync(_selfName, _password, _hasher!));
    }

    public async Task DisposeAsync()
    {
        if (_factory is null)
            return;

        // FK-safe cleanup of every synthetic row created by this class
        // (profiles and settings have ON DELETE RESTRICT FKs).
        await using var context = await _factory.CreateDbContextAsync();
        string normalizedPrefix = _prefix.ToUpperInvariant();

        var accounts = await context.Accounts
            .Where(a => a.NormalizedUsername.StartsWith(normalizedPrefix))
            .ToListAsync();

        if (accounts.Count == 0)
            return;

        var ids = accounts.Select(a => a.Id).ToList();

        context.UserProfiles.RemoveRange(
            context.UserProfiles.Where(p => ids.Contains(p.UserId)));
        context.UserSettings.RemoveRange(
            context.UserSettings.Where(s => ids.Contains(s.UserId)));
        context.Accounts.RemoveRange(accounts);

        await context.SaveChangesAsync();
    }

    private async Task<string> RegisterUserAsync(
        string suffix, string? displayName = null)
    {
        string username = $"{_prefix}{suffix}";
        Assert.True(
            await _accounts!.RegisterAsync(username, _password, _hasher!));

        if (displayName is not null)
        {
            var account = await _accounts.FindByUsernameAsync(username);
            Assert.NotNull(account);
            Assert.True(await _profiles!.UpdateDisplayNameAsync(
                account!.Id, displayName));
        }

        return username;
    }

    private void SkipIfNoDatabase()
    {
        Skip.If(_connectionString is null,
            $"{EnvVar} not set; PostgreSQL integration tests skipped.");
    }

    [Fact]
    public async Task Search_ByUsernamePartial_IsCaseInsensitive()
    {
        SkipIfNoDatabase();

        string alpha = await RegisterUserAsync("alpha");
        await RegisterUserAsync("beta");

        var results = await _profiles!.SearchAsync(
            "ALPH", _selfName, UserSearchMessageHandler.MaxResults);

        Assert.Contains(results, p => p.Username == alpha);
        Assert.DoesNotContain(results, p => p.Username.EndsWith("beta"));
    }

    [Fact]
    public async Task Search_ByDisplayNamePartial_Matches()
    {
        SkipIfNoDatabase();

        string gamma = await RegisterUserAsync("gamma", "Zeta Gamma Person");
        await RegisterUserAsync("delta", "Unrelated Name");

        var results = await _profiles!.SearchAsync(
            "gamma person", _selfName, UserSearchMessageHandler.MaxResults);

        Assert.Contains(results, p => p.Username == gamma);
        Assert.DoesNotContain(results, p => p.Username.EndsWith("delta"));
    }

    [Fact]
    public async Task Search_ExcludesRequestingUser()
    {
        SkipIfNoDatabase();

        // The self account's username contains the prefix; searching
        // for the prefix must NOT return the requesting user.
        await RegisterUserAsync("one");

        var results = await _profiles!.SearchAsync(
            _prefix, _selfName, UserSearchMessageHandler.MaxResults);

        Assert.DoesNotContain(results, p => p.Username == _selfName);
        Assert.NotEmpty(results);
    }

    [Fact]
    public async Task Search_OrdersDeterministically_AndCapsResults()
    {
        SkipIfNoDatabase();

        for (int i = 0; i < 25; i++)
            await RegisterUserAsync($"u{i:00}");

        var results = await _profiles!.SearchAsync(
            $"{_prefix}u", _selfName, UserSearchMessageHandler.MaxResults);

        Assert.Equal(UserSearchMessageHandler.MaxResults, results.Count);

        var usernames = results.Select(p => p.Username).ToList();
        Assert.Equal(
            usernames.OrderBy(u => u, StringComparer.Ordinal).ToList(),
            usernames);
    }

    [Fact]
    public async Task Search_ReturnsPublicDataOnly()
    {
        SkipIfNoDatabase();

        string username = await RegisterUserAsync("pub", "Public Person");

        var results = await _profiles!.SearchAsync(
            "pub", _selfName, UserSearchMessageHandler.MaxResults);

        var match = Assert.Single(results, p => p.Username == username);
        Assert.Equal("Public Person", match.DisplayName);
        Assert.Null(match.AvatarPath);
        // Bio is not part of search results (public listing keeps it out).
        Assert.Null(match.Bio);
    }

    [Fact]
    public async Task Search_NoMatches_ReturnsEmptyList()
    {
        SkipIfNoDatabase();

        await RegisterUserAsync("one");

        var results = await _profiles!.SearchAsync(
            "zzz_no_such_user", _selfName, UserSearchMessageHandler.MaxResults);

        Assert.Empty(results);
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
}
