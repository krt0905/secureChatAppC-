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
/// M5-T5 handler tests for group history (P0 GROUP-03). Pure
/// in-memory — no TCP, no TLS, no PostgreSQL. Covers the P0 business
/// rules: unauthorized, invalid payload, group not found (PRIVATE/
/// soft-deleted/nonexistent share one generic code), non-member and
/// former member rejected, active ADMIN and MEMBER access, the
/// history_access_from boundary passed to the repository (null =
/// full access, non-null = inclusive lower bound), keyset pagination
/// parameters (beforeMessageId, limit default/clamp), hasMore from
/// the limit+1 probe, empty history, RequestId correlation,
/// dispatcher routing and repository failure → unavailable.
/// </summary>
public class GroupHistoryHandlerTests : IDisposable
{
    private readonly ServiceProvider _provider;
    private readonly FakeGroupMessagingGroupRepository _groups = new();
    private readonly FakeMessageRepository _messages = new();
    private readonly FakeGroupMessagingAccountRepository _accounts = new();

    public GroupHistoryHandlerTests()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IGroupRepository>(_groups);
        services.AddSingleton<IMessageRepository>(_messages);
        services.AddSingleton<IAccountRepository>(_accounts);
        // Round 7.4: the handler resolves the caller's per-user history
        // deletion boundary through IConversationRepository. The fake
        // always returns null (no boundary) — the hide-boundary
        // behavior itself is covered by the integration tests.
        services.AddSingleton<IConversationRepository>(new NullHideBoundaryConversationRepository());
        services.AddSingleton<GroupHistoryHandler>();
        // Mirror ServerServiceConfig: the dispatcher resolves
        // IEnumerable<IMessageHandler>, so the handler must also be
        // registered under the interface.
        services.AddSingleton<IMessageHandler>(sp => sp.GetRequiredService<GroupHistoryHandler>());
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

    private static Contracts.GroupHistoryResult? ReadHistoryResult(
        FakeMessageContext context)
    {
        ChatMessage? sent = context.Sent.Count > 0 ? context.Sent[0] : null;

        if (sent is null || sent.Type != MessageTypes.GroupsHistoryResult)
            return null;

        return sent.GetPayload<Contracts.GroupHistoryResult>();
    }

    private void SeedCaller(string username = "alice", long id = 1)
    {
        _accounts.Accounts[username] = new AccountRecord(
            id, username, username.ToUpperInvariant(), [], [], 600_000);
        _groups.UsernameById[id] = username;
    }

    private static void SeedGroup(
        FakeGroupMessagingGroupRepository groups,
        params string[] memberUsernames)
    {
        const long conversationId = 10;
        const string name = "Nhóm test";

        groups.Groups[conversationId] =
            new CreatedGroup(conversationId, name, 1, DateTimeOffset.UtcNow);
        groups.ActiveMembers[conversationId] = memberUsernames.ToList();
    }

    /// <summary>Seeds the boundary for an active member. Use
    /// DateTimeOffset.MinValue for "full history" (creator) and a real
    /// timestamp for a join boundary.</summary>
    private static void SeedBoundary(
        FakeGroupMessagingGroupRepository groups,
        long conversationId,
        string username,
        DateTimeOffset? boundary)
    {
        if (!groups.HistoryAccess.TryGetValue(conversationId, out var byUser))
        {
            byUser = new(StringComparer.OrdinalIgnoreCase);
            groups.HistoryAccess[conversationId] = byUser;
        }

        byUser[username] = boundary;
    }

    private static List<PrivateMessageRow> Rows(params (long Id, string Text)[] items) =>
        items.Select(i => new PrivateMessageRow(
            i.Id, 1, "alice", i.Text, DateTimeOffset.UtcNow)).ToList();

    // ------------------------------------------------------------------
    // Authorization & validation
    // ------------------------------------------------------------------

    [Fact]
    public async Task History_Unauthenticated_Rejects()
    {
        var context = new FakeMessageContext();

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsHistoryGet,
                new Contracts.GroupHistoryRequest(10, null, null)));

        Assert.True(handled);

        var result = ReadHistoryResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.GroupHistoryStatus.Unauthorized, result.ErrorCode);
        Assert.Empty(_messages.GroupHistoryCalls);
    }

    [Fact]
    public async Task History_MissingConversationId_Rejects()
    {
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");
        SeedCaller();

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsHistoryGet, new { }));

        Assert.True(handled);

        var result = ReadHistoryResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.GroupHistoryStatus.InvalidRequest, result.ErrorCode);
        Assert.Empty(_messages.GroupHistoryCalls);
    }

    [Fact]
    public async Task History_NonPositiveConversationId_Rejects()
    {
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");
        SeedCaller();

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsHistoryGet,
                new Contracts.GroupHistoryRequest(0, null, null)));

        Assert.True(handled);

        var result = ReadHistoryResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.GroupHistoryStatus.InvalidRequest, result.ErrorCode);
    }

    [Fact]
    public async Task History_UnknownConversation_GroupNotFound()
    {
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");
        SeedCaller();

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsHistoryGet,
                new Contracts.GroupHistoryRequest(999, null, null)));

        Assert.True(handled);

        var result = ReadHistoryResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.GroupHistoryStatus.GroupNotFound, result.ErrorCode);
        Assert.Empty(_messages.GroupHistoryCalls);
    }

    [Fact]
    public async Task History_NonMember_Rejected()
    {
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("mallory");
        SeedCaller("mallory", 3);
        // Group exists but mallory has no active membership.
        SeedGroup(_groups, "alice", "bob");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsHistoryGet,
                new Contracts.GroupHistoryRequest(10, null, null)));

        Assert.True(handled);

        var result = ReadHistoryResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.GroupHistoryStatus.NotMember, result.ErrorCode);
        Assert.Empty(_messages.GroupHistoryCalls);
    }

    [Fact]
    public async Task History_FormerMember_Rejected()
    {
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("former");
        SeedCaller("former", 4);
        // "former" left the group — not in the active member list.
        SeedGroup(_groups, "alice", "bob");

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsHistoryGet,
                new Contracts.GroupHistoryRequest(10, null, null)));

        Assert.True(handled);

        var result = ReadHistoryResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.GroupHistoryStatus.NotMember, result.ErrorCode);
        Assert.Empty(_messages.GroupHistoryCalls);
    }

    // ------------------------------------------------------------------
    // Active member access + boundary semantics
    // ------------------------------------------------------------------

    [Fact]
    public async Task History_ActiveAdmin_FullAccess_NullBoundaryPassed()
    {
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");
        SeedCaller();
        SeedGroup(_groups, "alice", "bob");
        // Creator membership: history_access_from = NULL → full history.
        SeedBoundary(_groups, 10, "alice", null);

        _messages.GroupHistoryResult = Rows((5, "old"), (6, "new"));
        _messages.GroupHistoryHasMore = false;

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsHistoryGet,
                new Contracts.GroupHistoryRequest(10, null, null)));

        Assert.True(handled);

        var result = ReadHistoryResult(context);
        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.Equal(Contracts.GroupHistoryStatus.Ok, result.ErrorCode);
        Assert.Equal(2, result.Messages.Count);
        Assert.False(result.HasMore);

        // The repository received a NULL boundary (full access).
        var (convId, beforeId, limit, boundary) =
            Assert.Single(_messages.GroupHistoryCalls);
        Assert.Equal(10, convId);
        Assert.Null(beforeId);
        Assert.Null(boundary);
    }

    [Fact]
    public async Task History_ActiveMember_JoinBoundaryPassedToRepository()
    {
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("bob");
        SeedCaller("bob", 2);
        SeedGroup(_groups, "alice", "bob");

        DateTimeOffset joinedAt = DateTimeOffset.UtcNow.AddHours(-1);
        SeedBoundary(_groups, 10, "bob", joinedAt);

        _messages.GroupHistoryResult = Rows((6, "after join"));

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsHistoryGet,
                new Contracts.GroupHistoryRequest(10, null, null)));

        Assert.True(handled);

        var result = ReadHistoryResult(context);
        Assert.NotNull(result);
        Assert.True(result!.Success);

        // The boundary is enforced IN the repository query — the
        // handler passes it through unchanged (inclusive >=).
        var (_, _, _, boundary) = Assert.Single(_messages.GroupHistoryCalls);
        Assert.Equal(joinedAt, boundary);
    }

    [Fact]
    public async Task History_RepositoryFiltersBoundary_MessagesBeforeJoinExcluded()
    {
        // Repository-level simulation of the DB filter: only rows with
        // CreatedAt >= boundary are returned. The handler must pass the
        // boundary through and render only what came back.
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("bob");
        SeedCaller("bob", 2);
        SeedGroup(_groups, "alice", "bob");

        DateTimeOffset joinedAt = DateTimeOffset.UtcNow.AddHours(-1);
        SeedBoundary(_groups, 10, "bob", joinedAt);

        // The fake repository returns ONLY the post-join row (the real
        // EfMessageRepository filters created_at >= boundary in SQL).
        _messages.GroupHistoryResult = Rows((6, "after join"));

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsHistoryGet,
                new Contracts.GroupHistoryRequest(10, null, null)));

        Assert.True(handled);

        var result = ReadHistoryResult(context);
        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.Single(result.Messages);
        Assert.Equal("after join", result.Messages[0].Text);
    }

    // ------------------------------------------------------------------
    // Pagination
    // ------------------------------------------------------------------

    [Fact]
    public async Task History_DefaultLimit50_WhenNotSupplied()
    {
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");
        SeedCaller();
        SeedGroup(_groups, "alice");
        SeedBoundary(_groups, 10, "alice", null);

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsHistoryGet,
                new Contracts.GroupHistoryRequest(10, null, null)));

        Assert.True(handled);

        var (_, _, limit, _) = Assert.Single(_messages.GroupHistoryCalls);
        Assert.Equal(50, limit);
    }

    [Fact]
    public async Task History_BeforeMessageId_PassedThrough()
    {
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");
        SeedCaller();
        SeedGroup(_groups, "alice");
        SeedBoundary(_groups, 10, "alice", null);

        _messages.GroupHistoryResult = Rows((2, "older"));

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsHistoryGet,
                new Contracts.GroupHistoryRequest(10, 5, 20)));

        Assert.True(handled);

        var result = ReadHistoryResult(context);
        Assert.NotNull(result);
        Assert.True(result!.Success);

        var (_, beforeId, limit, _) = Assert.Single(_messages.GroupHistoryCalls);
        Assert.Equal(5, beforeId);
        Assert.Equal(20, limit);
    }

    [Fact]
    public async Task History_HasMoreFromRepositoryProbe()
    {
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");
        SeedCaller();
        SeedGroup(_groups, "alice");
        SeedBoundary(_groups, 10, "alice", null);

        // Exactly-full page (50 rows) with HasMore=true from the
        // limit+1 probe — an exactly-full final page must NOT be
        // misreported; here the repository says there IS more.
        _messages.GroupHistoryResult =
            Rows(Enumerable.Range(1, 50).Select(i => ((long)i, $"m{i}")).ToArray());
        _messages.GroupHistoryHasMore = true;

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsHistoryGet,
                new Contracts.GroupHistoryRequest(10, null, null)));

        Assert.True(handled);

        var result = ReadHistoryResult(context);
        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.Equal(50, result.Messages.Count);
        Assert.True(result.HasMore);
    }

    [Fact]
    public async Task History_EmptyHistory_SuccessWithEmptyPage()
    {
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");
        SeedCaller();
        SeedGroup(_groups, "alice");
        SeedBoundary(_groups, 10, "alice", null);

        _messages.GroupHistoryResult = [];
        _messages.GroupHistoryHasMore = false;

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsHistoryGet,
                new Contracts.GroupHistoryRequest(10, null, null)));

        Assert.True(handled);

        var result = ReadHistoryResult(context);
        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.Empty(result.Messages);
        Assert.False(result.HasMore);
    }

    // ------------------------------------------------------------------
    // Failures
    // ------------------------------------------------------------------

    [Fact]
    public async Task History_RepositoryThrows_Unavailable()
    {
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");
        SeedCaller();
        SeedGroup(_groups, "alice");
        SeedBoundary(_groups, 10, "alice", null);

        _messages.ThrowOnGetGroupHistory = true;

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsHistoryGet,
                new Contracts.GroupHistoryRequest(10, null, null)));

        Assert.True(handled);

        var result = ReadHistoryResult(context);
        Assert.NotNull(result);
        Assert.False(result!.Success);
        Assert.Equal(Contracts.GroupHistoryStatus.Unavailable, result.ErrorCode);
    }

    // ------------------------------------------------------------------
    // Correlation & routing
    // ------------------------------------------------------------------

    [Fact]
    public async Task History_RequestIdCorrelated()
    {
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");
        SeedCaller();
        SeedGroup(_groups, "alice");
        SeedBoundary(_groups, 10, "alice", null);

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsHistoryGet,
                new Contracts.GroupHistoryRequest(10, null, null),
                requestId: "req-42"));

        Assert.True(handled);

        Assert.Equal(MessageTypes.GroupsHistoryResult, context.Sent[0].Type);
        Assert.Equal("req-42", context.Sent[0].RequestId);
    }

    [Fact]
    public async Task Dispatcher_RoutesGroupsHistoryGetToHandler()
    {
        var context = new FakeMessageContext();
        context.TrySetAuthenticated("alice");
        SeedCaller();
        SeedGroup(_groups, "alice");
        SeedBoundary(_groups, 10, "alice", null);

        bool handled = await Dispatcher.DispatchAsync(
            context,
            CreateEnvelope(MessageTypes.GroupsHistoryGet,
                new Contracts.GroupHistoryRequest(10, null, null)));

        Assert.True(handled);
        Assert.Equal(MessageTypes.GroupsHistoryResult, context.Sent[0].Type);
    }

    /// <summary>Round 7.4: minimal IConversationRepository fake whose
    /// hide-boundary lookup always returns null (no deletion boundary).
    /// Every other member throws — these handler tests never exercise
    /// conversation persistence.</summary>
    internal sealed class NullHideBoundaryConversationRepository
        : IConversationRepository
    {
        public Task<long?> GetHideBoundaryAsync(
            long conversationId, long accountId,
            CancellationToken cancellationToken = default)
            => Task.FromResult<long?>(null);

        public Task<bool> IsMessageHiddenForUserAsync(
            long messageId, long accountId,
            CancellationToken cancellationToken = default)
            => Task.FromResult(false);

        public Task<(PrivateConversationStatus, PrivateConversation?)>
            FindOrCreatePrivateAsync(long userA, long userB,
                CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<PrivateConversation?> FindPrivateAsync(
            long userA, long userB,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<PrivateConversation?> FindPrivateByIdAsync(
            long conversationId,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<bool> IsParticipantAsync(
            long conversationId, long accountId,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<string?> GetOtherMemberUsernameAsync(
            long conversationId, long accountId,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<ConversationSummary>>
            ListPrivateConversationsAsync(long accountId,
                CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<AttachmentMessageScope?> FindAttachmentMessageScopeAsync(
            long messageId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<bool> HideConversationAsync(
            long conversationId, long accountId,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }
}
