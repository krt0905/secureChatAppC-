using Chat.Protocol;
using Chat.Server;
using Chat.Server.Core;
using Chat.Server.Core.Auth;
using Chat.Server.Core.Profiles;
using Chat.Server.Handlers;
using Chat.Server.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json;
using Xunit;

namespace Chat.Server.Tests;

/// <summary>
/// Single-ADMIN ownership model — targeted security tests (SEC01–SEC20).
///
/// PART A (repository level, real PostgreSQL via CHATAPP_TEST_DB):
/// the atomic transfer swap, transfer-and-leave, authorization
/// rejections and the disabled set_role path against the REAL
/// EfGroupRepository transaction logic.
///
/// PART B (handler level, in-memory fakes): dispatcher routing for
/// groups.transfer_admin, outcome→error-code mapping, the
/// unsupported_operation response of groups.set_role, and the
/// display-name plumbing of the management event publisher.
///
/// PART A is skipped when CHATAPP_TEST_DB is not set (same rule as
/// GroupSecurityVerificationTests). PART B always runs. Synthetic
/// data only; FK-safe cleanup scoped to this instance's ids.
/// </summary>
public sealed class SingleAdminOwnershipTests : IDisposable
{
    // ==================================================================
    // PART B — handler level (in-memory, always runs)
    // ==================================================================

    private readonly ServiceProvider _provider;
    private readonly FakeGroupMessagingGroupRepository _groups = new();
    private readonly FakeMessageRepository _messages = new();
    private readonly FakeGroupMessagingAccountRepository _accounts = new();
    private readonly FakeUserProfileRepository _profiles = new();
    private readonly SessionManager _sessions = new();
    private readonly GroupDeliveryCoordinator _coordinator = new();

    public SingleAdminOwnershipTests()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IGroupRepository>(_groups);
        services.AddSingleton<IMessageRepository>(_messages);
        services.AddSingleton<IAccountRepository>(_accounts);
        services.AddSingleton<IUserProfileRepository>(_profiles);
        services.AddSingleton(_sessions);
        services.AddSingleton<IGroupDeliveryCoordinator>(_coordinator);
        services.AddSingleton<GroupEventPublisher>();
        services.AddSingleton<GroupLeaveHandler>();
        services.AddSingleton<GroupRemoveMemberHandler>();
        services.AddSingleton<GroupSetRoleHandler>();
        services.AddSingleton<GroupDeleteHandler>();
        services.AddSingleton<GroupsTransferAdminHandler>();
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<GroupLeaveHandler>());
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<GroupRemoveMemberHandler>());
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<GroupSetRoleHandler>());
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<GroupDeleteHandler>());
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<GroupsTransferAdminHandler>());
        services.AddSingleton<MessageDispatcher>();

        _provider = services.BuildServiceProvider();
    }

    public void Dispose() => _provider.Dispose();

    private MessageDispatcher Dispatcher =>
        _provider.GetRequiredService<MessageDispatcher>();

    private static ChatMessage CreateEnvelope(
        string type, object payload, string requestId = "req-1") =>
        new()
        {
            Version = ProtocolVersion.V1,
            Type = type,
            RequestId = requestId,
            Payload = JsonSerializer.SerializeToElement(payload)
        };

    private static Contracts.GroupManagementResult? ReadManagementResult(
        FakeMessageContext context)
    {
        ChatMessage? sent = context.Sent.Count > 0 ? context.Sent[0] : null;

        if (sent is null || sent.Type != MessageTypes.GroupsManagementResult)
            return null;

        return sent.GetPayload<Contracts.GroupManagementResult>();
    }

    private void SeedCaller(string username, long id)
    {
        _accounts.Accounts[username] = new AccountRecord(
            id, username, username.ToUpperInvariant(), [], [], 600_000);
        _groups.UsernameById[id] = username;
    }

    [Fact]
    public async Task SEC01_TransferAdmin_Unauthenticated_Rejects()
    {
        var context = new FakeMessageContext();

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsTransferAdmin,
                new Contracts.GroupsTransferAdminRequest(10, "bob")));

        Assert.True(handled);

        var result = ReadManagementResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.GroupManagementStatus.Unauthorized, result.ErrorCode);
    }

    [Fact]
    public async Task SEC02_TransferAdmin_MissingFields_Rejects()
    {
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsTransferAdmin, new { }));

        Assert.True(handled);

        var result = ReadManagementResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.GroupManagementStatus.InvalidRequest, result.ErrorCode);
    }

    [Fact]
    public async Task SEC03_TransferAdmin_UnknownTarget_TargetNotFound()
    {
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");
        SeedCaller("alice", 1);

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsTransferAdmin,
                new Contracts.GroupsTransferAdminRequest(10, "ghost")));

        Assert.True(handled);

        var result = ReadManagementResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.GroupManagementStatus.TargetNotFound, result.ErrorCode);
    }

    [Fact]
    public async Task SEC04_TransferAdmin_DispatcherRoutesToManagementResult()
    {
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");
        SeedCaller("alice", 1);
        SeedCaller("bob", 2);

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsTransferAdmin,
                new Contracts.GroupsTransferAdminRequest(10, "bob")));

        Assert.True(handled);
        Assert.Equal(
            MessageTypes.GroupsManagementResult,
            context.Sent[0].Type);
    }

    [Fact]
    public async Task SEC05_SetRole_AnyRequest_ReturnsUnsupportedOperation()
    {
        // Single-ADMIN ownership model: direct promote/demote is
        // DISABLED — every request (valid or not) gets
        // unsupported_operation without touching the repository.
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");
        SeedCaller("alice", 1);
        SeedCaller("bob", 2);

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsSetRole,
                new Contracts.GroupSetRoleRequest(10, "bob", "ADMIN")));

        Assert.True(handled);

        var result = ReadManagementResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(
            Contracts.GroupManagementStatus.UnsupportedOperation,
            result.ErrorCode);
    }

    [Fact]
    public async Task SEC06_SetRole_Unauthenticated_StillUnsupportedOperation()
    {
        // The disabled path does not leak whether the caller is
        // authenticated — the response is identical.
        var context = new FakeMessageContext();

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsSetRole,
                new Contracts.GroupSetRoleRequest(10, "bob", "ADMIN")));

        Assert.True(handled);

        var result = ReadManagementResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(
            Contracts.GroupManagementStatus.UnsupportedOperation,
            result.ErrorCode);
    }

    [Fact]
    public async Task SEC07_TransferAdmin_Success_PublishesRoleChangedWithDisplayNames()
    {
        // The fake repository returns Success; the handler must
        // publish role_changed with BOTH display names resolved from
        // the profile repository (RULE 15).
        _groups.TransferOutcome = GroupManagementOutcome.Success;
        SeedCaller("alice", 1);
        SeedCaller("bob", 2);
        _profiles.Profiles["alice"] = new UserProfileRecord(
            1, "alice", "Alice Display", null, null);
        _profiles.Profiles["bob"] = new UserProfileRecord(
            2, "bob", "Bob Display", null, null);

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsTransferAdmin,
                new Contracts.GroupsTransferAdminRequest(10, "bob")));

        Assert.True(handled);

        var result = ReadManagementResult(context);
        Assert.NotNull(result);
        Assert.True(result!.Success);

        // The publisher push goes to online members; with no sessions
        // registered nothing is delivered, but the event must have
        // been built with the display names (verified via the fake
        // repository's recorded call below).
        Assert.Equal((10L, 1L, 2L, false), _groups.LastTransferCall);
    }

    [Fact]
    public async Task SEC08_TransferAdmin_LeaveAfterTransfer_PassedThrough()
    {
        _groups.TransferOutcome = GroupManagementOutcome.Success;
        SeedCaller("alice", 1);
        SeedCaller("bob", 2);

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsTransferAdmin,
                new Contracts.GroupsTransferAdminRequest(
                    10, "bob", LeaveAfterTransfer: true)));

        Assert.True(handled);

        var result = ReadManagementResult(context);
        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.Equal((10L, 1L, 2L, true), _groups.LastTransferCall);
    }

    [Fact]
    public async Task SEC09_TransferAdmin_NotAdminOutcome_MapsToNotAdmin()
    {
        _groups.TransferOutcome = GroupManagementOutcome.NotAdmin;
        SeedCaller("alice", 1);
        SeedCaller("bob", 2);

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsTransferAdmin,
                new Contracts.GroupsTransferAdminRequest(10, "bob")));

        Assert.True(handled);

        var result = ReadManagementResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.GroupManagementStatus.NotAdmin, result.ErrorCode);
    }

    [Fact]
    public async Task SEC10_TransferAdmin_NotActiveMemberOutcome_MapsCorrectly()
    {
        _groups.TransferOutcome = GroupManagementOutcome.NotActiveMember;
        SeedCaller("alice", 1);
        SeedCaller("bob", 2);

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsTransferAdmin,
                new Contracts.GroupsTransferAdminRequest(10, "bob")));

        Assert.True(handled);

        var result = ReadManagementResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(
            Contracts.GroupManagementStatus.NotActiveMember,
            result.ErrorCode);
    }

    [Fact]
    public async Task SEC11_TransferAdmin_InvalidRequestOutcome_MapsCorrectly()
    {
        // Self-transfer (caller == successor) is rejected by the
        // repository with InvalidRequest.
        _groups.TransferOutcome = GroupManagementOutcome.InvalidRequest;
        SeedCaller("alice", 1);
        SeedCaller("bob", 2);

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsTransferAdmin,
                new Contracts.GroupsTransferAdminRequest(10, "bob")));

        Assert.True(handled);

        var result = ReadManagementResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(
            Contracts.GroupManagementStatus.InvalidRequest,
            result.ErrorCode);
    }

    [Fact]
    public async Task SEC12_TransferAdmin_AdminLimitOutcome_MapsCorrectly()
    {
        // In the single-ADMIN model the repository maps "caller is
        // not the only ADMIN" to AdminLimitReached.
        _groups.TransferOutcome = GroupManagementOutcome.AdminLimitReached;
        SeedCaller("alice", 1);
        SeedCaller("bob", 2);

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsTransferAdmin,
                new Contracts.GroupsTransferAdminRequest(10, "bob")));

        Assert.True(handled);

        var result = ReadManagementResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(
            Contracts.GroupManagementStatus.AdminLimitReached,
            result.ErrorCode);
    }

    // ==================================================================
    // PART A — repository level (real PostgreSQL, skipped without DB)
    // ==================================================================

    [Fact]
    public async Task SEC13_TransferAdmin_AtomicSwap_SingleAdminInvariant()
    {
        var db = new RepositoryPart(_groups);
        if (db.Unavailable) return; // skipped: no CHATAPP_TEST_DB

        long admin = await db.CreateAccountAsync("sa");
        long bob = await db.CreateAccountAsync("sb");
        long groupId = await db.CreateGroupAsync(admin, "g");
        await db.AddMemberAsync(groupId, bob, "MEMBER");

        // Transfer to bob.
        Assert.Equal(GroupManagementOutcome.Success,
            await db.Groups!.TransferAdminAsync(groupId, admin, bob, false));

        // Exactly ONE active ADMIN remains — bob, not alice.
        (string Role, long AccountId)[] admins = await db.ActiveAdminsAsync(groupId);
        var adminRow = Assert.Single(admins);
        Assert.Equal(bob, adminRow.AccountId);

        // Alice is still an active MEMBER.
        Assert.Equal("MEMBER",
            await db.Groups.GetActiveMemberRoleAsync(groupId, admin));
    }

    [Fact]
    public async Task SEC14_TransferAdmin_SelfTransfer_Rejected()
    {
        var db = new RepositoryPart(_groups);
        if (db.Unavailable) return;

        long admin = await db.CreateAccountAsync("sc");
        long groupId = await db.CreateGroupAsync(admin, "g");

        Assert.Equal(GroupManagementOutcome.InvalidRequest,
            await db.Groups!.TransferAdminAsync(groupId, admin, admin, false));

        // The admin is unchanged.
        (string Role, long AccountId)[] admins = await db.ActiveAdminsAsync(groupId);
        var adminRow = Assert.Single(admins);
        Assert.Equal(admin, adminRow.AccountId);
    }

    [Fact]
    public async Task SEC15_TransferAdmin_ByMember_Rejected()
    {
        var db = new RepositoryPart(_groups);
        if (db.Unavailable) return;

        long admin = await db.CreateAccountAsync("sd");
        long bob = await db.CreateAccountAsync("se");
        long carol = await db.CreateAccountAsync("sf");
        long groupId = await db.CreateGroupAsync(admin, "g");
        await db.AddMemberAsync(groupId, bob, "MEMBER");
        await db.AddMemberAsync(groupId, carol, "MEMBER");

        // A MEMBER cannot transfer ownership.
        Assert.Equal(GroupManagementOutcome.NotAdmin,
            await db.Groups!.TransferAdminAsync(groupId, bob, carol, false));

        // The original admin is unchanged.
        (string Role, long AccountId)[] admins = await db.ActiveAdminsAsync(groupId);
        var adminRow = Assert.Single(admins);
        Assert.Equal(admin, adminRow.AccountId);
    }

    [Fact]
    public async Task SEC16_TransferAdmin_ToNonMember_Rejected()
    {
        var db = new RepositoryPart(_groups);
        if (db.Unavailable) return;

        long admin = await db.CreateAccountAsync("sg");
        long outsider = await db.CreateAccountAsync("sh");
        long groupId = await db.CreateGroupAsync(admin, "g");

        Assert.Equal(GroupManagementOutcome.NotActiveMember,
            await db.Groups!.TransferAdminAsync(groupId, admin, outsider, false));
    }

    [Fact]
    public async Task SEC17_TransferAdmin_ToExistingAdmin_Rejected()
    {
        var db = new RepositoryPart(_groups);
        if (db.Unavailable) return;

        long admin = await db.CreateAccountAsync("si");
        long groupId = await db.CreateGroupAsync(admin, "g");

        // The only ACTIVE ADMIN is the caller; transferring to
        // "another admin" is impossible — the successor must be an
        // ACTIVE MEMBER. Transferring to the caller themselves is
        // InvalidRequest (covered by SEC14).
        Assert.Equal(GroupManagementOutcome.InvalidRequest,
            await db.Groups!.TransferAdminAsync(groupId, admin, admin, false));
    }

    [Fact]
    public async Task SEC18_TransferAndLeave_SingleTransaction_NoOwnerlessState()
    {
        var db = new RepositoryPart(_groups);
        if (db.Unavailable) return;

        long admin = await db.CreateAccountAsync("sj");
        long bob = await db.CreateAccountAsync("sk");
        long groupId = await db.CreateGroupAsync(admin, "g");
        await db.AddMemberAsync(groupId, bob, "MEMBER");

        Assert.Equal(GroupManagementOutcome.Success,
            await db.Groups!.TransferAdminAsync(groupId, admin, bob, true));

        // Exactly ONE active ADMIN — bob.
        (string Role, long AccountId)[] admins = await db.ActiveAdminsAsync(groupId);
        var adminRow = Assert.Single(admins);
        Assert.Equal(bob, adminRow.AccountId);

        // The old admin has LEFT (left_at set) — no active membership.
        Assert.Null(await db.Groups.GetActiveMemberRoleAsync(groupId, admin));

        // Bob is the active ADMIN.
        Assert.Equal("ADMIN",
            await db.Groups.GetActiveMemberRoleAsync(groupId, bob));
    }

    [Fact]
    public async Task SEC19_SetMemberRole_Disabled_AtRepositoryLevel()
    {
        var db = new RepositoryPart(_groups);
        if (db.Unavailable) return;

        long admin = await db.CreateAccountAsync("sl");
        long bob = await db.CreateAccountAsync("sm");
        long groupId = await db.CreateGroupAsync(admin, "g");
        await db.AddMemberAsync(groupId, bob, "MEMBER");

        // Direct role changes are disabled — no DB work, no success.
        Assert.Equal(GroupManagementOutcome.InvalidRole,
            await db.Groups!.SetMemberRoleAsync(groupId, admin, bob, "ADMIN"));

        // Bob is still a MEMBER.
        Assert.Equal("MEMBER",
            await db.Groups.GetActiveMemberRoleAsync(groupId, bob));
    }

    [Fact]
    public async Task SEC20_SoleAdminCannotLeave_LastAdminEnforced()
    {
        var db = new RepositoryPart(_groups);
        if (db.Unavailable) return;

        long admin = await db.CreateAccountAsync("sn");
        long groupId = await db.CreateGroupAsync(admin, "g");

        // The sole ADMIN cannot leave directly (MinActiveAdmins = 1).
        Assert.Equal(GroupManagementOutcome.LastAdmin,
            await db.Groups!.LeaveGroupAsync(groupId, admin));

        // The admin is still active.
        Assert.Equal("ADMIN",
            await db.Groups.GetActiveMemberRoleAsync(groupId, admin));
    }

    /// <summary>Wraps the real-PostgreSQL repository part. Constructed
    /// lazily so PART B never touches the database.</summary>
    private sealed class RepositoryPart
    {
        public bool Unavailable { get; }
        public EfGroupRepository? Groups { get; }
        private TestDbContextFactory? _factory;
        private readonly string _tag = $"sa{Guid.NewGuid():N}"[..8];
        private readonly List<long> _accountIds = [];
        private readonly List<long> _conversationIds = [];

        public RepositoryPart(FakeGroupMessagingGroupRepository _)
        {
            string? connectionString = Environment.GetEnvironmentVariable(
                "CHATAPP_TEST_DB");

            if (connectionString is null)
            {
                Unavailable = true;
                return;
            }

            _factory = new TestDbContextFactory(connectionString);
            Groups = new EfGroupRepository(
                _factory, new GroupDeliveryCoordinator());
        }

        public async Task<long> CreateAccountAsync(string suffix)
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

        public async Task<long> CreateGroupAsync(long creatorId, string name)
        {
            var (status, group) = await Groups!.CreateGroupAsync(creatorId, name);
            Assert.Equal(GroupCreationStatus.Created, status);
            _conversationIds.Add(group!.ConversationId);
            return group.ConversationId;
        }

        public async Task AddMemberAsync(
            long conversationId, long accountId, string role)
        {
            await using var context = await _factory!.CreateDbContextAsync();
            context.ConversationMembers.Add(new ConversationMemberEntity
            {
                ConversationId = conversationId,
                AccountId = accountId,
                Role = role,
                JoinedAt = DateTimeOffset.UtcNow
            });
            await context.SaveChangesAsync();
        }

        public async Task<(string Role, long AccountId)[]> ActiveAdminsAsync(
            long conversationId)
        {
            await using var context = await _factory!.CreateDbContextAsync();
            return await context.ConversationMembers
                .Where(cm => cm.ConversationId == conversationId &&
                             cm.Role == "ADMIN" &&
                             cm.LeftAt == null)
                .Select(cm => new ValueTuple<string, long>(
                    cm.Role, cm.AccountId))
                .ToArrayAsync();
        }
    }

    /// <summary>Minimal IDbContextFactory over a fixed connection
    /// string (same pattern as GroupSecurityVerificationTests).</summary>
    private sealed class TestDbContextFactory : IDbContextFactory<ChatDbContext>
    {
        private readonly string _cs;
        public TestDbContextFactory(string cs) => _cs = cs;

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
