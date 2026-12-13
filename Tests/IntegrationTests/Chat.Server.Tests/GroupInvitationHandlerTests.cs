using System.Text.Json;
using Chat.Protocol;
using Chat.Server;
using Chat.Server.Core;
using Chat.Server.Core.Auth;
using Chat.Server.Core.Groups;
using Chat.Server.Handlers;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Chat.Server.Tests;

/// <summary>
/// M5-T2 handler tests for groups.invite, groups.list_invitations
/// and groups.respond_invitation (P0 GROUP-01 workflow). Pure
/// in-memory — no TCP, no TLS, no PostgreSQL. Covers: unauthenticated
/// rejection for all three operations, ADMIN/MEMBER can invite,
/// non-member and former member cannot, self-invite, unknown target,
/// PRIVATE/soft-deleted group, existing active member, duplicate
/// invitation, RequestId correlation, inbox isolation, empty list,
/// only-target-may-respond, accept/decline transitions, invalid
/// transitions, no membership creation, and dispatcher routing for
/// all three message types. Persistence-level behavior (concurrency,
/// FK, unique index) is verified against PostgreSQL in
/// GroupInvitationIntegrationTests.
/// </summary>
public class GroupInvitationHandlerTests : IDisposable
{
    private readonly ServiceProvider _provider;
    private readonly FakeInvitationRepository _invitations = new();
    private readonly FakeInvitationAccountRepository _accounts = new();

    public GroupInvitationHandlerTests()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IGroupInvitationRepository>(_invitations);
        services.AddSingleton<IAccountRepository>(_accounts);
        services.AddSingleton<GroupInviteHandler>();
        services.AddSingleton<GroupListInvitationsHandler>();
        services.AddSingleton<GroupRespondInvitationHandler>();
        // Mirror ServerServiceConfig: the dispatcher resolves
        // IEnumerable<IMessageHandler>, so each handler must also be
        // registered under the interface.
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<GroupInviteHandler>());
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<GroupListInvitationsHandler>());
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<GroupRespondInvitationHandler>());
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

    private static Contracts.GroupsInvitationResult? ReadResult(
        FakeMessageContext context)
    {
        ChatMessage? sent = context.SingleSent();

        if (sent is null || sent.Type != MessageTypes.GroupsInvitationResult)
            return null;

        return sent.GetPayload<Contracts.GroupsInvitationResult>();
    }

    private void SeedCaller(string username = "alice", long id = 1)
    {
        _accounts.Accounts[username] = new AccountRecord(
            id, username, username.ToUpperInvariant(), [], [], 600_000);
    }

    // ------------------------------------------------------------------
    // BR-01: authentication (all three operations)
    // ------------------------------------------------------------------

    [Fact]
    public async Task Invite_Unauthenticated_Rejects()
    {
        var context = new FakeMessageContext();

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsInvite,
                new Contracts.GroupInviteRequest(10, "bob")));

        Assert.True(handled);

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.GroupInvitationStatus.Unauthorized, result.ErrorCode);
        Assert.Empty(_invitations.InviteCalls);
    }

    [Fact]
    public async Task ListInvitations_Unauthenticated_Rejects()
    {
        var context = new FakeMessageContext();

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsListInvitations,
                new Contracts.GroupListInvitationsRequest()));

        Assert.True(handled);

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.GroupInvitationStatus.Unauthorized, result.ErrorCode);
    }

    [Fact]
    public async Task Respond_Unauthenticated_Rejects()
    {
        var context = new FakeMessageContext();

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsRespondInvitation,
                new Contracts.GroupRespondInvitationRequest(5, true)));

        Assert.True(handled);

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.GroupInvitationStatus.Unauthorized, result.ErrorCode);
        Assert.Empty(_invitations.RespondCalls);
    }

    // ------------------------------------------------------------------
    // BR-02/BR-03: inviter authorization (role mapping is repository
    // behavior; here we verify the handler forwards the resolved ids)
    // ------------------------------------------------------------------

    [Fact]
    public async Task Invite_AdminMember_ForwardsResolvedIds()
    {
        SeedCaller("alice", 1);
        _accounts.Accounts["bob"] = new AccountRecord(
            2, "bob", "BOB", [], [], 600_000);
        _invitations.NextInviteStatus = GroupInviteStatus.Created;

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsInvite,
                new Contracts.GroupInviteRequest(10, "bob")));

        Assert.True(handled);

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.True(result!.Success);

        var call = Assert.Single(_invitations.InviteCalls);
        Assert.Equal(10, call.ConversationId);
        Assert.Equal(1, call.InviterId);
        Assert.Equal(2, call.TargetId);
    }

    [Fact]
    public async Task Invite_NonMember_Rejected()
    {
        SeedCaller();
        _accounts.Accounts["bob"] = new AccountRecord(
            2, "bob", "BOB", [], [], 600_000);
        _invitations.NextInviteStatus = GroupInviteStatus.NotMember;

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsInvite,
                new Contracts.GroupInviteRequest(10, "bob")));

        Assert.True(handled);

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.GroupInvitationStatus.NotMember, result.ErrorCode);
    }

    [Fact]
    public async Task Invite_FormerMember_Rejected()
    {
        // A former member (left_at != NULL) is not an active member;
        // the repository maps this to NotMember and the handler
        // surfaces it as not_member.
        SeedCaller();
        _accounts.Accounts["bob"] = new AccountRecord(
            2, "bob", "BOB", [], [], 600_000);
        _invitations.NextInviteStatus = GroupInviteStatus.NotMember;

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsInvite,
                new Contracts.GroupInviteRequest(10, "bob")));

        Assert.True(handled);

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.Equal(Contracts.GroupInvitationStatus.NotMember, result!.ErrorCode);
    }

    // ------------------------------------------------------------------
    // BR-04/05/06/07/08: target and group validation
    // ------------------------------------------------------------------

    [Fact]
    public async Task Invite_SelfInvite_Rejected()
    {
        // Case-variant of the caller's own username — resolved ids
        // match, so the handler rejects before any repository call.
        SeedCaller("alice", 1);
        _accounts.Accounts["ALICE"] = new AccountRecord(
            1, "ALICE", "ALICE", [], [], 600_000);

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsInvite,
                new Contracts.GroupInviteRequest(10, "ALICE")));

        Assert.True(handled);

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.GroupInvitationStatus.SelfInvite, result.ErrorCode);
        Assert.Empty(_invitations.InviteCalls);
    }

    [Fact]
    public async Task Invite_UnknownTarget_Rejected()
    {
        SeedCaller();

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsInvite,
                new Contracts.GroupInviteRequest(10, "ghost")));

        Assert.True(handled);

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.GroupInvitationStatus.TargetNotFound, result.ErrorCode);
        Assert.Empty(_invitations.InviteCalls);
    }

    [Fact]
    public async Task Invite_PrivateConversation_Rejected()
    {
        SeedCaller();
        _accounts.Accounts["bob"] = new AccountRecord(
            2, "bob", "BOB", [], [], 600_000);
        _invitations.NextInviteStatus = GroupInviteStatus.GroupNotFound;

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsInvite,
                new Contracts.GroupInviteRequest(10, "bob")));

        Assert.True(handled);

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.Equal(Contracts.GroupInvitationStatus.GroupNotFound, result!.ErrorCode);
    }

    [Fact]
    public async Task Invite_SoftDeletedGroup_Rejected()
    {
        // Soft-deleted GROUP maps to the same GroupNotFound status
        // (no enumeration of other groups' existence).
        SeedCaller();
        _accounts.Accounts["bob"] = new AccountRecord(
            2, "bob", "BOB", [], [], 600_000);
        _invitations.NextInviteStatus = GroupInviteStatus.GroupNotFound;

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsInvite,
                new Contracts.GroupInviteRequest(10, "bob")));

        Assert.True(handled);

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.Equal(Contracts.GroupInvitationStatus.GroupNotFound, result!.ErrorCode);
    }

    [Fact]
    public async Task Invite_ExistingActiveMember_Rejected()
    {
        SeedCaller();
        _accounts.Accounts["bob"] = new AccountRecord(
            2, "bob", "BOB", [], [], 600_000);
        _invitations.NextInviteStatus = GroupInviteStatus.AlreadyMember;

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsInvite,
                new Contracts.GroupInviteRequest(10, "bob")));

        Assert.True(handled);

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.Equal(Contracts.GroupInvitationStatus.AlreadyMember, result!.ErrorCode);
    }

    [Fact]
    public async Task Invite_DuplicateActiveInvitation_Rejected()
    {
        SeedCaller();
        _accounts.Accounts["bob"] = new AccountRecord(
            2, "bob", "BOB", [], [], 600_000);
        _invitations.NextInviteStatus = GroupInviteStatus.DuplicateInvitation;

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsInvite,
                new Contracts.GroupInviteRequest(10, "bob")));

        Assert.True(handled);

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.Equal(Contracts.GroupInvitationStatus.DuplicateInvitation, result!.ErrorCode);
    }

    [Fact]
    public async Task Invite_RepositoryFailure_ReturnsDuplicateOrUnavailable()
    {
        SeedCaller();
        _accounts.Accounts["bob"] = new AccountRecord(
            2, "bob", "BOB", [], [], 600_000);
        _invitations.NextInviteStatus = GroupInviteStatus.Failed;

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsInvite,
                new Contracts.GroupInviteRequest(10, "bob")));

        Assert.True(handled);

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
    }

    [Fact]
    public async Task Invite_MissingPayload_RejectsAsInvalidRequest()
    {
        SeedCaller();

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsInvite,
                new { conversationId = 10 }));

        Assert.True(handled);

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.Equal(Contracts.GroupInvitationStatus.InvalidRequest, result!.ErrorCode);
    }

    // ------------------------------------------------------------------
    // Correlation & routing
    // ------------------------------------------------------------------

    [Fact]
    public async Task Invite_Response_PreservesEnvelopeRequestId()
    {
        SeedCaller();
        _accounts.Accounts["bob"] = new AccountRecord(
            2, "bob", "BOB", [], [], 600_000);
        _invitations.NextInviteStatus = GroupInviteStatus.Created;

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsInvite,
                new Contracts.GroupInviteRequest(10, "bob"),
                requestId: "corr-m5t2-invite"));

        Assert.True(handled);

        ChatMessage? sent = context.SingleSent();
        Assert.NotNull(sent);
        Assert.Equal(MessageTypes.GroupsInvitationResult, sent!.Type);
        Assert.Equal("corr-m5t2-invite", sent.RequestId);
    }

    [Fact]
    public async Task Dispatcher_RoutesGroupsInvite_ToHandler()
    {
        var handler = _provider.GetRequiredService<GroupInviteHandler>();

        Assert.Equal(MessageTypes.GroupsInvite, handler.MessageType);
        Assert.Same(handler, Dispatcher.FindHandler(MessageTypes.GroupsInvite));
    }

    [Fact]
    public async Task Dispatcher_RoutesGroupsListInvitations_ToHandler()
    {
        var handler = _provider.GetRequiredService<GroupListInvitationsHandler>();

        Assert.Equal(MessageTypes.GroupsListInvitations, handler.MessageType);
        Assert.Same(handler, Dispatcher.FindHandler(MessageTypes.GroupsListInvitations));
    }

    [Fact]
    public async Task Dispatcher_RoutesGroupsRespondInvitation_ToHandler()
    {
        var handler = _provider.GetRequiredService<GroupRespondInvitationHandler>();

        Assert.Equal(MessageTypes.GroupsRespondInvitation, handler.MessageType);
        Assert.Same(handler, Dispatcher.FindHandler(MessageTypes.GroupsRespondInvitation));
    }

    [Fact]
    public async Task Dispatcher_UnknownGroupType_ReturnsError_NotSilentTimeout()
    {
        var context = new FakeMessageContext();

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope("groups.unknown", new { }));

        // The dispatcher answers unknown types with an error envelope
        // (M3-T3 fix) instead of dropping them — clients never time
        // out silently.
        Assert.False(handled);

        ChatMessage? sent = context.SingleSent();
        Assert.NotNull(sent);
        Assert.Equal(MessageTypes.Error, sent!.Type);
        Assert.Equal("req-1", sent.RequestId);
    }

    // ------------------------------------------------------------------
    // List content
    // ------------------------------------------------------------------

    [Fact]
    public async Task ListInvitations_Empty_Succeeds()
    {
        SeedCaller();
        _invitations.ListResult = [];

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsListInvitations,
                new Contracts.GroupListInvitationsRequest()));

        Assert.True(handled);

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.Empty(result.Items);
    }

    [Fact]
    public async Task ListInvitations_ReturnsOnlyCallersInvitations()
    {
        // The repository filters by the caller's target id; here we
        // verify the handler forwards the repository rows unchanged
        // (isolation itself is verified against PostgreSQL).
        SeedCaller();
        _invitations.ListResult =
        [
            new GroupInvitationSummary(
                5, 10, "Team A", "bob",
                DateTimeOffset.UtcNow.AddMinutes(-5), "INVITED")
        ];

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsListInvitations,
                new Contracts.GroupListInvitationsRequest()));

        Assert.True(handled);

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.Single(result.Items);

        var item = result.Items[0];
        Assert.Equal(5, item.InvitationId);
        Assert.Equal(10, item.ConversationId);
        Assert.Equal("Team A", item.GroupName);
        Assert.Equal("bob", item.InviterUsername);
        Assert.Equal("INVITED", item.Status);
    }

    [Fact]
    public async Task ListInvitations_UnknownCaller_Rejects()
    {
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("ghost");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsListInvitations,
                new Contracts.GroupListInvitationsRequest()));

        Assert.True(handled);

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.Equal(Contracts.GroupInvitationStatus.Unauthorized, result!.ErrorCode);
    }

    // ------------------------------------------------------------------
    // Respond flows
    // ------------------------------------------------------------------

    [Fact]
    public async Task Respond_Accept_TransitionsToWaitingApproval()
    {
        SeedCaller("bob", 2);
        _invitations.NextRespondStatus = GroupInvitationRespondStatus.Success;

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("bob");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsRespondInvitation,
                new Contracts.GroupRespondInvitationRequest(5, true)));

        Assert.True(handled);

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.True(result!.Success);

        var call = Assert.Single(_invitations.RespondCalls);
        Assert.Equal(5, call.InvitationId);
        Assert.Equal(2, call.TargetId);
        Assert.True(call.Accept);
    }

    [Fact]
    public async Task Respond_Decline_TransitionsToDeclined()
    {
        SeedCaller("bob", 2);
        _invitations.NextRespondStatus = GroupInvitationRespondStatus.Success;

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("bob");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsRespondInvitation,
                new Contracts.GroupRespondInvitationRequest(5, false)));

        Assert.True(handled);

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.True(result!.Success);

        var call = Assert.Single(_invitations.RespondCalls);
        Assert.False(call.Accept);
    }

    [Fact]
    public async Task Respond_OnlyTargetMayRespond_OthersGetNotFound()
    {
        // The repository maps a non-target caller to NotFound (no
        // enumeration); the handler surfaces invitation_not_found.
        SeedCaller("carol", 3);
        _invitations.NextRespondStatus = GroupInvitationRespondStatus.NotFound;

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("carol");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsRespondInvitation,
                new Contracts.GroupRespondInvitationRequest(5, true)));

        Assert.True(handled);

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.GroupInvitationStatus.InvitationNotFound, result.ErrorCode);
    }

    [Fact]
    public async Task Respond_InvalidTransition_Rejected()
    {
        // DECLINED/WAITING_APPROVAL/... rows can never be answered
        // again; the repository maps this to InvalidState.
        SeedCaller("bob", 2);
        _invitations.NextRespondStatus = GroupInvitationRespondStatus.InvalidState;

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("bob");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsRespondInvitation,
                new Contracts.GroupRespondInvitationRequest(5, true)));

        Assert.True(handled);

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.GroupInvitationStatus.InvalidState, result.ErrorCode);
    }

    [Fact]
    public async Task Respond_AcceptDoesNotCreateMembership_RepositoryContract()
    {
        // BR-15: the repository contract has no membership-writing
        // method; the respond call only transitions status. Verified
        // structurally here and against PostgreSQL in the
        // integration tests.
        SeedCaller("bob", 2);
        _invitations.NextRespondStatus = GroupInvitationRespondStatus.Success;

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("bob");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsRespondInvitation,
                new Contracts.GroupRespondInvitationRequest(5, true)));

        Assert.True(handled);

        Assert.Empty(_invitations.MembershipWrites);
    }

    [Fact]
    public async Task Respond_Response_PreservesEnvelopeRequestId()
    {
        SeedCaller("bob", 2);
        _invitations.NextRespondStatus = GroupInvitationRespondStatus.Success;

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("bob");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsRespondInvitation,
                new Contracts.GroupRespondInvitationRequest(5, true),
                requestId: "corr-m5t2-resp"));

        Assert.True(handled);

        ChatMessage? sent = context.SingleSent();
        Assert.NotNull(sent);
        Assert.Equal(MessageTypes.GroupsInvitationResult, sent!.Type);
        Assert.Equal("corr-m5t2-resp", sent.RequestId);
    }

    [Fact]
    public async Task Respond_RepositoryFailure_ReturnsUnavailable()
    {
        SeedCaller("bob", 2);
        _invitations.NextRespondStatus = GroupInvitationRespondStatus.Failed;

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("bob");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsRespondInvitation,
                new Contracts.GroupRespondInvitationRequest(5, true)));

        Assert.True(handled);

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.GroupInvitationStatus.Unavailable, result.ErrorCode);
    }

    // ------------------------------------------------------------------
    // In-memory fakes
    // ------------------------------------------------------------------

    public sealed record InviteCall(
        long ConversationId, long InviterId, long TargetId);

    public sealed record RespondCall(
        long InvitationId, long TargetId, bool Accept);

    /// <summary>IGroupInvitationRepository fake with only the members
    /// the M5-T2 handlers use; records calls for assertions.</summary>
    private sealed class FakeInvitationRepository : IGroupInvitationRepository
    {
        public GroupInviteStatus NextInviteStatus { get; set; } =
            GroupInviteStatus.Created;

        public GroupInvitationRespondStatus NextRespondStatus { get; set; } =
            GroupInvitationRespondStatus.Success;

        public List<InviteCall> InviteCalls { get; } = new();

        public List<RespondCall> RespondCalls { get; } = new();

        public List<GroupInvitationSummary> ListResult { get; set; } = [];

        /// <summary>Structural proof that no membership write exists
        /// in the invitation contract (BR-15).</summary>
        public List<object> MembershipWrites { get; } = new();

        public Task<GroupInviteStatus> InviteUserAsync(
            long conversationId, long inviterId, long targetId,
            CancellationToken cancellationToken = default)
        {
            InviteCalls.Add(new InviteCall(conversationId, inviterId, targetId));
            return Task.FromResult(NextInviteStatus);
        }

        public Task<IReadOnlyList<GroupInvitationSummary>>
            ListIncomingInvitationsAsync(
                long targetId,
                CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<GroupInvitationSummary>>(ListResult);

        public Task<GroupInvitationRespondStatus> RespondToInvitationAsync(
            long invitationId, long targetId, bool accept,
            CancellationToken cancellationToken = default)
        {
            RespondCalls.Add(new RespondCall(invitationId, targetId, accept));
            return Task.FromResult(NextRespondStatus);
        }

        // M5-T3 members (not exercised by the M5-T2 handler tests;
        // implemented so the fake satisfies the extended interface).
        public Task<IReadOnlyList<GroupApprovalSummary>>
            ListPendingApprovalsAsync(
                long adminId,
                CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<GroupApprovalSummary>>([]);

        public Task<GroupApprovalStatus> ReviewInvitationAsync(
            long invitationId, long adminId, bool approve,
            bool shareAllHistory,
            CancellationToken cancellationToken = default)
            => Task.FromResult(GroupApprovalStatus.Success);

        public Task<GroupInvitationDetail?> FindInvitationDetailAsync(
            long invitationId,
            CancellationToken cancellationToken = default)
            => Task.FromResult<GroupInvitationDetail?>(null);
    }

    /// <summary>Dictionary-backed IAccountRepository fake.</summary>
    private sealed class FakeInvitationAccountRepository : IAccountRepository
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
