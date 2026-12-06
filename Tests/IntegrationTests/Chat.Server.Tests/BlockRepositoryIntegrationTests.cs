using Chat.Server.Core.Friends;
using Chat.Server.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Chat.Server.Tests;

/// <summary>
/// M4-T4 integration tests for the blocking operations of
/// <see cref="EfFriendRepository"/> against a real PostgreSQL database
/// (securechat_test). Covers the P0 business rules: valid block,
/// self-block, duplicate block (idempotency), directional blocking,
/// block-removes-friendship (atomic transaction), block preserves
/// accounts/profiles/messages, unblock, unblock by non-blocker,
/// concurrent block operations (composite-PK race), and the block
/// list. Skipped entirely when CHATAPP_TEST_DB is not set. Synthetic
/// data only; cleans up its own rows (FK-safe order).
/// </summary>
public sealed class BlockRepositoryIntegrationTests : IAsyncLifetime
{
    private const string EnvVar = "CHATAPP_TEST_DB";

    private readonly string? _connectionString =
        Environment.GetEnvironmentVariable(EnvVar);

    private BlockDbContextFactoryStub? _factory;
    private EfFriendRepository? _friends;

    // Unique prefix per test-class instance so concurrent xUnit
    // classes sharing the database never collide.
    private readonly string _tag = $"bk{Guid.NewGuid():N}"[..8];
    private readonly List<long> _accountIds = [];

    public Task InitializeAsync()
    {
        if (_connectionString is not null)
        {
            _factory = new BlockDbContextFactoryStub(_connectionString);
            _friends = new EfFriendRepository(_factory);
        }
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        if (_factory is null) return;

        // FK-safe cleanup: social tables first, then profiles/messages,
        // then accounts (same order as FriendRepositoryIntegrationTests).
        await using var context = await _factory.CreateDbContextAsync();
        var accountIds = _accountIds.ToList();

        await context.FriendRequests
            .Where(fr => accountIds.Contains(fr.SenderId) ||
                         accountIds.Contains(fr.ReceiverId))
            .ExecuteDeleteAsync();
        await context.Friendships
            .Where(f => accountIds.Contains(f.UserId1) ||
                        accountIds.Contains(f.UserId2))
            .ExecuteDeleteAsync();
        await context.BlockedUsers
            .Where(b => accountIds.Contains(b.BlockerId) ||
                        accountIds.Contains(b.BlockedId))
            .ExecuteDeleteAsync();
        await context.UserProfiles
            .Where(p => accountIds.Contains(p.UserId))
            .ExecuteDeleteAsync();
        await context.Messages
            .Where(m => accountIds.Contains(m.SenderAccountId))
            .ExecuteDeleteAsync();

        await context.Accounts
            .Where(a => accountIds.Contains(a.Id))
            .ExecuteDeleteAsync();
    }

    private void SkipIfNoDatabase()
    {
        if (_connectionString is null)
            throw new BlockSkipException(
                $"{EnvVar} not set; PostgreSQL integration tests skipped.");
    }

    private async Task<long> CreateAccountAsync(string suffix)
    {
        await using var context = await _factory!.CreateDbContextAsync();
        var account = new AccountEntity
        {
            Username = $"{_tag}_{suffix}",
            NormalizedUsername = $"{_tag}_{suffix}".ToUpperInvariant(),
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

    private async Task CreateFriendshipAsync(long userId1, long userId2)
    {
        await using var context = await _factory!.CreateDbContextAsync();
        context.Friendships.Add(new FriendshipEntity
        {
            UserId1 = Math.Min(userId1, userId2),
            UserId2 = Math.Max(userId1, userId2),
            CreatedAt = DateTimeOffset.UtcNow
        });
        await context.SaveChangesAsync();
    }

    private async Task<long> SeedMessageAsync(long senderId, string content)
    {
        await using var context = await _factory!.CreateDbContextAsync();
        var message = new MessageEntity
        {
            SenderAccountId = senderId,
            Content = content,
            CreatedAt = DateTimeOffset.UtcNow,
            MessageType = "TEXT"
        };
        context.Messages.Add(message);
        await context.SaveChangesAsync();
        return message.Id;
    }

    // ------------------------------------------------------------------
    // Block
    // ------------------------------------------------------------------

    [Fact]
    public async Task Block_ValidUser_CreatesDirectionalRow()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("a");
        long bob = await CreateAccountAsync("b");

        var status = await _friends!.BlockUserAsync(alice, bob);
        Assert.Equal(BlockUserStatus.Created, status);

        await using var context = await _factory!.CreateDbContextAsync();
        var row = await context.BlockedUsers.SingleAsync(b =>
            b.BlockerId == alice && b.BlockedId == bob);

        // Directional: only the alice → bob row exists; the reverse
        // direction is a separate, independent block (rule 3).
        Assert.False(await context.BlockedUsers.AnyAsync(b =>
            b.BlockerId == bob && b.BlockedId == alice));
    }

    [Fact]
    public async Task Block_Self_IsRejected()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("self");

        var status = await _friends!.BlockUserAsync(alice, alice);
        Assert.Equal(BlockUserStatus.SelfBlock, status);
    }

    [Fact]
    public async Task Block_UnknownTarget_IsTargetNotFound()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("u");

        var status = await _friends!.BlockUserAsync(alice, 999_999_999);
        Assert.Equal(BlockUserStatus.TargetNotFound, status);
    }

    [Fact]
    public async Task Block_Duplicate_IsIdempotent()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("d1");
        long bob = await CreateAccountAsync("d2");

        Assert.Equal(BlockUserStatus.Created,
            await _friends!.BlockUserAsync(alice, bob));

        // Second identical block: still success, still exactly one row.
        Assert.Equal(BlockUserStatus.Created,
            await _friends.BlockUserAsync(alice, bob));

        await using var context = await _factory!.CreateDbContextAsync();
        Assert.Equal(1, await context.BlockedUsers.CountAsync(b =>
            b.BlockerId == alice && b.BlockedId == bob));
    }

    [Fact]
    public async Task Block_Directionality_BlocksADoesNotBlockB()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("dir1");
        long bob = await CreateAccountAsync("dir2");

        // Alice blocks bob. Bob must NOT be considered blocked from
        // alice's perspective in reverse (rule 3): bob's own block
        // list is empty.
        Assert.Equal(BlockUserStatus.Created,
            await _friends!.BlockUserAsync(alice, bob));

        var bobBlocks = await _friends.ListBlockedUsersAsync(bob);
        Assert.Empty(bobBlocks);

        var aliceBlocks = await _friends.ListBlockedUsersAsync(alice);
        Assert.Single(aliceBlocks);
        Assert.Equal(bob, aliceBlocks[0].BlockedId);
    }

    [Fact]
    public async Task Block_RemovesFriendship_AndPreservesAccountsAndMessages()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("fr1");
        long bob = await CreateAccountAsync("fr2");

        await CreateFriendshipAsync(alice, bob);

        // Seed a message from alice so we can prove history survives.
        long messageId = await SeedMessageAsync(alice, "pre-block message");

        // Alice blocks bob — the friendship must be removed in the
        // same transaction (rule 4).
        Assert.Equal(BlockUserStatus.Created,
            await _friends!.BlockUserAsync(alice, bob));

        await using var verify = await _factory!.CreateDbContextAsync();

        // The friendship row is gone.
        long id1 = Math.Min(alice, bob);
        long id2 = Math.Max(alice, bob);
        Assert.False(await verify.Friendships.AnyAsync(
            f => f.UserId1 == id1 && f.UserId2 == id2));

        // The block row exists.
        Assert.True(await verify.BlockedUsers.AnyAsync(
            b => b.BlockerId == alice && b.BlockedId == bob));

        // Both accounts remain intact (rule 5).
        Assert.Equal(2, await verify.Accounts.CountAsync(
            a => a.Id == alice || a.Id == bob));

        // Message history remains intact (rule 5).
        var surviving = await verify.Messages.SingleAsync(m => m.Id == messageId);
        Assert.Equal("pre-block message", surviving.Content);
    }

    [Fact]
    public async Task Block_WithoutFriendship_IsNoOpForFriendships()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("nf1");
        long bob = await CreateAccountAsync("nf2");

        // No friendship exists; blocking must still succeed and must
        // not create or delete any friendship row.
        Assert.Equal(BlockUserStatus.Created,
            await _friends!.BlockUserAsync(alice, bob));

        await using var context = await _factory!.CreateDbContextAsync();

        // Scope to this test's accounts: concurrent xUnit classes
        // share the database and may hold unrelated friendships.
        long id1 = Math.Min(alice, bob);
        long id2 = Math.Max(alice, bob);
        Assert.False(await context.Friendships.AnyAsync(
            f => f.UserId1 == id1 && f.UserId2 == id2));
    }

    [Fact]
    public async Task Block_PreservesProfile()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("p1");
        long bob = await CreateAccountAsync("p2");

        await using (var context = await _factory!.CreateDbContextAsync())
        {
            context.UserProfiles.Add(new UserProfileEntity
            {
                UserId = bob,
                DisplayName = "Bob Display",
                Bio = "public bio",
                UpdatedAt = DateTimeOffset.UtcNow
            });
            await context.SaveChangesAsync();
        }

        Assert.Equal(BlockUserStatus.Created,
            await _friends!.BlockUserAsync(alice, bob));

        await using var verify = await _factory.CreateDbContextAsync();
        var profile = await verify.UserProfiles.SingleAsync(p => p.UserId == bob);
        Assert.Equal("Bob Display", profile.DisplayName);
    }

    // ------------------------------------------------------------------
    // Unblock
    // ------------------------------------------------------------------

    [Fact]
    public async Task Unblock_ByBlocker_Succeeds()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("ub1");
        long bob = await CreateAccountAsync("ub2");

        Assert.Equal(BlockUserStatus.Created,
            await _friends!.BlockUserAsync(alice, bob));

        Assert.Equal(UnblockUserStatus.Success,
            await _friends.UnblockUserAsync(alice, bob));

        await using var context = await _factory!.CreateDbContextAsync();
        Assert.False(await context.BlockedUsers.AnyAsync(b =>
            b.BlockerId == alice && b.BlockedId == bob));
    }

    [Fact]
    public async Task Unblock_ByNonBlocker_IsRejected()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("ub3");
        long bob = await CreateAccountAsync("ub4");
        long carol = await CreateAccountAsync("ub5");

        // Alice blocks bob. Carol (a third party) must not be able to
        // unblock bob "for" alice (rule 8): the directional lookup
        // finds no carol → bob row.
        Assert.Equal(BlockUserStatus.Created,
            await _friends!.BlockUserAsync(alice, bob));

        Assert.Equal(UnblockUserStatus.NotFound,
            await _friends.UnblockUserAsync(carol, bob));

        // The original block is untouched.
        await using var context = await _factory!.CreateDbContextAsync();
        Assert.True(await context.BlockedUsers.AnyAsync(b =>
            b.BlockerId == alice && b.BlockedId == bob));
    }

    [Fact]
    public async Task Unblock_ReverseDirection_IsRejected()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("ub6");
        long bob = await CreateAccountAsync("ub7");

        // Alice blocks bob. Bob cannot "unblock himself" — only the
        // blocker may unblock (rule 8).
        Assert.Equal(BlockUserStatus.Created,
            await _friends!.BlockUserAsync(alice, bob));

        Assert.Equal(UnblockUserStatus.NotFound,
            await _friends.UnblockUserAsync(bob, alice));

        await using var context = await _factory!.CreateDbContextAsync();
        Assert.True(await context.BlockedUsers.AnyAsync(b =>
            b.BlockerId == alice && b.BlockedId == bob));
    }

    [Fact]
    public async Task Unblock_NotBlocked_IsNotFound()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("ub8");
        long bob = await CreateAccountAsync("ub9");

        Assert.Equal(UnblockUserStatus.NotFound,
            await _friends!.UnblockUserAsync(alice, bob));
    }

    [Fact]
    public async Task Unblock_Self_IsNotFound()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("ub10");

        Assert.Equal(UnblockUserStatus.NotFound,
            await _friends!.UnblockUserAsync(alice, alice));
    }

    [Fact]
    public async Task Unblock_DoesNotRestoreFriendship()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("ub11");
        long bob = await CreateAccountAsync("ub12");

        await CreateFriendshipAsync(alice, bob);
        Assert.Equal(BlockUserStatus.Created,
            await _friends!.BlockUserAsync(alice, bob));

        // Unblock removes only the block row; the friendship is NOT
        // restored (re-friending requires a new friend request).
        Assert.Equal(UnblockUserStatus.Success,
            await _friends.UnblockUserAsync(alice, bob));

        await using var context = await _factory!.CreateDbContextAsync();
        long id1 = Math.Min(alice, bob);
        long id2 = Math.Max(alice, bob);
        Assert.False(await context.Friendships.AnyAsync(
            f => f.UserId1 == id1 && f.UserId2 == id2));
    }

    [Fact]
    public async Task Unblock_AllowsNewFriendRequestAfterwards()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("ub13");
        long bob = await CreateAccountAsync("ub14");

        await CreateFriendshipAsync(alice, bob);
        Assert.Equal(BlockUserStatus.Created,
            await _friends!.BlockUserAsync(alice, bob));
        Assert.Equal(UnblockUserStatus.Success,
            await _friends.UnblockUserAsync(alice, bob));

        // After unblocking the pair can befriend again.
        Assert.Equal(
            FriendRequestSendStatus.Created,
            await _friends.SendRequestAsync(alice, bob));
    }

    // ------------------------------------------------------------------
    // Concurrency
    // ------------------------------------------------------------------

    [Fact]
    public async Task Block_ConcurrentIdenticalBlocks_BothSucceed_OneRow()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("cc1");
        long bob = await CreateAccountAsync("cc2");

        // Two concurrent identical blocks: the composite PK admits
        // exactly one row; the loser of the race is mapped to the
        // idempotent success outcome, never to silent data loss.
        var first = _friends!.BlockUserAsync(alice, bob);
        var second = _friends.BlockUserAsync(alice, bob);

        var results = await Task.WhenAll(first, second);
        Assert.All(results,
            r => Assert.Equal(BlockUserStatus.Created, r));

        await using var context = await _factory!.CreateDbContextAsync();
        Assert.Equal(1, await context.BlockedUsers.CountAsync(b =>
            b.BlockerId == alice && b.BlockedId == bob));
    }

    // ------------------------------------------------------------------
    // Transaction rollback (M4-T4 final verification, Part 1)
    // ------------------------------------------------------------------

    [Fact]
    public async Task Block_RollsBackCompletely_WhenFriendshipDeleteFails()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("rb1");
        long bob = await CreateAccountAsync("rb2");

        await CreateFriendshipAsync(alice, bob);

        // Install a temporary trigger that makes the DELETE of THIS
        // test's friendship row fail. This simulates a storage
        // failure AFTER the block insert inside the BlockUserAsync
        // transaction: the block row is written first, then the
        // friendship delete raises, so the whole transaction must
        // roll back.
        //
        // ISOLATION: the trigger is scoped with a WHEN clause to the
        // exact canonical (id1, id2) pair owned by this test, so
        // concurrent xUnit classes deleting their own friendship
        // rows are never affected (the trigger fires only for this
        // pair). Trigger and function names are unique per test run
        // to avoid collisions between parallel runs.
        long id1 = Math.Min(alice, bob);
        long id2 = Math.Max(alice, bob);
        string probeId = Guid.NewGuid().ToString("N")[..12];
        string triggerName = $"trg_m4t4_{probeId}";
        string functionName = $"fn_m4t4_{probeId}";
        await using (var setup = await _factory!.CreateDbContextAsync())
        {
            await setup.Database.ExecuteSqlRawAsync($@"
                CREATE OR REPLACE FUNCTION {functionName}() RETURNS trigger AS $$
                BEGIN
                    RAISE EXCEPTION 'm4t4 rollback probe: friendship delete blocked';
                END;
                $$ LANGUAGE plpgsql;
                DROP TRIGGER IF EXISTS {triggerName} ON friendships;
                CREATE TRIGGER {triggerName}
                    BEFORE DELETE ON friendships
                    FOR EACH ROW
                    WHEN (OLD.user_id_1 = {id1} AND OLD.user_id_2 = {id2})
                    EXECUTE FUNCTION {functionName}();");
        }

        try
        {
            // Act: the block must NOT be reported as success — the
            // friendship delete fails inside the transaction.
            await Assert.ThrowsAnyAsync<Exception>(
                () => _friends!.BlockUserAsync(alice, bob));
        }
        finally
        {
            // Remove the probe trigger no matter what happened.
            await using var teardown =
                await _factory.CreateDbContextAsync();
            await teardown.Database.ExecuteSqlRawAsync($@"
                DROP TRIGGER IF EXISTS {triggerName} ON friendships;
                DROP FUNCTION IF EXISTS {functionName}();");
        }

        // Assert — all three invariants, each in a fresh context:
        await using var verify = await _factory.CreateDbContextAsync();

        // 1. No partial block row remains (the insert was rolled back).
        Assert.False(await verify.BlockedUsers.AnyAsync(b =>
            b.BlockerId == alice && b.BlockedId == bob));

        // 2. The existing friendship remains intact (the delete was
        //    rolled back).
        Assert.True(await verify.Friendships.AnyAsync(
            f => f.UserId1 == id1 && f.UserId2 == id2));

        // 3. Both accounts remain intact (rule 5 — nothing else was
        //    touched by the rollback).
        Assert.Equal(2, await verify.Accounts.CountAsync(
            a => a.Id == alice || a.Id == bob));
    }

    [Fact]
    public async Task Block_SucceedsAfterRollbackScenario_WhenTriggerRemoved()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("rb3");
        long bob = await CreateAccountAsync("rb4");

        await CreateFriendshipAsync(alice, bob);

        // Regression guard for the probe above: with no trigger, the
        // same block succeeds and removes the friendship — proving
        // the rollback test failed for the RIGHT reason (the trigger),
        // not because blocking is broken.
        Assert.Equal(BlockUserStatus.Created,
            await _friends!.BlockUserAsync(alice, bob));

        await using var context = await _factory!.CreateDbContextAsync();
        long id1 = Math.Min(alice, bob);
        long id2 = Math.Max(alice, bob);
        Assert.True(await context.BlockedUsers.AnyAsync(
            b => b.BlockerId == alice && b.BlockedId == bob));
        Assert.False(await context.Friendships.AnyAsync(
            f => f.UserId1 == id1 && f.UserId2 == id2));
    }

    // ------------------------------------------------------------------
    // List
    // ------------------------------------------------------------------

    [Fact]
    public async Task ListBlocked_ReturnsOwnBlocksOnly_WithPublicData()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("l1");
        long bob = await CreateAccountAsync("l2");
        long carol = await CreateAccountAsync("l3");

        await using (var context = await _factory!.CreateDbContextAsync())
        {
            context.UserProfiles.Add(new UserProfileEntity
            {
                UserId = bob,
                DisplayName = "Bob Display",
                UpdatedAt = DateTimeOffset.UtcNow
            });
            await context.SaveChangesAsync();
        }

        Assert.Equal(BlockUserStatus.Created,
            await _friends!.BlockUserAsync(alice, bob));
        Assert.Equal(BlockUserStatus.Created,
            await _friends.BlockUserAsync(alice, carol));

        var blocked = await _friends.ListBlockedUsersAsync(alice);
        Assert.Equal(2, blocked.Count);
        Assert.Equal(bob, blocked[0].BlockedId);
        Assert.Equal("Bob Display", blocked[0].DisplayName);

        // Carol's list is empty — she blocked nobody (rule 3).
        Assert.Empty(await _friends.ListBlockedUsersAsync(carol));
    }

    [Fact]
    public async Task ListBlocked_Empty_WhenNoBlocks()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("l4");

        Assert.Empty(await _friends!.ListBlockedUsersAsync(alice));
    }

    private sealed class BlockSkipException : Exception
    {
        public BlockSkipException(string reason) : base(reason) { }
    }

    private sealed class BlockDbContextFactoryStub : IDbContextFactory<ChatDbContext>
    {
        private readonly string _cs;
        public BlockDbContextFactoryStub(string cs) => _cs = cs;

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
