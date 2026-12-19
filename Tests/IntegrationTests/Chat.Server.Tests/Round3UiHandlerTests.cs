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
/// Round 3 UI handler tests for conversations.hide and groups.list.
/// Pure in-memory — no TCP, no TLS, no PostgreSQL. Covers:
/// authorization (unauthenticated / unknown caller), payload
/// validation, success and not-found paths, repository error mapping,
/// RequestId correlation and dispatcher routing. The membership and
/// per-user isolation rules themselves are enforced by the repository
/// (PostgreSQL integration tests); here the fake records the calls.
/// </summary>
public class Round3UiHandlerTests : IDisposable
{
    private readonly ServiceProvider _provider;
    private readonly Round3ConversationFake _conversations = new();
    private readonly Round3GroupFake _groups = new();
    private readonly Round3AccountFake _accounts = new();

    public Round3UiHandlerTests()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConversationRepository>(_conversations);
        services.AddSingleton<IGroupRepository>(_groups);
        services.AddSingleton<IAccountRepository>(_accounts);
        services.AddSingleton<ConversationsHideHandler>();
        services.AddSingleton<GroupsListHandler>();
        // Mirror ServerServiceConfig: the dispatcher resolves
        // IEnumerable<IMessageHandler>, so each handler must also be
        // registered under the interface.
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<ConversationsHideHandler>());
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<GroupsListHandler>());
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

    // ------------------------------------------------------------------
    // conversations.hide — authorization
    // ------------------------------------------------------------------

    [Fact]
    public async Task Hide_Unauthenticated_Rejects()
    {
        var context = new FakeMessageContext();

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.ConversationsHide,
                new Contracts.ConversationsHideRequest(5)));

        Assert.True(handled);

        var result = ReadHideResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.ConversationHideStatus.Unauthorized, result.ErrorCode);
        Assert.Empty(_conversations.HideCalls);
    }

    [Fact]
    public async Task Hide_UnknownCaller_Rejects()
    {
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("ghost");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.ConversationsHide,
                new Contracts.ConversationsHideRequest(5)));

        Assert.True(handled);

        var result = ReadHideResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.ConversationHideStatus.Unauthorized, result.ErrorCode);
        Assert.Empty(_conversations.HideCalls);
    }

    // ------------------------------------------------------------------
    // conversations.hide — payload validation
    // ------------------------------------------------------------------

    [Fact]
    public async Task Hide_InvalidConversationId_Rejects()
    {
        SeedCaller();
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.ConversationsHide,
                new Contracts.ConversationsHideRequest(0)));

        Assert.True(handled);

        var result = ReadHideResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.ConversationHideStatus.InvalidRequest, result.ErrorCode);
        Assert.Empty(_conversations.HideCalls);
    }

    // ------------------------------------------------------------------
    // conversations.hide — outcomes
    // ------------------------------------------------------------------

    [Fact]
    public async Task Hide_MemberHidesOwnConversation_Succeeds()
    {
        SeedCaller(username: "alice", id: 7);
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.ConversationsHide,
                new Contracts.ConversationsHideRequest(42),
                requestId: "req-hide-1"));

        Assert.True(handled);

        var result = ReadHideResult(context);
        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.Equal(Contracts.ConversationHideStatus.Ok, result.ErrorCode);

        // The hide is addressed with the CALLER's resolved account id
        // (7), never a client-supplied one.
        var call = Assert.Single(_conversations.HideCalls);
        Assert.Equal(42, call.ConversationId);
        Assert.Equal(7, call.AccountId);

        Assert.Equal("req-hide-1", context.SingleSent()!.RequestId);
    }

    [Fact]
    public async Task Hide_NonMember_ReturnsNotFound()
    {
        SeedCaller();
        _conversations.HideOutcome = false;
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.ConversationsHide,
                new Contracts.ConversationsHideRequest(99)));

        Assert.True(handled);

        var result = ReadHideResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.ConversationHideStatus.NotFound, result.ErrorCode);
    }

    [Fact]
    public async Task Hide_RepositoryFailure_ReturnsUnavailable()
    {
        SeedCaller();
        _conversations.ThrowOnHide = true;
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.ConversationsHide,
                new Contracts.ConversationsHideRequest(5)));

        Assert.True(handled);

        var result = ReadHideResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.ConversationHideStatus.Unavailable, result.ErrorCode);
    }

    // ------------------------------------------------------------------
    // groups.list — authorization
    // ------------------------------------------------------------------

    [Fact]
    public async Task GroupsList_Unauthenticated_Rejects()
    {
        var context = new FakeMessageContext();

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsList,
                new Contracts.GroupsListRequest()));

        Assert.True(handled);

        var result = ReadGroupsResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.PrivateStatus.Unauthorized, result.ErrorCode);
        Assert.Empty(result.Groups);
        Assert.Empty(_groups.ListCalls);
    }

    [Fact]
    public async Task GroupsList_UnknownCaller_Rejects()
    {
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("ghost");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsList,
                new Contracts.GroupsListRequest()));

        Assert.True(handled);

        var result = ReadGroupsResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.PrivateStatus.Unauthorized, result.ErrorCode);
    }

    // ------------------------------------------------------------------
    // groups.list — content
    // ------------------------------------------------------------------

    [Fact]
    public async Task GroupsList_ActiveMemberships_Returned()
    {
        SeedCaller(username: "alice", id: 3);
        _groups.ListResult =
        [
            new GroupSummary(10, "Design", "ADMIN",
                "hello", new DateTimeOffset(2026, 12, 16, 10, 0, 0, TimeSpan.Zero)),
            new GroupSummary(11, "Backend", "MEMBER", null, null)
        ];

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsList,
                new Contracts.GroupsListRequest(),
                requestId: "req-groups-1"));

        Assert.True(handled);

        var result = ReadGroupsResult(context);
        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.Equal(2, result.Groups.Count);

        Assert.Equal(10, result.Groups[0].ConversationId);
        Assert.Equal("Design", result.Groups[0].GroupName);
        Assert.Equal("ADMIN", result.Groups[0].Role);
        Assert.Equal("hello", result.Groups[0].LastMessagePreview);

        Assert.Equal(11, result.Groups[1].ConversationId);
        Assert.Equal("MEMBER", result.Groups[1].Role);
        Assert.Null(result.Groups[1].LastMessagePreview);

        // The list is addressed with the CALLER's resolved account id.
        Assert.Equal(3, Assert.Single(_groups.ListCalls));

        Assert.Equal("req-groups-1", context.SingleSent()!.RequestId);
    }

    [Fact]
    public async Task GroupsList_Empty_ReturnsSuccessWithNoRows()
    {
        SeedCaller();
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsList,
                new Contracts.GroupsListRequest()));

        Assert.True(handled);

        var result = ReadGroupsResult(context);
        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.Empty(result.Groups);
    }

    [Fact]
    public async Task GroupsList_RepositoryFailure_ReturnsUnavailable()
    {
        SeedCaller();
        _groups.ThrowOnList = true;
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsList,
                new Contracts.GroupsListRequest()));

        Assert.True(handled);

        var result = ReadGroupsResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.PrivateStatus.Unavailable, result.ErrorCode);
    }

    // ------------------------------------------------------------------
    // helpers
    // ------------------------------------------------------------------

    private static Contracts.ConversationsHideResult? ReadHideResult(
        FakeMessageContext context)
    {
        ChatMessage? sent = context.SingleSent();

        if (sent is null || sent.Type != MessageTypes.ConversationsHideResult)
            return null;

        return sent.GetPayload<Contracts.ConversationsHideResult>();
    }

    private static Contracts.GroupsListResult? ReadGroupsResult(
        FakeMessageContext context)
    {
        ChatMessage? sent = context.SingleSent();

        if (sent is null || sent.Type != MessageTypes.GroupsListResult)
            return null;

        return sent.GetPayload<Contracts.GroupsListResult>();
    }
}

/// <summary>Dictionary-backed IAccountRepository fake.</summary>
internal sealed class Round3AccountFake : IAccountRepository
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

/// <summary>IConversationRepository fake recording hide calls.</summary>
internal sealed class Round3ConversationFake : IConversationRepository
{
    public List<(long ConversationId, long AccountId)> HideCalls { get; } = new();

    public bool HideOutcome { get; set; } = true;

    public bool ThrowOnHide { get; set; }

    public Task<(PrivateConversationStatus, PrivateConversation?)> FindOrCreatePrivateAsync(
        long userA, long userB, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<PrivateConversation?> FindPrivateAsync(
        long userA, long userB, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<PrivateConversation?> FindPrivateByIdAsync(
        long conversationId, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<bool> IsParticipantAsync(
        long conversationId, long accountId, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<string?> GetOtherMemberUsernameAsync(
        long conversationId, long accountId, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<IReadOnlyList<ConversationSummary>> ListPrivateConversationsAsync(
        long accountId, CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<ConversationSummary>>([]);

    public Task<AttachmentMessageScope?> FindAttachmentMessageScopeAsync(
        long messageId, CancellationToken cancellationToken = default)
        => Task.FromResult<AttachmentMessageScope?>(null);

    public Task<bool> HideConversationAsync(
        long conversationId, long accountId, CancellationToken cancellationToken = default)
    {
        if (ThrowOnHide)
            throw new Npgsql.NpgsqlException();

        HideCalls.Add((conversationId, accountId));
        return Task.FromResult(HideOutcome);
    }

    public Task<long?> GetHideBoundaryAsync(
        long conversationId, long accountId, CancellationToken cancellationToken = default)
        => Task.FromResult<long?>(null);

    public Task<bool> IsMessageHiddenForUserAsync(
        long messageId, long accountId, CancellationToken cancellationToken = default)
        => Task.FromResult(false);
}

/// <summary>IGroupRepository fake recording list calls.</summary>
internal sealed partial class Round3GroupFake : IGroupRepository
{
    public IReadOnlyList<GroupSummary> ListResult { get; set; } = [];

    public bool ThrowOnList { get; set; }

    public List<long> ListCalls { get; } = new();

    public Task<(GroupCreationStatus, CreatedGroup?)> CreateGroupAsync(
        long creatorAccountId, string name, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<(GroupCreationStatus, CreatedGroup?)> CreateGroupWithMembersAsync(
        long creatorAccountId, string name,
        IReadOnlyList<long> memberAccountIds,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<CreatedGroup?> FindGroupByIdAsync(
        long conversationId, CancellationToken cancellationToken = default)
        => Task.FromResult(FindGroupResult);

    public Task<string?> GetActiveMemberRoleAsync(
        long conversationId, long accountId, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<int> CountActiveMembersAsync(
        long conversationId, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<IReadOnlyList<string>> GetActiveMemberUsernamesAsync(
        long conversationId, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<DateTimeOffset?> GetActiveMemberHistoryAccessFromAsync(
        long conversationId, long accountId, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<GroupManagementOutcome> LeaveGroupAsync(
        long conversationId, long accountId, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<GroupManagementOutcome> RemoveMemberAsync(
        long conversationId, long adminId, long targetId, CancellationToken cancellationToken = default)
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
        long conversationId, long adminId, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<IReadOnlyList<GroupSummary>> ListActiveGroupsAsync(
        long accountId, CancellationToken cancellationToken = default)
    {
        if (ThrowOnList)
            throw new Npgsql.NpgsqlException();

        ListCalls.Add(accountId);
        return Task.FromResult(ListResult);
    }

    public Task<GroupManagementOutcome> AddMemberAsync(
        long conversationId, long callerAccountId, long targetAccountId,
        CancellationToken cancellationToken = default)
    {
        AddCalls.Add((conversationId, callerAccountId, targetAccountId));
        return Task.FromResult(AddMemberOutcome);
    }

    public Task<IReadOnlyList<GroupMemberDetail>?> ListActiveMemberDetailsAsync(
        long conversationId, long callerAccountId,
        CancellationToken cancellationToken = default)
    {
        if (ThrowOnMemberDetails)
            throw new Npgsql.NpgsqlException();

        return Task.FromResult(MemberDetailsResult);
    }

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
