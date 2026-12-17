using System.Text.Json;
using Chat.Protocol;
using Chat.Server;
using Chat.Server.Core;
using Chat.Server.Core.Auth;
using Chat.Server.Core.Groups;
using Chat.Server.Core.Profiles;
using Chat.Server.Handlers;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Chat.Server.Tests;

/// <summary>
/// M5-T3 handler tests for groups.list_approvals and
/// groups.review_invitation (P0 GROUP-01 workflow). Pure in-memory —
/// no TCP, no TLS, no PostgreSQL. Covers: unauthenticated rejection
/// for both operations, admin id forwarding from the authenticated
/// identity, missing payload, RequestId correlation, dispatcher
/// routing for both message types, empty and non-empty approval
/// queues, unknown caller, and the full status→error-code mapping
/// (NotAdmin, InvalidState, GroupNotFound, AlreadyMember, GroupFull,
/// Failed). Persistence-level behavior (transactions, locking,
/// capacity races) is verified against PostgreSQL in
/// GroupApprovalIntegrationTests.
/// </summary>
public class GroupApprovalHandlerTests : IDisposable
{
    private readonly ServiceProvider _provider;
    private readonly FakeApprovalRepository _invitations = new();
    private readonly FakeApprovalAccountRepository _accounts = new();

    public GroupApprovalHandlerTests()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IGroupInvitationRepository>(_invitations);
        services.AddSingleton<IAccountRepository>(_accounts);
        // GROUP SYSTEM NOTIFICATIONS: the review handler resolves
        // display names for the durable SYSTEM message via the
        // profile repository (inert fake — empty profiles).
        services.AddSingleton<IUserProfileRepository>(
            new FakeUserProfileRepository());
        // M6-T3 (O3): the review handler publishes member_added push
        // events after an approved review commits. The publisher is
        // inert here (no sessions registered, empty fake repository).
        services.AddSingleton<GroupEventPublisher>(new GroupEventPublisher(
            new FakeGroupMessagingGroupRepository(),
            new FakeMessageRepository(),
            new SessionManager(),
            new GroupDeliveryCoordinator(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<GroupEventPublisher>.Instance));
        services.AddSingleton<GroupListApprovalsHandler>();
        services.AddSingleton<GroupReviewInvitationHandler>();
        // Mirror ServerServiceConfig: the dispatcher resolves
        // IEnumerable<IMessageHandler>, so each handler must also be
        // registered under the interface.
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<GroupListApprovalsHandler>());
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<GroupReviewInvitationHandler>());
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

    private static Contracts.GroupsApprovalResult? ReadResult(
        FakeMessageContext context)
    {
        ChatMessage? sent = context.SingleSent();

        if (sent is null || sent.Type != MessageTypes.GroupsApprovalResult)
            return null;

        return sent.GetPayload<Contracts.GroupsApprovalResult>();
    }

    private void SeedCaller(string username = "alice", long id = 1)
    {
        _accounts.Accounts[username] = new AccountRecord(
            id, username, username.ToUpperInvariant(), [], [], 600_000);
    }

    // ------------------------------------------------------------------
    // Authentication
    // ------------------------------------------------------------------

    [Fact]
    public async Task ListApprovals_Unauthenticated_Rejects()
    {
        var context = new FakeMessageContext();

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsListApprovals,
                new Contracts.GroupListApprovalsRequest()));

        Assert.True(handled);

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.GroupApprovalStatus.Unauthorized, result.ErrorCode);
    }

    [Fact]
    public async Task Review_Unauthenticated_Rejects()
    {
        var context = new FakeMessageContext();

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsReviewInvitation,
                new Contracts.GroupReviewInvitationRequest(5, true, false)));

        Assert.True(handled);

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.GroupApprovalStatus.Unauthorized, result.ErrorCode);
        Assert.Empty(_invitations.ReviewCalls);
    }

    // ------------------------------------------------------------------
    // Admin id forwarding (identity from session, never client input)
    // ------------------------------------------------------------------

    [Fact]
    public async Task Review_Admin_ForwardsResolvedIdsAndChoice()
    {
        SeedCaller("alice", 1);
        _invitations.NextReviewStatus = GroupApprovalStatus.Success;

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsReviewInvitation,
                new Contracts.GroupReviewInvitationRequest(
                    5, Approve: true, ShareAllHistory: true)));

        Assert.True(handled);

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.True(result!.Success);

        var call = Assert.Single(_invitations.ReviewCalls);
        Assert.Equal(5, call.InvitationId);
        Assert.Equal(1, call.AdminId);
        Assert.True(call.Approve);
        Assert.True(call.ShareAllHistory);
    }

    [Fact]
    public async Task Review_Reject_ForwardsApproveFalse()
    {
        SeedCaller("alice", 1);
        _invitations.NextReviewStatus = GroupApprovalStatus.Success;

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsReviewInvitation,
                new Contracts.GroupReviewInvitationRequest(
                    5, Approve: false, ShareAllHistory: true)));

        Assert.True(handled);

        var call = Assert.Single(_invitations.ReviewCalls);
        Assert.False(call.Approve);
    }

    [Fact]
    public async Task Review_MalformedPayload_RejectsAsInvalidRequest()
    {
        SeedCaller();

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        // invitationId as a string → JsonException → invalid_request.
        // (Missing bool properties bind to false in .NET 8, so a
        // partially-shaped payload is still a valid request.)
        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsReviewInvitation,
                new { invitationId = "not-a-number" }));

        Assert.True(handled);

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.Equal(Contracts.GroupApprovalStatus.InvalidRequest, result!.ErrorCode);
        Assert.Empty(_invitations.ReviewCalls);
    }

    // ------------------------------------------------------------------
    // Status → error-code mapping
    // ------------------------------------------------------------------

    [Theory]
    [InlineData(GroupApprovalStatus.NotFound, Contracts.GroupApprovalStatus.InvitationNotFound)]
    [InlineData(GroupApprovalStatus.NotAdmin, Contracts.GroupApprovalStatus.NotAdmin)]
    [InlineData(GroupApprovalStatus.InvalidState, Contracts.GroupApprovalStatus.InvalidState)]
    [InlineData(GroupApprovalStatus.GroupNotFound, Contracts.GroupApprovalStatus.GroupNotFound)]
    [InlineData(GroupApprovalStatus.AlreadyMember, Contracts.GroupApprovalStatus.AlreadyMember)]
    [InlineData(GroupApprovalStatus.GroupFull, Contracts.GroupApprovalStatus.GroupFull)]
    [InlineData(GroupApprovalStatus.Failed, Contracts.GroupApprovalStatus.Unavailable)]
    public async Task Review_StatusMapping_MapsToErrorCodes(
        GroupApprovalStatus status, string expectedCode)
    {
        SeedCaller();
        _invitations.NextReviewStatus = status;

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsReviewInvitation,
                new Contracts.GroupReviewInvitationRequest(5, true, false)));

        Assert.True(handled);

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(expectedCode, result.ErrorCode);
    }

    // ------------------------------------------------------------------
    // List content
    // ------------------------------------------------------------------

    [Fact]
    public async Task ListApprovals_Empty_Succeeds()
    {
        SeedCaller();
        _invitations.ApprovalsResult = [];

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsListApprovals,
                new Contracts.GroupListApprovalsRequest()));

        Assert.True(handled);

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.Empty(result.Items);
    }

    [Fact]
    public async Task ListApprovals_ReturnsQueueRows()
    {
        SeedCaller();
        _invitations.ApprovalsResult =
        [
            new GroupApprovalSummary(
                7, 10, "Team A", "bob", "carol",
                DateTimeOffset.UtcNow.AddMinutes(-5))
        ];

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsListApprovals,
                new Contracts.GroupListApprovalsRequest()));

        Assert.True(handled);

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.Single(result.Items);

        var item = result.Items[0];
        Assert.Equal(7, item.InvitationId);
        Assert.Equal(10, item.ConversationId);
        Assert.Equal("Team A", item.GroupName);
        Assert.Equal("bob", item.InvitedUsername);
        Assert.Equal("carol", item.InviterUsername);
    }

    [Fact]
    public async Task ListApprovals_UnknownCaller_Rejects()
    {
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("ghost");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsListApprovals,
                new Contracts.GroupListApprovalsRequest()));

        Assert.True(handled);

        var result = ReadResult(context);
        Assert.NotNull(result);
        Assert.Equal(Contracts.GroupApprovalStatus.Unauthorized, result!.ErrorCode);
    }

    // ------------------------------------------------------------------
    // Correlation & routing
    // ------------------------------------------------------------------

    [Fact]
    public async Task Review_Response_PreservesEnvelopeRequestId()
    {
        SeedCaller();
        _invitations.NextReviewStatus = GroupApprovalStatus.Success;

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsReviewInvitation,
                new Contracts.GroupReviewInvitationRequest(5, true, false),
                requestId: "corr-m5t3-review"));

        Assert.True(handled);

        ChatMessage? sent = context.SingleSent();
        Assert.NotNull(sent);
        Assert.Equal(MessageTypes.GroupsApprovalResult, sent!.Type);
        Assert.Equal("corr-m5t3-review", sent.RequestId);
    }

    [Fact]
    public async Task ListApprovals_Response_PreservesEnvelopeRequestId()
    {
        SeedCaller();

        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsListApprovals,
                new Contracts.GroupListApprovalsRequest(),
                requestId: "corr-m5t3-list"));

        Assert.True(handled);

        ChatMessage? sent = context.SingleSent();
        Assert.NotNull(sent);
        Assert.Equal(MessageTypes.GroupsApprovalResult, sent!.Type);
        Assert.Equal("corr-m5t3-list", sent.RequestId);
    }

    [Fact]
    public async Task Dispatcher_RoutesGroupsListApprovals_ToHandler()
    {
        var handler = _provider.GetRequiredService<GroupListApprovalsHandler>();

        Assert.Equal(MessageTypes.GroupsListApprovals, handler.MessageType);
        Assert.Same(handler, Dispatcher.FindHandler(MessageTypes.GroupsListApprovals));
    }

    [Fact]
    public async Task Dispatcher_RoutesGroupsReviewInvitation_ToHandler()
    {
        var handler = _provider.GetRequiredService<GroupReviewInvitationHandler>();

        Assert.Equal(MessageTypes.GroupsReviewInvitation, handler.MessageType);
        Assert.Same(handler, Dispatcher.FindHandler(MessageTypes.GroupsReviewInvitation));
    }

    // ------------------------------------------------------------------
    // In-memory fakes
    // ------------------------------------------------------------------

    public sealed record ReviewCall(
        long InvitationId, long AdminId, bool Approve, bool ShareAllHistory);

    /// <summary>IGroupInvitationRepository fake with only the members
    /// the M5-T3 handlers use; records calls for assertions.</summary>
    private sealed class FakeApprovalRepository : IGroupInvitationRepository
    {
        public GroupApprovalStatus NextReviewStatus { get; set; } =
            GroupApprovalStatus.Success;

        public List<ReviewCall> ReviewCalls { get; } = new();

        public List<GroupApprovalSummary> ApprovalsResult { get; set; } = [];

        public Task<GroupInviteStatus> InviteUserAsync(
            long conversationId, long inviterId, long targetId,
            CancellationToken cancellationToken = default)
            => Task.FromResult(GroupInviteStatus.Created);

        public Task<IReadOnlyList<GroupInvitationSummary>>
            ListIncomingInvitationsAsync(
                long targetId,
                CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<GroupInvitationSummary>>([]);

        public Task<GroupInvitationRespondStatus> RespondToInvitationAsync(
            long invitationId, long targetId, bool accept,
            CancellationToken cancellationToken = default)
            => Task.FromResult(GroupInvitationRespondStatus.Success);

        public Task<IReadOnlyList<GroupApprovalSummary>>
            ListPendingApprovalsAsync(
                long adminId,
                CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<GroupApprovalSummary>>(ApprovalsResult);

        public Task<GroupApprovalStatus> ReviewInvitationAsync(
            long invitationId, long adminId, bool approve,
            bool shareAllHistory,
            CancellationToken cancellationToken = default)
        {
            ReviewCalls.Add(new ReviewCall(
                invitationId, adminId, approve, shareAllHistory));
            return Task.FromResult(NextReviewStatus);
        }

        public Task<GroupInvitationDetail?> FindInvitationDetailAsync(
            long invitationId,
            CancellationToken cancellationToken = default)
            => Task.FromResult<GroupInvitationDetail?>(null);
    }

    /// <summary>Dictionary-backed IAccountRepository fake.</summary>
    private sealed class FakeApprovalAccountRepository : IAccountRepository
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
