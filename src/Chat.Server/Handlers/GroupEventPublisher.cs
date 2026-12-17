using Chat.Protocol;
using Chat.Server.Core;
using Chat.Server.Core.Groups;
using Microsoft.Extensions.Logging;

namespace Chat.Server.Handlers;

/// <summary>
/// Publishes "groups.event" push notifications after a successful
/// group-management DB commit (M6-T3, O3 — deferred from M5-T6).
///
/// Delivery guarantees (mirroring the approved group-message delivery
/// semantics):
/// - POST-COMMIT ONLY: events are emitted after the management
///   operation returned <see cref="GroupManagementOutcome.Success"/> —
///   a failed/rolled-back operation never notifies anyone;
/// - AUTHORIZED RECIPIENTS ONLY: the member list is read INSIDE the
///   per-group delivery gate AFTER the commit, so a removed member is
///   already excluded (O5: after the revocation COMMIT, no NEW enqueue
///   targets the revoked member) and former members can never receive
///   a live push;
/// - NO DUPLICATE PUSH: idempotent retries never reach this class —
///   the handlers emit only on the Success outcome, which a retry of
///   an already-applied operation does not produce (NotActiveMember /
///   GroupNotFound instead);
/// - NO MEMBERSHIP LEAK: each event names exactly one target member;
///   recipients never receive the full member list;
/// - TrySend only enqueues into a bounded channel — no socket I/O
///   under the gate (lock ordering: DB lock → gate → outbound
///   channel).
/// </summary>
public sealed class GroupEventPublisher
{
    private readonly IGroupRepository _groups;
    private readonly IMessageRepository _messages;
    private readonly SessionManager _sessions;
    private readonly IGroupDeliveryCoordinator _delivery;
    private readonly ILogger<GroupEventPublisher> _logger;

    public GroupEventPublisher(
        IGroupRepository groups,
        IMessageRepository messages,
        SessionManager sessions,
        IGroupDeliveryCoordinator delivery,
        ILogger<GroupEventPublisher> logger)
    {
        _groups = groups;
        _messages = messages;
        _sessions = sessions;
        _delivery = delivery;
        _logger = logger;
    }

    /// <summary>
    /// Publishes one group event to every ONLINE ACTIVE member except
    /// the actor. Fire-safe: a delivery failure must never fail the
    /// management operation that already committed.
    /// </summary>
    /// <param name="eventType">One of <see cref="GroupEventTypes"/>.</param>
    /// <param name="conversationId">The GROUP conversation id.</param>
    /// <param name="groupName">The group's name (immutable in P0).</param>
    /// <param name="actorUsername">The authenticated user who performed
    /// the operation (excluded from delivery; they got the ACK).</param>
    /// <param name="targetUsername">The member the event is about.</param>
    /// <param name="newRole">The new role for role_changed events;
    /// null otherwise.</param>
    /// <param name="actorDisplayName">Display name of the actor for
    /// the system notification (RULE 15 — clients render display
    /// names, never login usernames). Empty when unknown.</param>
    /// <param name="targetDisplayName">Display name of the target
    /// member for the system notification. Empty when unknown.</param>
    /// <param name="actorAccountId">Stable account id of the actor —
    /// stored as sender_account_id of the durable SYSTEM row (the
    /// column is NOT NULL). Required for persistence.</param>
    /// <param name="systemText">Server-formatted Vietnamese system
    /// notification text (display names only). When non-empty the
    /// event is ALSO persisted as a durable SYSTEM message row in the
    /// group history and pushed to online members as a
    /// groups.received event carrying the real message id (so the
    /// client's history/live dedup by message id prevents
    /// duplicates). Empty = push-only legacy behavior (no
    /// persistence) — used by paths that have no formatted text.</param>
    public async Task PublishAsync(
        string eventType,
        long conversationId,
        string groupName,
        string actorUsername,
        string targetUsername,
        string? newRole = null,
        CancellationToken cancellationToken = default,
        string actorDisplayName = "",
        string targetDisplayName = "",
        long actorAccountId = 0,
        string systemText = "")
    {
        try
        {
            // A soft-deleted group has no authorized recipients.
            CreatedGroup? group = await _groups.FindGroupByIdAsync(
                conversationId, cancellationToken);

            if (group is null)
                return;

            // GROUP SYSTEM NOTIFICATIONS: persist the durable SYSTEM
            // row BEFORE the live push so the push can carry the real
            // message id (client dedup by message id then merges the
            // live push and the later history fetch without
            // duplicates). A persistence failure is logged and
            // swallowed — the management operation IS committed and
            // must not fail; the ephemeral groups.event push below
            // still informs online members.
            long systemMessageId = 0;
            DateTimeOffset systemCreatedAt = DateTimeOffset.UtcNow;

            if (!string.IsNullOrWhiteSpace(systemText) && actorAccountId > 0)
            {
                // Deterministic idempotency token: one event record
                // per committed management action. The event identity
                // (conversation + event type + actor + target) maps
                // to exactly one operationId, so a handler retry that
                // somehow reaches this point twice cannot write a
                // second row.
                Guid operationId = DeriveSystemOperationId(
                    conversationId, eventType, actorAccountId, targetUsername);

                try
                {
                    GroupSendAuthorization saved = await _messages
                        .SaveGroupSystemMessageAsync(
                            conversationId,
                            actorAccountId,
                            operationId,
                            systemText,
                            cancellationToken);

                    if (saved.Message is not null)
                    {
                        systemMessageId = saved.Message.Id;
                        systemCreatedAt = saved.Message.CreatedAt;
                    }

                    if (saved.Status == GroupSendAuthorizationStatus.Failed)
                    {
                        _logger.LogWarning(
                            "Durable SYSTEM message for {EventType} in conversation {ConversationId} could not be persisted; online members still receive the ephemeral push.",
                            eventType, conversationId);
                    }
                }
                catch (Exception ex) when (
                    ex is InvalidOperationException
                        or System.Data.Common.DbException)
                {
                    // A persistence failure must never block the live
                    // delivery of the already-committed event.
                    _logger.LogWarning(ex,
                        "Durable SYSTEM message for {EventType} in conversation {ConversationId} failed; online members still receive the ephemeral push.",
                        eventType, conversationId);
                }
            }

            await _delivery.WithDeliveryGateAsync(
                conversationId,
                async () =>
                {
                    IReadOnlyList<string> memberUsernames =
                        await _groups.GetActiveMemberUsernamesAsync(
                            conversationId, cancellationToken);

                    var push = ChatMessageExtensions.Create(
                        MessageTypes.GroupsEvent,
                        string.Empty,
                        new Contracts.GroupEvent(
                            eventType,
                            conversationId,
                            groupName,
                            actorUsername,
                            targetUsername,
                            newRole,
                            actorDisplayName,
                            targetDisplayName));

                    // GROUP SYSTEM NOTIFICATIONS: when the event was
                    // persisted, online members ALSO receive the
                    // durable row as a groups.received push (real
                    // message id, MessageType = "SYSTEM") so the open
                    // conversation renders it immediately — identical
                    // to a row fetched later by history.
                    ChatMessage? systemPush = null;

                    if (systemMessageId > 0)
                    {
                        systemPush = ChatMessageExtensions.Create(
                            MessageTypes.GroupsReceived,
                            string.Empty,
                            new Contracts.GroupReceivedEvent(
                                systemMessageId,
                                conversationId,
                                groupName,
                                actorAccountId,
                                actorUsername,
                                systemText,
                                systemCreatedAt,
                                MessageType: "SYSTEM",
                                SenderDisplayName: actorDisplayName));
                    }

                    int count = 0;

                    foreach (string username in memberUsernames)
                    {
                        // The actor already got the management_result
                        // ACK — never a duplicate push.
                        if (string.Equals(
                                username, actorUsername,
                                StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        IChatSession? memberSession = _sessions.Get(username);

                        if (memberSession is null)
                            continue;

                        if (memberSession.TrySend(push))
                            count++;

                        if (systemPush is not null)
                            memberSession.TrySend(systemPush);
                    }

                    return count;
                },
                cancellationToken);
        }
        catch (Exception ex) when (
            ex is InvalidOperationException or System.Data.Common.DbException)
        {
            // The operation IS committed; a delivery failure must not
            // fail it (same semantics as group message delivery).
        }
    }

    /// <summary>GROUP SYSTEM NOTIFICATIONS: derives a deterministic
    /// idempotency token from the event identity (conversation,
    /// event type, actor, target). The same committed action always
    /// maps to the same operationId, so a retried publish cannot
    /// create a second durable SYSTEM row. SHA-256 of the identity
    /// string, first 16 bytes become the GUID (deterministic, no
    /// RFC 4122 version bits needed — the column only requires
    /// uniqueness per sender).</summary>
    private static Guid DeriveSystemOperationId(
        long conversationId,
        string eventType,
        long actorAccountId,
        string targetUsername)
    {
        string identity =
            $"group-system:{conversationId}:{eventType}:{actorAccountId}:{targetUsername ?? string.Empty}";

        byte[] hash =
            System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(identity));

        return new Guid(hash.AsSpan(0, 16));
    }

    /// <summary>
    /// Publishes a group_deleted event to the group's ONLINE members
    /// (except the actor) after a successful soft-delete commit
    /// (M6-T3, O3). The group row is already soft-deleted at this
    /// point, so the live-group check in <see cref="PublishAsync"/>
    /// would skip the push; this variant reads the member list
    /// directly inside the delivery gate — the members were
    /// authorized until the commit that ended the group, and the
    /// per-group gate serializes against any concurrent delivery.
    /// </summary>
    public async Task PublishGroupDeletedAsync(
        long conversationId,
        string actorUsername,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await _delivery.WithDeliveryGateAsync(
                conversationId,
                async () =>
                {
                    IReadOnlyList<string> memberUsernames =
                        await _groups.GetActiveMemberUsernamesAsync(
                            conversationId, cancellationToken);

                    var push = ChatMessageExtensions.Create(
                        MessageTypes.GroupsEvent,
                        string.Empty,
                        new Contracts.GroupEvent(
                            Contracts.GroupEventTypes.GroupDeleted,
                            conversationId,
                            string.Empty,
                            actorUsername,
                            string.Empty,
                            null));

                    int count = 0;

                    foreach (string username in memberUsernames)
                    {
                        if (string.Equals(
                                username, actorUsername,
                                StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        IChatSession? memberSession = _sessions.Get(username);

                        if (memberSession is not null &&
                            memberSession.TrySend(push))
                        {
                            count++;
                        }
                    }

                    return count;
                },
                cancellationToken);
        }
        catch (Exception ex) when (
            ex is InvalidOperationException or System.Data.Common.DbException)
        {
            // The delete IS committed; a delivery failure must not
            // fail it.
        }
    }
}
