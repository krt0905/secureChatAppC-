using System.Text.Json;
using Chat.Protocol;
using Chat.Server;
using Chat.Server.Core;
using Chat.Server.Core.Auth;
using Chat.Server.Core.Profiles;
using Chat.Server.Handlers;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Chat.Server.Tests;

/// <summary>
/// Round 4 UI handler tests for groups.add_member (DIRECT member
/// addition — no invitation/approval) and groups.members (ACTIVE
/// member listing for the View Members window). Pure in-memory — no
/// TCP, no TLS, no PostgreSQL. Covers: authorization (unauthenticated
/// / unknown caller), payload validation, self-add rejection,
/// target-not-found, success path (repository called with resolved
/// ids), repository outcome mapping (NotMember / AlreadyMember /
/// GroupFull / GroupNotFound / Failed), member listing authorization
/// and public-data-only responses, RequestId correlation and
/// dispatcher routing. The membership, MaxMembers and concurrency
/// rules themselves are enforced by the repository (PostgreSQL
/// integration tests); here the fake records the calls.
/// </summary>
public class Round4GroupUiHandlerTests : IDisposable
{
    private readonly ServiceProvider _provider;
    private readonly Round3GroupFake _groups = new();
    private readonly Round3AccountFake _accounts = new();
    private readonly FakeUserProfileRepository _profiles = new();

    public Round4GroupUiHandlerTests()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IGroupRepository>(_groups);
        services.AddSingleton<IAccountRepository>(_accounts);
        // RULE 15: the add-member event resolves display names.
        services.AddSingleton<IUserProfileRepository>(_profiles);
        // Inert publisher: no sessions registered, so no push is
        // delivered; the fake repository serves the group name.
        services.AddSingleton<GroupEventPublisher>(new GroupEventPublisher(
            _groups, new FakeMessageRepository(), new SessionManager(),
            new GroupDeliveryCoordinator(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<GroupEventPublisher>.Instance));
        services.AddSingleton<SessionManager>();
        services.AddSingleton<GroupsAddMemberHandler>();
        services.AddSingleton<GroupsMembersHandler>();
        // Mirror ServerServiceConfig: the dispatcher resolves
        // IEnumerable<IMessageHandler>, so each handler must also be
        // registered under the interface.
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<GroupsAddMemberHandler>());
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<GroupsMembersHandler>());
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

    private void SeedCaller(string username = "alice", long id = 1)
    {
        _accounts.Accounts[username] = new AccountRecord(
            id, username, username.ToUpperInvariant(), [], [], 600_000);
    }

    private void SeedTarget(string username = "bob", long id = 2)
    {
        _accounts.Accounts[username] = new AccountRecord(
            id, username, username.ToUpperInvariant(), [], [], 600_000);
    }

    // ------------------------------------------------------------------
    // groups.add_member — authorization
    // ------------------------------------------------------------------

    [Fact]
    public async Task AddMember_Unauthenticated_Rejects()
    {
        var context = new FakeMessageContext();

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsAddMember,
                new Contracts.GroupsAddMemberRequest(5, "bob")));

        Assert.True(handled);

        var result = ReadAddMemberResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.GroupAddMemberStatus.Unauthorized, result.ErrorCode);
    }

    [Fact]
    public async Task AddMember_UnknownCaller_Rejects()
    {
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("ghost");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsAddMember,
                new Contracts.GroupsAddMemberRequest(5, "bob")));

        Assert.True(handled);

        var result = ReadAddMemberResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.GroupAddMemberStatus.Unauthorized, result.ErrorCode);
    }

    // ------------------------------------------------------------------
    // groups.add_member — payload validation
    // ------------------------------------------------------------------

    [Fact]
    public async Task AddMember_InvalidConversationId_Rejects()
    {
        SeedCaller();
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsAddMember,
                new Contracts.GroupsAddMemberRequest(0, "bob")));

        Assert.True(handled);

        var result = ReadAddMemberResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.GroupAddMemberStatus.InvalidRequest, result.ErrorCode);
    }

    [Fact]
    public async Task AddMember_EmptyUsername_Rejects()
    {
        SeedCaller();
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsAddMember,
                new Contracts.GroupsAddMemberRequest(5, "   ")));

        Assert.True(handled);

        var result = ReadAddMemberResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.GroupAddMemberStatus.InvalidRequest, result.ErrorCode);
    }

    // ------------------------------------------------------------------
    // groups.add_member — target resolution
    // ------------------------------------------------------------------

    [Fact]
    public async Task AddMember_TargetNotFound_Rejects()
    {
        SeedCaller();
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsAddMember,
                new Contracts.GroupsAddMemberRequest(5, "ghost_target")));

        Assert.True(handled);

        var result = ReadAddMemberResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.GroupAddMemberStatus.TargetNotFound, result.ErrorCode);
    }

    [Fact]
    public async Task AddMember_SelfAdd_Rejects()
    {
        SeedCaller();
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsAddMember,
                new Contracts.GroupsAddMemberRequest(5, "alice")));

        Assert.True(handled);

        var result = ReadAddMemberResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.GroupAddMemberStatus.SelfAdd, result.ErrorCode);
    }

    // ------------------------------------------------------------------
    // groups.add_member — success + outcome mapping
    // ------------------------------------------------------------------

    [Fact]
    public async Task AddMember_Success_ResolvedIdsAndAck()
    {
        SeedCaller();
        SeedTarget();
        _groups.AddMemberOutcome = GroupManagementOutcome.Success;

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsAddMember,
                new Contracts.GroupsAddMemberRequest(7, "bob"),
                "req-add-1"));

        Assert.True(handled);

        var result = ReadAddMemberResult(context);
        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.Equal(Contracts.GroupAddMemberStatus.Ok, result.ErrorCode);
        Assert.Equal(7, result.ConversationId);
        Assert.Equal("bob", result.TargetUsername);
        Assert.Equal("req-add-1", context.SingleSent()!.RequestId);

        // The repository received the RESOLVED account ids — never
        // client-supplied ids.
        Assert.Equal((7, 1L, 2L), _groups.AddCalls.Single());
    }

    [Fact]
    public async Task AddMember_NotMember_MapsToNotMember()
    {
        SeedCaller();
        SeedTarget();
        _groups.AddMemberOutcome = GroupManagementOutcome.NotMember;

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsAddMember,
                new Contracts.GroupsAddMemberRequest(5, "bob")));

        Assert.True(handled);

        var result = ReadAddMemberResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.GroupAddMemberStatus.NotMember, result.ErrorCode);
    }

    [Fact]
    public async Task AddMember_GroupNotFound_MapsToGroupNotFound()
    {
        SeedCaller();
        SeedTarget();
        _groups.AddMemberOutcome = GroupManagementOutcome.GroupNotFound;

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsAddMember,
                new Contracts.GroupsAddMemberRequest(5, "bob")));

        Assert.True(handled);

        var result = ReadAddMemberResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.GroupAddMemberStatus.GroupNotFound, result.ErrorCode);
    }

    [Fact]
    public async Task AddMember_AlreadyMember_MapsToAlreadyMember()
    {
        SeedCaller();
        SeedTarget();
        _groups.AddMemberOutcome = GroupManagementOutcome.NotActiveMember;

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsAddMember,
                new Contracts.GroupsAddMemberRequest(5, "bob")));

        Assert.True(handled);

        var result = ReadAddMemberResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.GroupAddMemberStatus.AlreadyMember, result.ErrorCode);
    }

    [Fact]
    public async Task AddMember_GroupFull_MapsToGroupFull()
    {
        SeedCaller();
        SeedTarget();
        _groups.AddMemberOutcome = GroupManagementOutcome.AdminLimitReached;

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsAddMember,
                new Contracts.GroupsAddMemberRequest(5, "bob")));

        Assert.True(handled);

        var result = ReadAddMemberResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.GroupAddMemberStatus.GroupFull, result.ErrorCode);
    }

    [Fact]
    public async Task AddMember_RepositoryFailure_MapsToUnavailable()
    {
        SeedCaller();
        SeedTarget();
        _groups.AddMemberOutcome = GroupManagementOutcome.Failed;

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsAddMember,
                new Contracts.GroupsAddMemberRequest(5, "bob")));

        Assert.True(handled);

        var result = ReadAddMemberResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.GroupAddMemberStatus.Unavailable, result.ErrorCode);
    }

    // ------------------------------------------------------------------
    // groups.members — authorization + listing
    // ------------------------------------------------------------------

    [Fact]
    public async Task Members_Unauthenticated_Rejects()
    {
        var context = new FakeMessageContext();

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsMembers,
                new Contracts.GroupsMembersRequest(5)));

        Assert.True(handled);

        var result = ReadMembersResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.GroupAddMemberStatus.Unauthorized, result.ErrorCode);
    }

    [Fact]
    public async Task Members_InvalidConversationId_Rejects()
    {
        SeedCaller();
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsMembers,
                new Contracts.GroupsMembersRequest(-1)));

        Assert.True(handled);

        var result = ReadMembersResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.GroupAddMemberStatus.InvalidRequest, result.ErrorCode);
    }

    [Fact]
    public async Task Members_NonMemberCaller_RejectsWithoutEnumeration()
    {
        SeedCaller();
        // Repository returns null → non-member / former-member /
        // non-GROUP / soft-deleted all collapse into one outcome.
        _groups.MemberDetailsResult = null;

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsMembers,
                new Contracts.GroupsMembersRequest(5)));

        Assert.True(handled);

        var result = ReadMembersResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.GroupAddMemberStatus.NotMember, result.ErrorCode);
        Assert.Empty(result.Members);
    }

    [Fact]
    public async Task Members_Success_ReturnsPublicDataOnly()
    {
        SeedCaller();
        _groups.MemberDetailsResult =
        [
            new GroupMemberDetail("alice", "Alice", "ADMIN"),
            new GroupMemberDetail("bob", "Bob", "MEMBER")
        ];
        _groups.FindGroupResult = new CreatedGroup(5, "Nhóm thử", 1, DateTimeOffset.UtcNow);

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsMembers,
                new Contracts.GroupsMembersRequest(5),
                "req-members-1"));

        Assert.True(handled);

        var result = ReadMembersResult(context);
        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.Equal("Nhóm thử", result.GroupName);
        Assert.Equal(2, result.Members.Count);
        Assert.Equal("req-members-1", context.SingleSent()!.RequestId);

        // Public data only: username, display name, role, online.
        Assert.Equal("alice", result.Members[0].Username);
        Assert.Equal("Alice", result.Members[0].DisplayName);
        Assert.Equal("ADMIN", result.Members[0].Role);
        Assert.Equal("bob", result.Members[1].Username);
        Assert.Equal("MEMBER", result.Members[1].Role);
    }

    [Fact]
    public async Task Members_RepositoryFailure_MapsToUnavailable()
    {
        SeedCaller();
        _groups.ThrowOnMemberDetails = true;

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsMembers,
                new Contracts.GroupsMembersRequest(5)));

        Assert.True(handled);

        var result = ReadMembersResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.GroupAddMemberStatus.Unavailable, result.ErrorCode);
    }

    // ------------------------------------------------------------------
    // helpers
    // ------------------------------------------------------------------

    private static Contracts.GroupsAddMemberResult? ReadAddMemberResult(
        FakeMessageContext context)
    {
        ChatMessage? sent = context.SingleSent();

        if (sent is null || sent.Type != MessageTypes.GroupsAddMemberResult)
            return null;

        return sent.GetPayload<Contracts.GroupsAddMemberResult>();
    }

    private static Contracts.GroupsMembersResult? ReadMembersResult(
        FakeMessageContext context)
    {
        ChatMessage? sent = context.SingleSent();

        if (sent is null || sent.Type != MessageTypes.GroupsMembersResult)
            return null;

        return sent.GetPayload<Contracts.GroupsMembersResult>();
    }
}

/// <summary>Round 4 additions to the Round 3 group fake: records
/// add-member calls and serves canned member-list results.</summary>
internal partial class Round3GroupFake
{
    public GroupManagementOutcome AddMemberOutcome { get; set; } =
        GroupManagementOutcome.Success;

    public List<(long ConversationId, long CallerId, long TargetId)> AddCalls { get; } =
        new();

    public IReadOnlyList<GroupMemberDetail>? MemberDetailsResult { get; set; } = [];

    public bool ThrowOnMemberDetails { get; set; }

    public CreatedGroup? FindGroupResult { get; set; }
}
