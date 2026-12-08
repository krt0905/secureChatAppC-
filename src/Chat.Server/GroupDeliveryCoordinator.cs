using System.Collections.Concurrent;
using Chat.Server.Core;

namespace Chat.Server;

/// <summary>
/// Production <see cref="IGroupDeliveryCoordinator"/> (M5-T6, approved
/// corrected Approach A): one <see cref="SemaphoreSlim"/> gate per
/// GROUP conversation, created lazily and never removed (bounded by
/// the number of distinct groups the process serves).
///
/// Why the gate exists — decision O5: after a membership revocation
/// COMMITs, no NEW "groups.received" enqueue may target the revoked
/// member. The send path reads the ACTIVE member list and enqueues
/// pushes inside the gate; the revocation path commits its
/// transaction while holding the same gate. Therefore either:
/// - the delivery pass completes BEFORE the revocation commits (the
///   revoked member may still receive an already-authorized push —
///   allowed, no retraction), or
/// - the delivery pass runs AFTER the commit and reads the fresh
///   member list, which no longer contains the revoked member.
///
/// Lock ordering (task §16): database conversation lock → delivery
/// gate → session outbound channel. This class only implements the
/// gate; callers are responsible for acquiring it in the correct
/// order relative to database locks.
///
/// Concurrency notes:
/// - <see cref="ConcurrentDictionary.GetOrAdd"/> with a factory is
///   atomic per key — exactly one semaphore per conversation exists.
/// - Semaphores are created with maxCount 1 (mutual exclusion) and
///   are never disposed while the process runs (a disposed
///   semaphore racing a waiter would throw; the memory cost of one
///   <see cref="SemaphoreSlim"/> per group is negligible).
/// - No global lock: different conversations never contend.
/// </summary>
public sealed class GroupDeliveryCoordinator : IGroupDeliveryCoordinator
{
    private readonly ConcurrentDictionary<long, SemaphoreSlim> _gates = new();

    public async Task<T> WithDeliveryGateAsync<T>(
        long conversationId,
        Func<Task<T>> action,
        CancellationToken cancellationToken = default)
    {
        SemaphoreSlim gate = _gates.GetOrAdd(
            conversationId, _ => new SemaphoreSlim(1, 1));

        await gate.WaitAsync(cancellationToken);

        try
        {
            return await action();
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<T> WithRevocationGateAsync<T>(
        long conversationId,
        Func<Task<T>> action,
        CancellationToken cancellationToken = default)
    {
        // Same gate as the delivery path — that is the whole point:
        // revocation and delivery for one group can never interleave.
        SemaphoreSlim gate = _gates.GetOrAdd(
            conversationId, _ => new SemaphoreSlim(1, 1));

        await gate.WaitAsync(cancellationToken);

        try
        {
            return await action();
        }
        finally
        {
            gate.Release();
        }
    }
}
