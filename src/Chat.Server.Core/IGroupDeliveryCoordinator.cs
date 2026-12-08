namespace Chat.Server.Core;

/// <summary>
/// Per-group delivery gate (M5-T6, approved corrected Approach A).
///
/// The coordinator serializes the two operations that must never
/// interleave for one GROUP conversation:
///
/// 1. SEND DELIVERY — after a group message is persisted and the
///    sender ACKed, the handler reads the fresh ACTIVE member list
///    and enqueues "groups.received" pushes INSIDE the gate.
///
/// 2. MEMBERSHIP REVOCATION — a leave/remove/role-change/soft-delete
///    transaction acquires the gate BEFORE its COMMIT, so a
///    revocation that commits can never be followed by a delivery
///    pass that still sees the revoked member as ACTIVE (decision
///    O5: after the revocation COMMIT, no NEW "groups.received"
///    enqueue may target the revoked member).
///
/// Lock ordering (mandatory, task §16): database conversation lock →
/// delivery gate → session outbound channel. The gate is NEVER held
/// while performing socket I/O (TrySend only enqueues into a bounded
/// channel, which is allowed) and never held across unrelated
/// database mutations. Implementations must be safe for concurrent
/// use across conversations (per-conversation gates, no global lock).
/// </summary>
public interface IGroupDeliveryCoordinator
{
    /// <summary>
    /// Runs <paramref name="action"/> while holding the delivery gate
    /// for <paramref name="conversationId"/>. Used by the send path:
    /// read the fresh ACTIVE member list and enqueue pushes inside
    /// the gate. Concurrent sends for the same group serialize here
    /// (they are already persisted before entering); sends for
    /// different groups proceed in parallel.
    /// </summary>
    Task<T> WithDeliveryGateAsync<T>(
        long conversationId,
        Func<Task<T>> action,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Runs <paramref name="action"/> while holding the delivery gate
    /// for <paramref name="conversationId"/>. Used by revocation
    /// paths: the action performs the final validation, the
    /// conditional UPDATE and the transaction COMMIT while the gate
    /// is held, so no delivery pass can observe the pre-revocation
    /// member list after the revocation became visible (O5). The
    /// gate is released after the action completes (commit or
    /// rollback).
    /// </summary>
    Task<T> WithRevocationGateAsync<T>(
        long conversationId,
        Func<Task<T>> action,
        CancellationToken cancellationToken = default);
}
