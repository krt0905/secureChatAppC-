using System.Text.Json;
using Chat.Protocol;
using Chat.Server;
using Chat.Server.Core;
using Chat.Server.Core.Auth;
using Chat.Server.Handlers;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Chat.Server.Tests;

/// <summary>
/// M5-T1 handler tests for groups.create (P0 GROUP-01). Pure
/// in-memory — no TCP, no TLS, no PostgreSQL. Covers: unauthenticated
/// rejection, invalid names, successful creation mapping (creator
/// becomes ADMIN — no OWNER role exists), RequestId correlation,
/// dispatcher routing and repository failure → unavailable.
/// Atomicity and role persistence are verified against PostgreSQL in
/// GroupCreationIntegrationTests.
/// </summary>
public class GroupsCreateHandlerTests : IDisposable
{
    private readonly ServiceProvider _provider;
    private readonly FakeGroupRepository _groups = new();
    private readonly FakeGroupAccountRepository _accounts = new();

    public GroupsCreateHandlerTests()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IGroupRepository>(_groups);
        services.AddSingleton<IAccountRepository>(_accounts);
        // GROUP SYSTEM NOTIFICATIONS: the publisher now persists the
        // durable SYSTEM row through IMessageRepository (fake —
        // records calls, never touches a database).
        services.AddSingleton<IMessageRepository>(new FakeMessageRepository());
        // Round 5 issue 2: GroupsCreateHandler now publishes a single
        // MemberAdded event after a successful create-with-members, so
        // the publisher and its dependencies must be resolvable.
        services.AddSingleton<SessionManager>();
        services.AddSingleton<IGroupDeliveryCoordinator, GroupDeliveryCoordinator>();
        services.AddSingleton<GroupEventPublisher>();
        services.AddSingleton<GroupsCreateHandler>();
        // Mirror ServerServiceConfig: the dispatcher resolves
        // IEnumerable<IMessageHandler>, so each handler must also be
        // registered under the interface.
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<GroupsCreateHandler>());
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

    private static Contracts.GroupsCreateResult? ReadCreateResult(
        FakeMessageContext context)
    {
        ChatMessage? sent = context.SingleSent();

        if (sent is null || sent.Type != MessageTypes.GroupsCreateResult)
            return null;

        return sent.GetPayload<Contracts.GroupsCreateResult>();
    }

    private void SeedCaller(string username = "alice", long id = 1)
    {
        _accounts.Accounts[username] = new AccountRecord(
            id, username, username.ToUpperInvariant(), [], [], 600_000);
    }

    // ------------------------------------------------------------------
    // Authorization
    // ------------------------------------------------------------------

    [Fact]
    public async Task Create_Unauthenticated_Rejects()
    {
        var context = new FakeMessageContext();

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsCreate,
                new Contracts.GroupsCreateRequest("My Group")));

        Assert.True(handled);

        var result = ReadCreateResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.GroupStatus.Unauthorized, result.ErrorCode);
        Assert.Equal(0, result.ConversationId);
    }

    [Fact]
    public async Task Create_UnknownCaller_Rejects()
    {
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("ghost");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsCreate,
                new Contracts.GroupsCreateRequest("My Group")));

        Assert.True(handled);

        var result = ReadCreateResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.GroupStatus.Unauthorized, result.ErrorCode);
    }

    // ------------------------------------------------------------------
    // Name validation
    // ------------------------------------------------------------------

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Create_InvalidName_Rejects(string name)
    {
        SeedCaller();

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsCreate,
                new Contracts.GroupsCreateRequest(name)));

        Assert.True(handled);

        var result = ReadCreateResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.GroupStatus.InvalidName, result.ErrorCode);
        Assert.Empty(_groups.CreateCalls);
    }

    [Fact]
    public async Task Create_NameOver100Chars_Rejects()
    {
        SeedCaller();

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsCreate,
                new Contracts.GroupsCreateRequest(new string('a', 101))));

        Assert.True(handled);

        var result = ReadCreateResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.GroupStatus.InvalidName, result.ErrorCode);
        Assert.Empty(_groups.CreateCalls);
    }

    [Fact]
    public async Task Create_MissingNamePayload_RejectsAsInvalidRequest()
    {
        SeedCaller();

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsCreate,
                new { other = "field" }));

        Assert.True(handled);

        var result = ReadCreateResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.GroupStatus.InvalidRequest, result.ErrorCode);
    }

    [Fact]
    public async Task Create_NameIsTrimmed_BeforePersistence()
    {
        SeedCaller();
        _groups.NextStatus = GroupCreationStatus.Created;
        _groups.NextGroup = new CreatedGroup(7, "Trimmed", 1,
            DateTimeOffset.UtcNow);

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsCreate,
                new Contracts.GroupsCreateRequest("   Trimmed   ")));

        Assert.True(handled);

        var result = ReadCreateResult(context);
        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.Equal("Trimmed", _groups.CreateCalls[0].Name);
        Assert.Equal("Trimmed", result.GroupName);
    }

    // ------------------------------------------------------------------
    // Success mapping
    // ------------------------------------------------------------------

    [Fact]
    public async Task Create_Success_ReturnsConversationIdNameAndCreator()
    {
        SeedCaller(username: "alice", id: 42);
        DateTimeOffset createdAt = DateTimeOffset.UtcNow.AddSeconds(-1);
        _groups.NextStatus = GroupCreationStatus.Created;
        _groups.NextGroup = new CreatedGroup(7, "My Group", 42, createdAt);

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsCreate,
                new Contracts.GroupsCreateRequest("My Group")));

        Assert.True(handled);

        var result = ReadCreateResult(context);
        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.Equal(Contracts.GroupStatus.Ok, result.ErrorCode);
        Assert.Equal(7, result.ConversationId);
        Assert.Equal("My Group", result.GroupName);
        Assert.Equal(42, result.CreatorAccountId);

        // The creator id passed to the repository comes from the
        // authenticated identity, never from client input.
        var call = Assert.Single(_groups.CreateCalls);
        Assert.Equal(42, call.CreatorAccountId);
    }

    // ------------------------------------------------------------------
    // Failure mapping
    // ------------------------------------------------------------------

    [Fact]
    public async Task Create_RepositoryFailure_ReturnsUnavailable()
    {
        SeedCaller();
        _groups.NextStatus = GroupCreationStatus.Failed;

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsCreate,
                new Contracts.GroupsCreateRequest("My Group")));

        Assert.True(handled);

        var result = ReadCreateResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.GroupStatus.Unavailable, result.ErrorCode);
        Assert.Equal(0, result.ConversationId);
    }

    [Fact]
    public async Task Create_RepositoryThrows_ReturnsUnavailable()
    {
        SeedCaller();
        _groups.ThrowOnCreate = true;

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsCreate,
                new Contracts.GroupsCreateRequest("My Group")));

        Assert.True(handled);

        var result = ReadCreateResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.GroupStatus.Unavailable, result.ErrorCode);
    }

    [Fact]
    public async Task Create_CreatorNotFound_ReturnsUnauthorized()
    {
        SeedCaller();
        _groups.NextStatus = GroupCreationStatus.CreatorNotFound;

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsCreate,
                new Contracts.GroupsCreateRequest("My Group")));

        Assert.True(handled);

        var result = ReadCreateResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.GroupStatus.Unauthorized, result.ErrorCode);
    }

    // ------------------------------------------------------------------
    // Correlation & routing
    // ------------------------------------------------------------------

    [Fact]
    public async Task Create_Response_PreservesEnvelopeRequestId()
    {
        SeedCaller();
        _groups.NextStatus = GroupCreationStatus.Created;
        _groups.NextGroup = new CreatedGroup(7, "My Group", 1,
            DateTimeOffset.UtcNow);

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsCreate,
                new Contracts.GroupsCreateRequest("My Group"),
                requestId: "corr-m5t1-1"));

        Assert.True(handled);

        ChatMessage? sent = context.SingleSent();
        Assert.NotNull(sent);
        Assert.Equal(MessageTypes.GroupsCreateResult, sent!.Type);
        Assert.Equal("corr-m5t1-1", sent.RequestId);
    }

    [Fact]
    public async Task Dispatcher_RoutesGroupsCreate_ToHandler()
    {
        var handler = _provider.GetRequiredService<GroupsCreateHandler>();

        Assert.Equal(MessageTypes.GroupsCreate, handler.MessageType);
        Assert.Same(handler, Dispatcher.FindHandler(MessageTypes.GroupsCreate));
        Assert.Null(Dispatcher.FindHandler("groups.unknown"));
    }

    // ------------------------------------------------------------------
    // GroupRules validation unit coverage
    // ------------------------------------------------------------------

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void NormalizeName_Invalid_ReturnsNull(string? name)
    {
        Assert.Null(GroupRules.NormalizeName(name));
    }

    [Fact]
    public void NormalizeName_TrimsAndAcceptsValidName()
    {
        Assert.Equal("Team A", GroupRules.NormalizeName("  Team A\t"));
        Assert.Equal(new string('a', 100),
            GroupRules.NormalizeName(new string('a', 100)));
    }

    [Fact]
    public void NormalizeName_Over100Chars_ReturnsNull()
    {
        Assert.Null(GroupRules.NormalizeName(new string('a', 101)));
    }

    [Fact]
    public void NormalizeName_ControlCharacters_ReturnsNull()
    {
        Assert.Null(GroupRules.NormalizeName("bad\u0000name"));
        Assert.Null(GroupRules.NormalizeName("bad\u001Fname"));
    }

    [Fact]
    public void GroupRules_MaxMembers_Is50()
    {
        // Approved decision: 50 members/group.
        Assert.Equal(50, GroupRules.MaxMembers);
    }

    // ------------------------------------------------------------------
    // In-memory fakes
    // ------------------------------------------------------------------

    public sealed record CreateCall(long CreatorAccountId, string Name);

    /// <summary>IGroupRepository fake with only the members the
    /// groups.create handler uses; other members throw (unused).</summary>
    private sealed class FakeGroupRepository : IGroupRepository
    {
        public GroupCreationStatus NextStatus { get; set; } =
            GroupCreationStatus.Created;

        public CreatedGroup? NextGroup { get; set; }

        public bool ThrowOnCreate { get; set; }

        public List<CreateCall> CreateCalls { get; } = new();

        public Task<(GroupCreationStatus, CreatedGroup?)> CreateGroupAsync(
            long creatorAccountId,
            string name,
            CancellationToken cancellationToken = default)
        {
            if (ThrowOnCreate)
                throw new InvalidOperationException("boom");

            CreateCalls.Add(new CreateCall(creatorAccountId, name));

            return Task.FromResult((NextStatus, NextGroup));
        }

        public Task<(GroupCreationStatus, CreatedGroup?)> CreateGroupWithMembersAsync(
            long creatorAccountId,
            string name,
            IReadOnlyList<long> memberAccountIds,
            CancellationToken cancellationToken = default)
        {
            if (ThrowOnCreate)
                throw new InvalidOperationException("boom");

            CreateCalls.Add(new CreateCall(creatorAccountId, name));

            return Task.FromResult((NextStatus, NextGroup));
        }

        public Task<CreatedGroup?> FindGroupByIdAsync(
            long conversationId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<string?> GetActiveMemberRoleAsync(
            long conversationId, long accountId,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<int> CountActiveMembersAsync(
            long conversationId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<string>> GetActiveMemberUsernamesAsync(
            long conversationId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<DateTimeOffset?> GetActiveMemberHistoryAccessFromAsync(
            long conversationId, long accountId,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        // M5-T6: management operations are not exercised by the
        // groups.create handler tests.
        public Task<GroupManagementOutcome> LeaveGroupAsync(
            long conversationId, long accountId,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<GroupManagementOutcome> RemoveMemberAsync(
            long conversationId, long adminId, long targetId,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<GroupManagementOutcome> SetMemberRoleAsync(
            long conversationId, long adminId, long targetId, string newRole,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        
        public Task<GroupManagementOutcome> TransferAdminAsync(
            long conversationId, long callerAccountId, long successorAccountId,
            bool leaveAfterTransfer,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();



        public Task<GroupManagementOutcome> DeleteGroupAsync(
            long conversationId, long adminId,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<GroupSummary>> ListActiveGroupsAsync(
            long accountId, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<GroupSummary>>([]);

        public Task<GroupManagementOutcome> AddMemberAsync(
            long conversationId, long callerAccountId, long targetAccountId,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<GroupMemberDetail>?> ListActiveMemberDetailsAsync(
            long conversationId, long callerAccountId,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<GroupManagementOutcome> BanMemberAsync(
            long conversationId, long callerAccountId, long targetAccountId,
            string? reason, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<GroupManagementOutcome> UnbanMemberAsync(
            long conversationId, long callerAccountId, long targetAccountId,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<GroupBanDetail>?> ListBansAsync(
            long conversationId, long callerAccountId,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<bool> IsBannedAsync(
            long conversationId, long accountId,
            CancellationToken cancellationToken = default)
            => Task.FromResult(false);
    }

    /// <summary>Dictionary-backed IAccountRepository fake with only
    /// the members the groups.create handler uses.</summary>
    private sealed class FakeGroupAccountRepository : IAccountRepository
    {
        public Dictionary<string, AccountRecord> Accounts { get; } =
            new(StringComparer.OrdinalIgnoreCase);

        public Task<bool> RegisterAsync(
            string username, string password, PasswordHasher hasher,
            CancellationToken cancellationToken = default)
            => Task.FromResult(true);

        public Task<AccountRecord?> FindByUsernameAsync(
            string username, CancellationToken cancellationToken = default)
            => Task.FromResult(Accounts.TryGetValue(username, out var a) ? a : null);
    }
}
