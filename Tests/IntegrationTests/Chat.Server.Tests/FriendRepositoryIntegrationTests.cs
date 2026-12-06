using Chat.Server.Core.Friends;
using Chat.Server.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Chat.Server.Tests;

/// <summary>
/// M4-T2 integration tests for EfFriendRepository against a real
/// PostgreSQL database (securechat_test). Covers the P0 business
/// rules: valid send, self-request, duplicate pending, reverse
/// pending, accept by receiver, reject by receiver, unauthorized
/// accept/reject, 24-hour cooldown, transaction rollback (atomic
/// accept), concurrent requests (expression-index race), RequestId
/// correlation is handler-level (see FriendHandlerTests) and
/// dispatcher routing is covered by MessageDispatcherRoutingTests.
/// Skipped entirely when CHATAPP_TEST_DB is not set. Synthetic data
/// only; cleans up its own rows (FK-safe order).
/// </summary>
public sealed class FriendRepositoryIntegrationTests : IAsyncLifetime
{
    private const string EnvVar = "CHATAPP_TEST_DB";

    private readonly string? _connectionString =
        Environment.GetEnvironmentVariable(EnvVar);

    private DbContextFactoryStub? _factory;
    private EfFriendRepository? _friends;

    // Unique prefix per test-class instance so concurrent xUnit
    // classes sharing the database never collide.
    private readonly string _tag = $"fr{Guid.NewGuid():N}"[..8];
    private readonly List<long> _accountIds = [];

    public Task InitializeAsync()
    {
        if (_connectionString is not null)
        {
            _factory = new DbContextFactoryStub(_connectionString);
            _friends = new EfFriendRepository(_factory);
        }

        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        if (_factory is null)
            return;

        // FK-safe cleanup: social tables first, then profiles/messages
        // (M4-T3 tests seed these), then accounts.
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
            throw new SkipException(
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

    // ------------------------------------------------------------------
    // Send
    // ------------------------------------------------------------------

    [Fact]
    public async Task Send_ValidRequest_CreatesPendingRow()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("a");
        long bob = await CreateAccountAsync("b");

        var status = await _friends!.SendRequestAsync(alice, bob);

        Assert.Equal(FriendRequestSendStatus.Created, status);

        await using var context = await _factory!.CreateDbContextAsync();
        var row = await context.FriendRequests
            .SingleAsync(fr => fr.SenderId == alice && fr.ReceiverId == bob);

        Assert.Equal("PENDING", row.Status);
        Assert.Null(row.ReviewedAt);
    }

    [Fact]
    public async Task Send_SelfRequest_IsRejected()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("self");

        var status = await _friends!.SendRequestAsync(alice, alice);

        Assert.Equal(FriendRequestSendStatus.SelfRequest, status);
    }

    [Fact]
    public async Task Send_DuplicatePendingSameDirection_IsRejected()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("d1");
        long bob = await CreateAccountAsync("d2");

        Assert.Equal(
            FriendRequestSendStatus.Created,
            await _friends!.SendRequestAsync(alice, bob));
        Assert.Equal(
            FriendRequestSendStatus.DuplicatePending,
            await _friends.SendRequestAsync(alice, bob));
    }

    [Fact]
    public async Task Send_ReversePending_IsRejected_NoAutoAccept()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("r1");
        long bob = await CreateAccountAsync("r2");

        // alice → bob is PENDING; bob → alice must be rejected (the
        // receiver must explicitly accept — never auto-accept).
        Assert.Equal(
            FriendRequestSendStatus.Created,
            await _friends!.SendRequestAsync(alice, bob));
        Assert.Equal(
            FriendRequestSendStatus.DuplicatePending,
            await _friends.SendRequestAsync(bob, alice));

        // And no friendship was created by the reverse attempt.
        Assert.False(await _friends.AreFriendsAsync(alice, bob));
    }

    [Fact]
    public async Task Send_AfterAccept_IsRejected_AlreadyFriends()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("f1");
        long bob = await CreateAccountAsync("f2");

        long requestId = await SendPendingAsync(alice, bob);
        Assert.Equal(
            FriendRequestRespondStatus.Success,
            await _friends!.AcceptRequestAsync(requestId, bob));

        Assert.Equal(
            FriendRequestSendStatus.AlreadyFriends,
            await _friends.SendRequestAsync(alice, bob));
    }

    [Fact]
    public async Task Send_AfterReject_WithinCooldown_IsRejected()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("c1");
        long bob = await CreateAccountAsync("c2");

        long requestId = await SendPendingAsync(alice, bob);
        Assert.Equal(
            FriendRequestRespondStatus.Success,
            await _friends!.RejectRequestAsync(requestId, bob));

        // Rejection was moments ago → inside the 24-hour cooldown.
        Assert.Equal(
            FriendRequestSendStatus.Cooldown,
            await _friends.SendRequestAsync(alice, bob));
    }

    [Fact]
    public async Task Send_AfterCooldownExpired_IsAllowed()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("c3");
        long bob = await CreateAccountAsync("c4");

        long requestId = await SendPendingAsync(alice, bob);
        Assert.Equal(
            FriendRequestRespondStatus.Success,
            await _friends!.RejectRequestAsync(requestId, bob));

        // Simulate the cooldown having elapsed by backdating the
        // rejection (synthetic test data only).
        await using var context = await _factory!.CreateDbContextAsync();
        var row = await context.FriendRequests.SingleAsync(
            fr => fr.Id == requestId);
        row.ReviewedAt = DateTimeOffset.UtcNow - TimeSpan.FromHours(25);
        await context.SaveChangesAsync();

        Assert.Equal(
            FriendRequestSendStatus.Created,
            await _friends.SendRequestAsync(alice, bob));
    }

    // ------------------------------------------------------------------
    // Respond — authorization
    // ------------------------------------------------------------------

    [Fact]
    public async Task Accept_ByReceiver_Succeeds_AndCreatesFriendship()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("acc1");
        long bob = await CreateAccountAsync("acc2");

        long requestId = await SendPendingAsync(alice, bob);

        Assert.Equal(
            FriendRequestRespondStatus.Success,
            await _friends!.AcceptRequestAsync(requestId, bob));
        Assert.True(await _friends.AreFriendsAsync(alice, bob));

        await using var context = await _factory!.CreateDbContextAsync();
        var row = await context.FriendRequests.SingleAsync(fr => fr.Id == requestId);
        Assert.Equal("ACCEPTED", row.Status);
        Assert.NotNull(row.ReviewedAt);

        // Canonical friendship pair: user_id_1 < user_id_2.
        var friendship = await context.Friendships.SingleAsync(
            f => f.UserId1 == Math.Min(alice, bob) &&
                 f.UserId2 == Math.Max(alice, bob));
        Assert.NotEqual(default, friendship.CreatedAt);
    }

    [Fact]
    public async Task Reject_ByReceiver_Succeeds_AndPreservesRow()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("rej1");
        long bob = await CreateAccountAsync("rej2");

        long requestId = await SendPendingAsync(alice, bob);

        Assert.Equal(
            FriendRequestRespondStatus.Success,
            await _friends!.RejectRequestAsync(requestId, bob));

        await using var context = await _factory!.CreateDbContextAsync();
        var row = await context.FriendRequests.SingleAsync(fr => fr.Id == requestId);
        Assert.Equal("REJECTED", row.Status);
        Assert.NotNull(row.ReviewedAt);

        // No friendship was created.
        Assert.False(await _friends.AreFriendsAsync(alice, bob));
    }

    [Fact]
    public async Task Accept_BySender_IsForbidden()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("for1");
        long bob = await CreateAccountAsync("for2");

        long requestId = await SendPendingAsync(alice, bob);

        // The SENDER (not the receiver) attempts to accept.
        Assert.Equal(
            FriendRequestRespondStatus.Forbidden,
            await _friends!.AcceptRequestAsync(requestId, alice));
        Assert.False(await _friends.AreFriendsAsync(alice, bob));
    }

    [Fact]
    public async Task Reject_ByThirdParty_IsForbidden()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("for3");
        long bob = await CreateAccountAsync("for4");
        long carol = await CreateAccountAsync("for5");

        long requestId = await SendPendingAsync(alice, bob);

        Assert.Equal(
            FriendRequestRespondStatus.Forbidden,
            await _friends!.RejectRequestAsync(requestId, carol));

        // The request is still PENDING.
        await using var context = await _factory!.CreateDbContextAsync();
        var row = await context.FriendRequests.SingleAsync(fr => fr.Id == requestId);
        Assert.Equal("PENDING", row.Status);
    }

    [Fact]
    public async Task Accept_UnknownRequestId_IsNotFound()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("nf");

        Assert.Equal(
            FriendRequestRespondStatus.NotFound,
            await _friends!.AcceptRequestAsync(999_999_999, alice));
    }

    [Fact]
    public async Task Accept_Twice_SecondIsNotPending()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("tw1");
        long bob = await CreateAccountAsync("tw2");

        long requestId = await SendPendingAsync(alice, bob);

        Assert.Equal(
            FriendRequestRespondStatus.Success,
            await _friends!.AcceptRequestAsync(requestId, bob));
        Assert.Equal(
            FriendRequestRespondStatus.NotPending,
            await _friends.AcceptRequestAsync(requestId, bob));
    }

    // ------------------------------------------------------------------
    // Transaction atomicity (requirement 6)
    // ------------------------------------------------------------------

    [Fact]
    public async Task Accept_RollsBackStatus_WhenFriendshipInsertFails()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("rb1");
        long bob = await CreateAccountAsync("rb2");

        long requestId = await SendPendingAsync(alice, bob);

        // Pre-create the canonical friendship row so the accept's
        // friendship INSERT violates the composite PK. The status
        // update and the insert share one transaction, so the status
        // must roll back to PENDING — proving atomicity.
        long id1 = Math.Min(alice, bob);
        long id2 = Math.Max(alice, bob);

        await using (var context = await _factory!.CreateDbContextAsync())
        {
            context.Friendships.Add(new FriendshipEntity
            {
                UserId1 = id1,
                UserId2 = id2,
                CreatedAt = DateTimeOffset.UtcNow
            });
            await context.SaveChangesAsync();
        }

        Assert.Equal(
            FriendRequestRespondStatus.AlreadyFriends,
            await _friends!.AcceptRequestAsync(requestId, bob));

        // The request status must NOT have been changed.
        await using var verify = await _factory.CreateDbContextAsync();
        var row = await verify.FriendRequests.SingleAsync(fr => fr.Id == requestId);
        Assert.Equal("PENDING", row.Status);
        Assert.Null(row.ReviewedAt);
    }

    // ------------------------------------------------------------------
    // Concurrency (requirement 7)
    // ------------------------------------------------------------------

    [Fact]
    public async Task Send_ConcurrentRequests_OnlyOneSucceeds()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("cc1");
        long bob = await CreateAccountAsync("cc2");

        // Two simultaneous sends for the same unordered pair: the
        // expression index UX_friend_requests_pending_pair lets at
        // most one PENDING row exist; the loser maps to
        // ConcurrencyConflict (never silent data loss).
        var first = _friends!.SendRequestAsync(alice, bob);
        var second = _friends.SendRequestAsync(alice, bob);
        var results = await Task.WhenAll(first, second);

        Assert.Contains(results, s => s == FriendRequestSendStatus.Created);
        Assert.Contains(results, s =>
            s is FriendRequestSendStatus.DuplicatePending
                or FriendRequestSendStatus.ConcurrencyConflict);

        await using var context = await _factory!.CreateDbContextAsync();
        int pendingCount = await context.FriendRequests
            .CountAsync(fr =>
                fr.Status == "PENDING" &&
                ((fr.SenderId == alice && fr.ReceiverId == bob) ||
                 (fr.SenderId == bob && fr.ReceiverId == alice)));
        Assert.Equal(1, pendingCount);
    }

    [Fact]
    public async Task Send_ConcurrentReverseRequests_OnlyOneSucceeds()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("cc3");
        long bob = await CreateAccountAsync("cc4");

        // Opposite directions race to the same expression-index tuple.
        var first = _friends!.SendRequestAsync(alice, bob);
        var second = _friends.SendRequestAsync(bob, alice);
        var results = await Task.WhenAll(first, second);

        Assert.Contains(results, s => s == FriendRequestSendStatus.Created);
        Assert.Contains(results, s =>
            s is FriendRequestSendStatus.DuplicatePending
                or FriendRequestSendStatus.ConcurrencyConflict);
    }

    // ------------------------------------------------------------------
    // List
    // ------------------------------------------------------------------

    [Fact]
    public async Task ListIncoming_ReturnsOnlyOwnPending_OldestFirst()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("li1");
        long bob = await CreateAccountAsync("li2");
        long carol = await CreateAccountAsync("li3");
        long dave = await CreateAccountAsync("li4");

        long fromBob = await SendPendingAsync(bob, alice);
        await Task.Delay(50); // ensure distinct created_at ordering
        long fromCarol = await SendPendingAsync(carol, alice);
        // alice's OUTGOING request to a fourth user must not appear
        // in her incoming list (a request to bob would collide with
        // bob's pending reverse request — correct rule-4 behavior).
        _ = await SendPendingAsync(alice, dave);

        var incoming = await _friends!.ListIncomingAsync(alice);

        // Only bob's and carol's requests — not alice's own outgoing.
        Assert.Equal(2, incoming.Count);
        Assert.Equal(fromBob, incoming[0].RequestId);
        Assert.Equal(fromCarol, incoming[1].RequestId);
        Assert.EndsWith("li2", incoming[0].SenderUsername);
        Assert.EndsWith("li3", incoming[1].SenderUsername);
    }

    // ------------------------------------------------------------------
    // M4-T3: friend list & remove
    // ------------------------------------------------------------------

    /// <summary>Creates a canonical friendship row directly.</summary>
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

    [Fact]
    public async Task ListFriends_Bidirectional_VisibleToBothParticipants()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("fl1");
        long bob = await CreateAccountAsync("fl2");

        await CreateFriendshipAsync(alice, bob);

        // Both participants see the same single friendship.
        var aliceFriends = await _friends!.ListFriendsAsync(alice);
        var bobFriends = await _friends.ListFriendsAsync(bob);

        Assert.Single(aliceFriends);
        Assert.Single(bobFriends);
        Assert.Equal(bob, aliceFriends[0].FriendId);
        Assert.Equal(alice, bobFriends[0].FriendId);
    }

    [Fact]
    public async Task ListFriends_NoDuplicates_WithMultipleFriends()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("fl3");
        long bob = await CreateAccountAsync("fl4");
        long carol = await CreateAccountAsync("fl5");

        await CreateFriendshipAsync(alice, bob);
        await CreateFriendshipAsync(alice, carol);

        var friends = await _friends!.ListFriendsAsync(alice);

        Assert.Equal(2, friends.Count);
        Assert.Equal(2, friends.Select(f => f.FriendId).Distinct().Count());
    }

    [Fact]
    public async Task ListFriends_IncludesPublicProfileData()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("fl6");
        long bob = await CreateAccountAsync("fl7");

        // Give bob a display name and avatar reference.
        await using (var context = await _factory!.CreateDbContextAsync())
        {
            context.UserProfiles.Add(new UserProfileEntity
            {
                UserId = bob,
                DisplayName = $"{_tag} Bob Display",
                AvatarPath = "avatars/bob.png",
                UpdatedAt = DateTimeOffset.UtcNow
            });
            await context.SaveChangesAsync();
        }

        await CreateFriendshipAsync(alice, bob);

        var friends = await _friends!.ListFriendsAsync(alice);

        Assert.Single(friends);
        Assert.EndsWith("fl7", friends[0].Username);
        Assert.Equal($"{_tag} Bob Display", friends[0].DisplayName);
        Assert.Equal("avatars/bob.png", friends[0].AvatarPath);
    }

    [Fact]
    public async Task ListFriends_Empty_WhenNoFriendships()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("fl8");

        var friends = await _friends!.ListFriendsAsync(alice);

        Assert.Empty(friends);
    }

    [Fact]
    public async Task RemoveFriend_ByParticipant_DeletesRow_KeepsAccountsAndMessages()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("fr1");
        long bob = await CreateAccountAsync("fr2");

        await CreateFriendshipAsync(alice, bob);

        // Seed a message from alice so we can prove history survives.
        long messageId;
        await using (var context = await _factory!.CreateDbContextAsync())
        {
            var message = new MessageEntity
            {
                SenderAccountId = alice,
                Content = "pre-removal message",
                CreatedAt = DateTimeOffset.UtcNow,
                MessageType = "TEXT"
            };
            context.Messages.Add(message);
            await context.SaveChangesAsync();
            messageId = message.Id;
        }

        // Alice removes bob.
        bool removed = await _friends!.RemoveFriendAsync(alice, bob);
        Assert.True(removed);

        await using var verify = await _factory.CreateDbContextAsync();

        // The friendship row is gone.
        long id1 = Math.Min(alice, bob);
        long id2 = Math.Max(alice, bob);
        Assert.False(await verify.Friendships.AnyAsync(
            f => f.UserId1 == id1 && f.UserId2 == id2));

        // Both accounts remain intact.
        Assert.Equal(2, await verify.Accounts.CountAsync(
            a => a.Id == alice || a.Id == bob));

        // Message history remains intact.
        var surviving = await verify.Messages.SingleAsync(m => m.Id == messageId);
        Assert.Equal("pre-removal message", surviving.Content);
    }

    [Fact]
    public async Task RemoveFriend_ByOtherParticipant_AlsoSucceeds()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("fr3");
        long bob = await CreateAccountAsync("fr4");

        await CreateFriendshipAsync(alice, bob);

        // Bob (the other participant, canonical user_id_2) removes alice.
        bool removed = await _friends!.RemoveFriendAsync(bob, alice);
        Assert.True(removed);

        await using var verify = await _factory.CreateDbContextAsync();
        long id1 = Math.Min(alice, bob);
        long id2 = Math.Max(alice, bob);
        Assert.False(await verify.Friendships.AnyAsync(
            f => f.UserId1 == id1 && f.UserId2 == id2));
    }

    [Fact]
    public async Task RemoveFriend_NonParticipant_IsRejected()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("fr5");
        long bob = await CreateAccountAsync("fr6");
        long carol = await CreateAccountAsync("fr7");

        await CreateFriendshipAsync(alice, bob);

        // Carol is not part of the alice-bob friendship: her remove
        // attempt must not delete anything.
        bool removed = await _friends!.RemoveFriendAsync(carol, bob);
        Assert.False(removed);

        await using var verify = await _factory.CreateDbContextAsync();
        long id1 = Math.Min(alice, bob);
        long id2 = Math.Max(alice, bob);
        Assert.True(await verify.Friendships.AnyAsync(
            f => f.UserId1 == id1 && f.UserId2 == id2));
    }

    [Fact]
    public async Task RemoveFriend_NotFriends_IsRejected()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("fr8");
        long bob = await CreateAccountAsync("fr9");

        bool removed = await _friends!.RemoveFriendAsync(alice, bob);
        Assert.False(removed);
    }

    [Fact]
    public async Task RemoveFriend_Self_IsRejected()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("fr10");

        bool removed = await _friends!.RemoveFriendAsync(alice, alice);
        Assert.False(removed);
    }

    [Fact]
    public async Task RemoveFriend_AllowsNewRequestAfterwards()
    {
        SkipIfNoDatabase();
        long alice = await CreateAccountAsync("fr11");
        long bob = await CreateAccountAsync("fr12");

        await CreateFriendshipAsync(alice, bob);
        Assert.True(await _friends!.RemoveFriendAsync(alice, bob));

        // After removal the pair can befriend again (no cooldown —
        // cooldown applies to REJECTED requests, not removals).
        Assert.Equal(
            FriendRequestSendStatus.Created,
            await _friends.SendRequestAsync(alice, bob));
    }

    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    private async Task<long> SendPendingAsync(long senderId, long receiverId)
    {
        Assert.Equal(
            FriendRequestSendStatus.Created,
            await _friends!.SendRequestAsync(senderId, receiverId));

        await using var context = await _factory!.CreateDbContextAsync();
        var row = await context.FriendRequests.SingleAsync(fr =>
            fr.SenderId == senderId &&
            fr.ReceiverId == receiverId &&
            fr.Status == "PENDING");
        return row.Id;
    }

    private sealed class SkipException : Exception
    {
        public SkipException(string reason) : base(reason) { }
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
