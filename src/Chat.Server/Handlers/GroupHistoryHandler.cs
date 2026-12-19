using System.Data.Common;
using Chat.Protocol;
using Chat.Server.Core;
using Chat.Server.Core.Auth;
using Microsoft.Extensions.Logging;

namespace Chat.Server.Handlers;

/// <summary>
/// Handles "groups.history_get" (M5-T5, P0 GROUP-03): an authenticated
/// ACTIVE member of a live GROUP fetches one keyset-paginated page of
/// the group's authorized history.
///
/// Business rules (approved decisions, docs/DECISION_OVERRIDES.md):
/// - only AUTHENTICATED users may request history — the caller id
///   ALWAYS resolves from the authenticated identity, never from a
///   client-supplied field;
/// - the target must be a live GROUP conversation (type = 'GROUP',
///   deleted_at IS NULL): PRIVATE, nonexistent and soft-deleted
///   conversations are rejected with one generic group_not_found
///   (no enumeration of other groups);
/// - only ACTIVE members (left_at IS NULL) may read history — former
///   members and non-members receive the same generic not_member;
/// - the ACTIVE membership's history_access_from boundary is enforced
///   IN the database query (created_at >= boundary, inclusive per
///   decision M5-T3-D02): share_all_history=true → group.created_at;
///   false → the latest interval's joined_at; previous intervals
///   never combine; a null boundary (creator membership) grants full
///   history. Never client-side filtering;
/// - keyset pagination: beforeMessageId=null returns the NEWEST page;
///   otherwise messages with id &lt; beforeMessageId; limit clamped to
///   1..50 (default 50); the page is ordered oldest → newest; hasMore
///   comes from the repository's limit+1 probe so an exactly-full
///   final page is NOT misreported;
/// - soft-deleted messages are excluded.
///
/// Dispatcher note: one message type per handler (M3-T3 lesson);
/// registered in BOTH DI lists in ServerServiceConfig.
/// </summary>
public class GroupHistoryHandler : MessageHandlerBase
{
    /// <summary>Default and maximum page size (approved decision:
    /// keyset pagination, default 50 — same as private history).</summary>
    public const int DefaultLimit = 50;

    private readonly IGroupRepository _groups;
    private readonly IMessageRepository _messages;
    private readonly IAccountRepository _accounts;
    private readonly IConversationRepository _conversations;

    public override string MessageType => MessageTypes.GroupsHistoryGet;

    public GroupHistoryHandler(
        IGroupRepository groups,
        IMessageRepository messages,
        IAccountRepository accounts,
        IConversationRepository conversations,
        ILogger<GroupHistoryHandler> logger)
        : base(logger)
    {
        _groups = groups;
        _messages = messages;
        _accounts = accounts;
        _conversations = conversations;
    }

    public override async Task HandleAsync(
        IMessageContext context,
        ChatMessage message)
    {
        if (!context.IsAuthenticated ||
            string.IsNullOrEmpty(context.AuthenticatedUsername))
        {
            SendResult(context, message.RequestId,
                false, Contracts.GroupHistoryStatus.Unauthorized,
                "Authentication required.", []);
            return;
        }

        if (!TryGetPayload<Contracts.GroupHistoryRequest>(
                message, out var request,
                nameof(Contracts.GroupHistoryRequest.ConversationId)) ||
            request!.ConversationId <= 0)
        {
            SendResult(context, message.RequestId,
                false, Contracts.GroupHistoryStatus.InvalidRequest,
                "A conversation id is required.", []);
            return;
        }

        // Resolve the caller's account id from the authenticated
        // identity (never from a client-supplied field).
        AccountRecord? caller;
        try
        {
            caller = await _accounts.FindByUsernameAsync(
                context.AuthenticatedUsername!, context.CancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbException)
        {
            Logger.LogError(ex,
                "Group history failed resolving caller {Username}.",
                context.AuthenticatedUsername);

            SendResult(context, message.RequestId,
                false, Contracts.GroupHistoryStatus.Unavailable,
                "Could not load the history. Please try again.", []);
            return;
        }

        if (caller is null)
        {
            SendResult(context, message.RequestId,
                false, Contracts.GroupHistoryStatus.Unauthorized,
                "Authentication required.", []);
            return;
        }

        // Server-side authorization: the target must be a live GROUP
        // (PRIVATE/nonexistent/soft-deleted share one generic code —
        // no enumeration) and the caller an ACTIVE member. The
        // boundary then comes from the ACTIVE membership only.
        CreatedGroup? group;
        DateTimeOffset? historyAccessFrom;
        GroupHistoryPage historyPage;

        try
        {
            group = await _groups.FindGroupByIdAsync(
                request.ConversationId, context.CancellationToken);

            if (group is null)
            {
                SendResult(context, message.RequestId,
                    false, Contracts.GroupHistoryStatus.GroupNotFound,
                    "Group not found.", []);
                return;
            }

            historyAccessFrom = await _groups.GetActiveMemberHistoryAccessFromAsync(
                request.ConversationId, caller.Id, context.CancellationToken);

            if (historyAccessFrom is null && !await HasActiveMembershipAsync(
                    request.ConversationId, caller.Id, context.CancellationToken))
            {
                // No ACTIVE membership: non-member or former member —
                // one generic code, no enumeration.
                SendResult(context, message.RequestId,
                    false, Contracts.GroupHistoryStatus.NotMember,
                    "Only active group members can read messages.", []);
                return;
            }

            // Ban enforcement (approved ban decision): a banned user
            // is never an ACTIVE member (the ban ends the membership
            // atomically), so the checks above already reject them —
            // the explicit IsBannedAsync check below is defense in
            // depth for the history path.
            if (await _groups.IsBannedAsync(
                    request.ConversationId, caller.Id, context.CancellationToken))
            {
                SendResult(context, message.RequestId,
                    false, Contracts.GroupHistoryStatus.NotMember,
                    "Only active group members can read messages.", []);
                return;
            }

            // Round 7.4: the caller's per-user history deletion
            // boundary (same semantics as the PRIVATE history —
            // messages with Id <= the boundary are never returned to
            // this caller). Applied IN ADDITION to the membership's
            // history_access_from boundary.
            long? hideBoundary = await _conversations.GetHideBoundaryAsync(
                request.ConversationId, caller.Id, context.CancellationToken);

            historyPage = await _messages.GetGroupHistoryAsync(
                request.ConversationId,
                request.BeforeMessageId,
                request.Limit ?? DefaultLimit,
                historyAccessFrom,
                afterMessageId: hideBoundary,
                // M7-02: per-message visibility (same as private).
                viewerAccountId: caller.Id,
                cancellationToken: context.CancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbException)
        {
            Logger.LogError(ex,
                "Group history failed for conversation {ConversationId}.",
                request.ConversationId);

            SendResult(context, message.RequestId,
                false, Contracts.GroupHistoryStatus.Unavailable,
                "Could not load the history. Please try again.", []);
            return;
        }

        // M7-01: ONE batched reaction lookup for the whole page (never
        // per message). A failure degrades to no summaries — history
        // delivery is never blocked by the reaction strip.
        Dictionary<long, ReactionSummary> reactions;

        try
        {
            reactions = await _messages.GetReactionSummariesAsync(
                historyPage.Page.Select(m => m.Id).ToList(), caller.Id,
                context.CancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbException)
        {
            Logger.LogWarning(ex,
                "Could not load reaction summaries for group {ConversationId}.",
                request.ConversationId);
            reactions = [];
        }

        var items = historyPage.Page
            .Select(m =>
            {
                reactions.TryGetValue(m.Id, out var summary);

                return new Contracts.GroupMessageItem(
                    m.Id,
                    m.SenderAccountId,
                    m.SenderUsername,
                    m.Text,
                    m.CreatedAt,
                    m.MessageType,
                    m.SenderDisplayName,
                    summary?.Counts
                        .Select(c => new Contracts.ReactionCountItem(c.Emoji, c.Count))
                        .ToList(),
                    summary?.ViewerEmoji,
                    // M7-02: recalled rows carry no content and no
                    // reaction summary.
                    m.Recalled);
            })
            .ToList();

        SendResult(context, message.RequestId,
            true, Contracts.GroupHistoryStatus.Ok,
            "History loaded.", items, historyPage.HasMore);
    }

    /// <summary>
    /// Distinguishes "active membership with a null history_access_from
    /// (full access)" from "no active membership at all". The creator's
    /// membership row has history_access_from = NULL and MUST pass.
    /// </summary>
    private async Task<bool> HasActiveMembershipAsync(
        long conversationId,
        long accountId,
        CancellationToken cancellationToken)
    {
        return await _groups.GetActiveMemberRoleAsync(
                conversationId, accountId, cancellationToken) is not null;
    }

    private void SendResult(
        IMessageContext context,
        string requestId,
        bool success,
        string errorCode,
        string messageText,
        IReadOnlyList<Contracts.GroupMessageItem> messages,
        bool hasMore = false)
    {
        context.TrySend(ChatMessageExtensions.Create(
            MessageTypes.GroupsHistoryResult,
            requestId,
            new Contracts.GroupHistoryResult(
                success,
                errorCode,
                messageText,
                messages,
                hasMore)));
    }
}
