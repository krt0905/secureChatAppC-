using Chat.Server.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Chat.Server.Tests;

/// <summary>
/// M2-T3 schema integration tests against real PostgreSQL
/// (securechat_test). Verifies friend_requests / friendships /
/// blocked_users invariants: status check, no self-request, one
/// pending request per unordered pair, canonical friendship pairs,
/// directional blocking, FK behavior. Skipped when CHATAPP_TEST_DB
/// is not set. Synthetic data only.
/// </summary>
public sealed class FriendsBlockingSchemaIntegrationTests : IAsyncLifetime
{
    private const string EnvVar = "CHATAPP_TEST_DB";

    private readonly string? _connectionString = Environment.GetEnvironmentVariable(EnvVar);
    private DbContextFactoryStub? _factory;

    private readonly string _tag = "m2t3_" + Guid.NewGuid().ToString("N")[..8];
    private readonly List<long> _accountIds = [];

    public Task InitializeAsync()
    {
        if (_connectionString is not null)
            _factory = new DbContextFactoryStub(_connectionString);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        if (_factory is null)
            return;

        // FK-safe cleanup: social tables first, then accounts.
        await using var context = _factory.CreateDbContext();
        var accountIds = _accountIds.ToList();

        var requests = await context.FriendRequests
            .Where(fr => accountIds.Contains(fr.SenderId) || accountIds.Contains(fr.ReceiverId))
            .ToListAsync();
        context.FriendRequests.RemoveRange(requests);

        var friendships = await context.Friendships
            .Where(f => accountIds.Contains(f.UserId1) || accountIds.Contains(f.UserId2))
            .ToListAsync();
        context.Friendships.RemoveRange(friendships);

        var blocks = await context.BlockedUsers
            .Where(b => accountIds.Contains(b.BlockerId) || accountIds.Contains(b.BlockedId))
            .ToListAsync();
        context.BlockedUsers.RemoveRange(blocks);

        await context.SaveChangesAsync();

        await using var context2 = _factory.CreateDbContext();
        var accounts = await context2.Accounts
            .Where(a => accountIds.Contains(a.Id))
            .ToListAsync();
        context2.Accounts.RemoveRange(accounts);
        await context2.SaveChangesAsync();
    }

    private void SkipIfNoDatabase()
    {
        if (_connectionString is null)
            throw new SkipException($"{EnvVar} not set; PostgreSQL integration tests skipped.");
    }

    private async Task<long> CreateAccountAsync(string name)
    {
        await using var context = _factory!.CreateDbContext();
        var account = new AccountEntity
        {
            Username = name,
            NormalizedUsername = name.ToUpperInvariant(),
            PasswordHash = [1, 2, 3],
            PasswordSalt = [4, 5, 6],
            PasswordIterations = 600_000,
            CreatedAt = DateTimeOffset.UtcNow
        };
        context.Accounts.Add(account);
        await context.SaveChangesAsync();
        _accountIds.Add(account.Id);
        return account.Id;
    }

    private async Task<FriendRequestEntity> CreateRequestAsync(
        long senderId, long receiverId, string status = "PENDING",
        DateTimeOffset? reviewedAt = null)
    {
        await using var context = _factory.CreateDbContext();
        var request = new FriendRequestEntity
        {
            SenderId = senderId,
            ReceiverId = receiverId,
            Status = status,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            ReviewedAt = reviewedAt
        };
        context.FriendRequests.Add(request);
        await context.SaveChangesAsync();
        return request;
    }

    // ---- friend_requests ----

    [Fact]
    public async Task FriendRequest_Pending_Succeeds()
    {
        SkipIfNoDatabase();
        var alice = await CreateAccountAsync($"{_tag}_a");
        var bob = await CreateAccountAsync($"{_tag}_b");

        var request = await CreateRequestAsync(alice, bob);

        Assert.NotEqual(0, request.Id);
        Assert.Equal("PENDING", request.Status);
        Assert.Null(request.ReviewedAt);
    }

    [Fact]
    public async Task FriendRequest_SelfRequest_Rejected()
    {
        SkipIfNoDatabase();
        var alice = await CreateAccountAsync($"{_tag}_c");

        await Assert.ThrowsAsync<DbUpdateException>(
            () => CreateRequestAsync(alice, alice));
    }

    [Fact]
    public async Task FriendRequest_InvalidStatus_Rejected()
    {
        SkipIfNoDatabase();
        var alice = await CreateAccountAsync($"{_tag}_d");
        var bob = await CreateAccountAsync($"{_tag}_e");

        await Assert.ThrowsAsync<DbUpdateException>(
            () => CreateRequestAsync(alice, bob, status: "MAYBE"));
    }

    [Fact]
    public async Task FriendRequest_SecondPendingSameDirection_Rejected()
    {
        SkipIfNoDatabase();
        var alice = await CreateAccountAsync($"{_tag}_f");
        var bob = await CreateAccountAsync($"{_tag}_g");

        await CreateRequestAsync(alice, bob);

        // Second PENDING a→b violates UX_friend_requests_pending_pair.
        await Assert.ThrowsAsync<DbUpdateException>(
            () => CreateRequestAsync(alice, bob));
    }

    [Fact]
    public async Task FriendRequest_ReversePending_Rejected()
    {
        SkipIfNoDatabase();
        var alice = await CreateAccountAsync($"{_tag}_h");
        var bob = await CreateAccountAsync($"{_tag}_i");

        // Pending a→b exists; a pending b→a must also be blocked.
        // The partial unique EXPRESSION index on
        // (LEAST(sender_id, receiver_id), GREATEST(sender_id,
        // receiver_id)) maps both directions to the same tuple, so
        // the reverse request violates it without any canonical-write
        // rule. sender_id/receiver_id keep their directional semantics.
        await CreateRequestAsync(alice, bob);

        await Assert.ThrowsAsync<DbUpdateException>(
            () => CreateRequestAsync(bob, alice));
    }

    [Fact]
    public async Task FriendRequest_RejectedRequest_PreservedForCooldown()
    {
        SkipIfNoDatabase();
        var alice = await CreateAccountAsync($"{_tag}_j");
        var bob = await CreateAccountAsync($"{_tag}_k");

        var reviewedAt = DateTimeOffset.UtcNow.AddMinutes(-30);
        var rejected = await CreateRequestAsync(alice, bob, status: "REJECTED", reviewedAt: reviewedAt);

        // A rejected request stays in the table (24h cooldown is an
        // application-level rule reading reviewed_at).
        await using var context = _factory.CreateDbContext();
        var stored = await context.FriendRequests.SingleAsync(fr => fr.Id == rejected.Id);
        Assert.Equal("REJECTED", stored.Status);
        // timestamptz stores microsecond precision; compare with tolerance.
        Assert.True(Math.Abs((stored.ReviewedAt!.Value - reviewedAt).TotalMilliseconds) < 1);

        // A new PENDING request for the same pair is allowed after the
        // old one left the PENDING state (partial index only covers
        // PENDING rows); cooldown enforcement is application logic.
        var retry = await CreateRequestAsync(alice, bob);
        Assert.NotEqual(rejected.Id, retry.Id);
    }

    [Fact]
    public async Task FriendRequest_ReviewFields_Persist()
    {
        SkipIfNoDatabase();
        var alice = await CreateAccountAsync($"{_tag}_l");
        var bob = await CreateAccountAsync($"{_tag}_m");

        var reviewedAt = DateTimeOffset.UtcNow.AddMinutes(-5);
        var accepted = await CreateRequestAsync(alice, bob, status: "ACCEPTED", reviewedAt: reviewedAt);

        await using var context = _factory.CreateDbContext();
        var stored = await context.FriendRequests.SingleAsync(fr => fr.Id == accepted.Id);
        Assert.Equal("ACCEPTED", stored.Status);
        Assert.NotNull(stored.ReviewedAt);
        Assert.True(stored.UpdatedAt >= stored.CreatedAt);
    }

    [Fact]
    public async Task FriendRequest_AccountFk_Restrict_PreventsAccountDeletion()
    {
        SkipIfNoDatabase();
        var alice = await CreateAccountAsync($"{_tag}_n");
        var bob = await CreateAccountAsync($"{_tag}_o");
        await CreateRequestAsync(alice, bob);

        await using var context = _factory.CreateDbContext();
        var account = await context.Accounts.SingleAsync(a => a.Id == bob);
        context.Accounts.Remove(account);
        await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
    }

    // ---- friendships ----

    [Fact]
    public async Task Friendship_CanonicalPair_Succeeds()
    {
        SkipIfNoDatabase();
        var alice = await CreateAccountAsync($"{_tag}_p");
        var bob = await CreateAccountAsync($"{_tag}_q");

        await using var context = _factory.CreateDbContext();
        context.Friendships.Add(new FriendshipEntity
        {
            UserId1 = Math.Min(alice, bob),
            UserId2 = Math.Max(alice, bob),
            CreatedAt = DateTimeOffset.UtcNow
        });
        await context.SaveChangesAsync();

        var stored = await context.Friendships.SingleAsync(
            f => f.UserId1 == Math.Min(alice, bob) && f.UserId2 == Math.Max(alice, bob));
        Assert.True(stored.UserId1 < stored.UserId2);
    }

    [Fact]
    public async Task Friendship_NonCanonicalOrder_Rejected()
    {
        SkipIfNoDatabase();
        var alice = await CreateAccountAsync($"{_tag}_r");
        var bob = await CreateAccountAsync($"{_tag}_s");

        // user_id_1 > user_id_2 violates CK_friendships_canonical.
        await using var context = _factory.CreateDbContext();
        context.Friendships.Add(new FriendshipEntity
        {
            UserId1 = Math.Max(alice, bob),
            UserId2 = Math.Min(alice, bob),
            CreatedAt = DateTimeOffset.UtcNow
        });

        await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
    }

    [Fact]
    public async Task Friendship_SelfFriendship_Rejected()
    {
        SkipIfNoDatabase();
        var alice = await CreateAccountAsync($"{_tag}_t");

        // user_id_1 = user_id_2 violates CK_friendships_canonical.
        await using var context = _factory.CreateDbContext();
        context.Friendships.Add(new FriendshipEntity
        {
            UserId1 = alice,
            UserId2 = alice,
            CreatedAt = DateTimeOffset.UtcNow
        });

        await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
    }

    [Fact]
    public async Task Friendship_DuplicatePair_RejectedByCompositePk()
    {
        SkipIfNoDatabase();
        var alice = await CreateAccountAsync($"{_tag}_u");
        var bob = await CreateAccountAsync($"{_tag}_v");

        await using var context = _factory.CreateDbContext();
        context.Friendships.Add(new FriendshipEntity
        {
            UserId1 = Math.Min(alice, bob),
            UserId2 = Math.Max(alice, bob),
            CreatedAt = DateTimeOffset.UtcNow
        });
        await context.SaveChangesAsync();

        await using var context2 = _factory.CreateDbContext();
        context2.Friendships.Add(new FriendshipEntity
        {
            UserId1 = Math.Min(alice, bob),
            UserId2 = Math.Max(alice, bob),
            CreatedAt = DateTimeOffset.UtcNow
        });

        await Assert.ThrowsAsync<DbUpdateException>(() => context2.SaveChangesAsync());
    }

    // ---- blocked_users ----

    [Fact]
    public async Task Block_Directional_Succeeds()
    {
        SkipIfNoDatabase();
        var alice = await CreateAccountAsync($"{_tag}_w");
        var bob = await CreateAccountAsync($"{_tag}_x");

        await using var context = _factory.CreateDbContext();
        context.BlockedUsers.Add(new BlockedUserEntity
        {
            BlockerId = alice,
            BlockedId = bob,
            CreatedAt = DateTimeOffset.UtcNow
        });
        await context.SaveChangesAsync();

        var stored = await context.BlockedUsers.SingleAsync(
            b => b.BlockerId == alice && b.BlockedId == bob);
        Assert.Equal(alice, stored.BlockerId);
        Assert.Equal(bob, stored.BlockedId);
    }

    [Fact]
    public async Task Block_ReverseDirection_IsSeparateRow()
    {
        SkipIfNoDatabase();
        var alice = await CreateAccountAsync($"{_tag}_y");
        var bob = await CreateAccountAsync($"{_tag}_z");

        // Blocking is directional: a→b and b→a are independent rows.
        await using var context = _factory.CreateDbContext();
        context.BlockedUsers.Add(new BlockedUserEntity
        {
            BlockerId = alice, BlockedId = bob, CreatedAt = DateTimeOffset.UtcNow
        });
        context.BlockedUsers.Add(new BlockedUserEntity
        {
            BlockerId = bob, BlockedId = alice, CreatedAt = DateTimeOffset.UtcNow
        });
        await context.SaveChangesAsync();

        var count = await context.BlockedUsers.CountAsync(b =>
            (b.BlockerId == alice && b.BlockedId == bob) ||
            (b.BlockerId == bob && b.BlockedId == alice));
        Assert.Equal(2, count);
    }

    [Fact]
    public async Task Block_SelfBlock_Rejected()
    {
        SkipIfNoDatabase();
        var alice = await CreateAccountAsync($"{_tag}_z2");

        await using var context = _factory.CreateDbContext();
        context.BlockedUsers.Add(new BlockedUserEntity
        {
            BlockerId = alice,
            BlockedId = alice,
            CreatedAt = DateTimeOffset.UtcNow
        });

        await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
    }

    [Fact]
    public async Task Block_DuplicateBlock_RejectedByCompositePk()
    {
        SkipIfNoDatabase();
        var alice = await CreateAccountAsync($"{_tag}_z3");
        var bob = await CreateAccountAsync($"{_tag}_z4");

        await using var context = _factory.CreateDbContext();
        context.BlockedUsers.Add(new BlockedUserEntity
        {
            BlockerId = alice, BlockedId = bob, CreatedAt = DateTimeOffset.UtcNow
        });
        await context.SaveChangesAsync();

        await using var context2 = _factory.CreateDbContext();
        context2.BlockedUsers.Add(new BlockedUserEntity
        {
            BlockerId = alice, BlockedId = bob, CreatedAt = DateTimeOffset.UtcNow
        });

        await Assert.ThrowsAsync<DbUpdateException>(() => context2.SaveChangesAsync());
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

        public Task<ChatDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(CreateDbContext());
    }

    private sealed class SkipException : Exception
    {
        public SkipException(string reason) : base(reason) { }
    }
}
