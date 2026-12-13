using Chat.Protocol;
using Chat.Server.Core;
using Chat.Server.Core.Groups;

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
    private readonly SessionManager _sessions;
    private readonly IGroupDeliveryCoordinator _delivery;

    public GroupEventPublisher(
        IGroupRepository groups,
        SessionManager sessions,
        IGroupDeliveryCoordinator delivery)
    {
        _groups = groups;
        _sessions = sessions;
        _delivery = delivery;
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
    public async Task PublishAsync(
        string eventType,
        long conversationId,
        string groupName,
        string actorUsername,
        string targetUsername,
        string? newRole = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            // A soft-deleted group has no authorized recipients.
            CreatedGroup? group = await _groups.FindGroupByIdAsync(
                conversationId, cancellationToken);

            if (group is null)
                return;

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
                            newRole));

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
            // The operation IS committed; a delivery failure must not
            // fail it (same semantics as group message delivery).
        }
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
