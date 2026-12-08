# M5-T6.1a Investigation — Group Delivery Coordinator Concurrency Correction

**Milestone:** M5 · **Task:** T6.1a (INVESTIGATION ONLY) · **Branch:** `userGUIdev` · **Date:** 2026-12-08
**Status:** INVESTIGATION COMPLETE — no production code modified, no migrations, nothing implemented.

**Context:** M5-T6.1's E2 `GroupDeliveryCoordinator` design is **refuted** by the counterexample in this task. This report analyzes the counterexample, identifies the precise linearization points, compares corrected designs, and recommends the smallest safe one.

---

## 1. The E2 counterexample — confirmed valid

The proposed E2 protocol was:

```
Revocation:  DB COMMIT  →  acquire semaphore  →  bump version  →  release
Send:        acquire semaphore  →  snapshot  →  enqueue  →  release
```

The counterexample interleaving:

| Step | Actor | Action | State |
|---|---|---|---|
| 1 | Remove | **DB COMMIT** — `left_at` is now committed; O5's clock has started | revocation committed |
| 2 | Remove | *has not yet acquired the semaphore* (scheduling delay, thread-pool starvation, GC pause, cancellation between COMMIT and acquire) | — |
| 3 | Send | acquires semaphore | — |
| 4 | Send | snapshots recipients — **reads committed post-revocation state, so the revoked member is absent** … **BUT** the send may also be a send whose S4 transaction committed *before* step 1 and whose snapshot was taken *before* step 1; either way, the fatal variant is: the send's snapshot was taken **before** step 1 (pre-revocation list including the revoked member) and the enqueue loop is still executing | — |
| 5 | Send | **enqueues `groups.received` to the revoked member** | **O5 VIOLATED** |
| 6 | Remove | finally acquires semaphore, bumps version | too late |

The precise flaw: **E2 orders the version bump against *future* critical sections only.** A send whose snapshot happened *before* the revocation COMMIT but whose enqueue loop *extends past* the revocation COMMIT is not excluded by anything — the semaphore is acquired by Remove only *after* COMMIT, so the send legally holds the gate during steps 3–5. The claim in M5-T6.1 §5 ("its snapshot was taken under S4's DB synchronization, i.e., before the revocation committed → delivering to them is authorized") was **wrong**: S4 synchronizes *message persistence* against revocation, but the *enqueue* happens after the send transaction committed, outside any DB synchronization — the snapshot-to-enqueue span is unsynchronized against the revocation commit window.

**Conclusion: E2 does not prove O5. A corrected design must make the revocation COMMIT itself the point after which no new enqueue to the revoked member can begin.**

## 2. Precise linearization points (task §2)

Inspected: `GroupSendMessageHandler` (lines 147–296), `ClientSession.TrySend`/`SendLoopAsync` (lines 56–66), `SessionManager` (ConcurrentDictionary, one session/username), `EfGroupRepository` mutation transactions, PostgreSQL commit semantics.

| Event | Current code location | Linearization point |
|---|---|---|
| **Message persistence** | `SavePrivateAsync` inside the send flow (handler lines 188–231) | The COMMIT of the send transaction. Under the accepted S4 design (`FOR SHARE` on the conversations row + membership re-check), this COMMIT is totally ordered against the revocation COMMIT by the row lock. **This point is correct and accepted.** |
| **Membership revocation** | (future) `LeaveGroupAsync`/`RemoveMemberAsync`/`DeleteGroupAsync` — `UPDATE … SET left_at` / `deleted_at` inside the FOR UPDATE transaction | The COMMIT of the revocation transaction. After this instant, PostgreSQL state excludes the member; any *later* DB read observes the revocation. |
| **Recipient enqueue** | handler lines 264–296: snapshot `GetActiveMemberUsernamesAsync` (line 250) then per-recipient `session.TrySend(push)` | **Currently undefined** — the snapshot is an unlocked read at an arbitrary instant, and each `TryWrite` is an independent in-memory event spread over the loop duration. The corrected design must give enqueue a *single* well-defined linearization point ordered after every revocation COMMIT and before every post-revocation enqueue. |

**Key insight:** O5 is a statement about the *enqueue* events, and enqueues are in-memory. Therefore the synchronization that proves O5 must be **in-memory and must be acquired by the revocation path *before* its COMMIT becomes visible as "done"** — i.e., the revocation must hold the delivery gate across its COMMIT, not acquire it after. This is the exact inversion of E2.

## 3. Corrected design candidates (task §8 — at least two compared)

### Approach A — "Revocation holds the gate across COMMIT" (gate-then-commit)

```
Revocation:
  1. BEGIN; SELECT … FOR UPDATE on conversations row; validate; UPDATE left_at
  2. await coordinator.Enter(convId)          // per-group SemaphoreSlim(1,1)
  3. COMMIT                                    // revocation becomes visible
  4. coordinator.Invalidate(convId)            // bump version / clear cache
  5. coordinator.Exit(convId)
```
```
Send (delivery phase, after its S4 persist transaction COMMIT):
  1. await coordinator.Enter(convId)
  2. snapshot = GetActiveMemberUsernamesAsync(convId)   // DB read INSIDE the gate
  3. foreach recipient: TrySend(push)
  4. coordinator.Exit(convId)
```

**Why it proves O5:** the revocation holds the per-group gate from *before* its COMMIT until after its invalidation. Any send's delivery critical section (snapshot+enqueue) is mutually exclusive with that span. Two cases:
- Send's critical section **completes before** the revocation acquires the gate (step 2): then the send's entire snapshot+enqueue finished before the revocation COMMIT (step 3 happens after step 2, and the send finished before step 2) → all enqueues happened before the revocation COMMIT → permitted ("already-enqueued may be delivered").
- Send's critical section **starts after** the revocation released the gate (step 5): the snapshot (step 2 of the send) reads committed post-revocation state → the revoked member is absent → no enqueue. ✔

There is **no third case**: the gate makes "send critical section" and "revocation COMMIT span" disjoint intervals, and O5 only forbids enqueues in the second interval. The counterexample interleaving is now impossible: at step 3 of the counterexample (send acquires semaphore), the revocation either has not yet acquired it (so has not COMMITted — send's snapshot is pre-revocation and its enqueue completes before COMMIT) or has already released it (send's snapshot is post-revocation — revoked member absent).

**Costs / risks:**
- The revocation transaction holds the DB row lock while waiting for the gate if a send's delivery section is in flight (bounded: one DB read + K TryWrites, sub-millisecond typical). **Lock-inversion check:** send's delivery section acquires the gate *after* its DB transaction committed (no DB locks held) → no thread ever holds a DB lock and waits on the gate while another holds the gate and waits on the DB *inside a transaction*. The revocation path is the only one that holds both, and it holds the DB row lock first, gate second — a fixed order (DB → gate) that no other path violates (send: DB-then-release-then-gate). **No deadlock.**
- A gate acquisition failure/cancellation *after* the revocation's UPDATE but *before* COMMIT would leave the transaction open while blocked — must use the revocation's `CancellationToken` and roll back on cancellation (the transaction is validate-then-commit; rollback before COMMIT is always safe, nothing was written durably).
- If the process crashes between COMMIT (step 3) and invalidation (step 4): irrelevant — the gate and version map are in-memory and die with the process; on restart all sessions/queues are empty and snapshots are fresh.

### Approach B — "Commit-ordered enqueue admission" (version check at enqueue, no gate on revocation)

```
Coordinator: per-group long _revocationEpoch (Interlocked.Increment at revocation,
             acquired BEFORE the revocation's COMMIT — i.e., the revocation
             increments the epoch inside the gate-free path but BEFORE COMMIT),
             plus per-send recorded epoch.
Send delivery:
  1. epochAtSnapshot = _revocationEpoch
  2. snapshot (DB read)
  3. foreach recipient: if (_revocationEpoch == epochAtSnapshot) TrySend else abort loop
```
**Verdict: REJECTED.** Incrementing "before COMMIT" does not help — the revocation COMMIT can still land between a send's epoch read (step 1) and its enqueue (step 3) with the *same* epoch value if the increment happened before COMMIT… and if the increment happens *after* COMMIT we are back to the E2 hole. An epoch read *per enqueue* (check inside the loop) shrinks the window to a single `TryWrite` but still does not close it: the epoch can change between the check and the `TryWrite`. Proving O5 with epochs alone requires a check-and-enqueue atomic step, which .NET offers only under a lock — i.e., Approach A's gate in disguise, but with the revocation still acquiring it post-COMMIT → same hole. **Epochs without a mutual-exclusion span spanning the COMMIT cannot prove O5.**

### Approach C — "Enqueue under the revocation-serialized DB read" (per-recipient recheck inside gate)

Same as Approach A but the send re-checks each recipient's membership with a DB query inside the loop, per recipient.
**Verdict: REJECTED as the primary design.** N DB queries per send; and the window between a recipient's recheck and its `TryWrite` is still open unless the whole loop is under a gate that also spans the revocation COMMIT — which is Approach A again, with N× the cost. Strictly dominated by A.

### Approach D — "Serialize the delivery phase through PostgreSQL" (FOR UPDATE per send for snapshot+enqueue)

**Verdict: REJECTED.** Explicitly excluded by the task ("avoid serializing every group message through PostgreSQL FOR UPDATE unless proven necessary") and unnecessary given A.

## 4. Recommended smallest safe design — Approach A

**`GroupDeliveryCoordinator` (corrected):**

```csharp
public sealed class GroupDeliveryCoordinator
{
    private readonly ConcurrentDictionary<long, SemaphoreSlim> _gates = new();

    private SemaphoreSlim Gate(long conversationId) =>
        _gates.GetOrAdd(conversationId, _ => new SemaphoreSlim(1, 1));

    // Send delivery phase (AFTER the persist transaction committed):
    public async Task DeliverToGroupAsync(long conversationId, Func<Task> deliver)
    {
        SemaphoreSlim gate = Gate(conversationId);
        await gate.WaitAsync();
        try { await deliver(); }          // snapshot + enqueue loop
        finally { gate.Release(); }
    }

    // Revocation path: enter BEFORE COMMIT, invalidate INSIDE, exit after:
    public async Task<T> WithRevocationGateAsync<T>(
        long conversationId, Func<Task<T>> commitAndInvalidate)
    {
        SemaphoreSlim gate = Gate(conversationId);
        await gate.WaitAsync();
        try
        {
            T result = await commitAndInvalidate();   // COMMIT + version bump
            return result;
        }
        finally { gate.Release(); }
    }
}
```

Integration points:
- `GroupSendMessageHandler`: the existing post-ACK forward block (lines 243–296) becomes the `deliver` delegate. **No change to persist/ACK.**
- Future `LeaveGroupAsync`/`RemoveMemberAsync`/`DeleteGroupAsync` in `EfGroupRepository`: the `BEGIN … FOR UPDATE … UPDATE … COMMIT` sequence is wrapped so the gate is acquired after the row lock and before COMMIT. Because the repository methods own their transactions, the cleanest seam is: the repository exposes the mutation, and the *caller* (handler) wraps it — but the gate must span COMMIT, which lives inside the repository. **Recommended seam:** pass an optional `IGroupDeliveryGate` to the mutation method, or have the repository call the coordinator singleton (registered in DI) around its `CommitAsync`. The repository-internal wrap is smallest: acquire gate after `BeginTransactionAsync` + row lock, release after `CommitAsync`/rollback.

**Lock order (global, all paths):** `conversations row (DB) → group gate (in-memory) → session channels (lock-free)`. The send path touches the DB row (FOR SHARE, released at commit) *then* the gate — same order. No path acquires the gate before a DB lock it still holds except the revocation, which defines the order. **No cycles.**

**Analysis matrix (task §4):**

| Concern | Resolution |
|---|---|
| Lock ordering | DB row → gate → channel; fixed, acyclic (§4 above) |
| Commit failures | Gate released in `finally` on rollback/exception; a failed revocation never bumps the version and never committed → no suppression needed; send snapshots remain valid |
| Cancellation | Gate wait uses the operation's `CancellationToken`; a cancelled revocation rolls back (pre-COMMIT ⇒ nothing durable); a cancelled send's delivery section simply skips remaining enqueues (already-enqueued ones stay, permitted) |
| Process restart | Gate/version state in-memory; restart empties sessions and queues; first post-restart snapshot reads fresh committed state — no stale suppression, no leaked enqueues |
| Concurrent sends | Sends serialize only on the *delivery section* (one DB read + K TryWrites), not on persist; `FOR SHARE` keeps persists concurrent |
| Concurrent removals | Two revocations serialize on the row lock (DB) and then on the gate; each holds the gate across its own COMMIT — the second re-validates under the row lock after the first committed (existing convention) |
| Deadlock risks | None: single gate per group, acquired once per path, released in `finally`; no nested gates (per-group only); DB-then-gate order universal |
| Throughput impact | Uncontended gate ≈ nanoseconds; contended only during a revocation's COMMIT span (rare admin action) or another send's delivery section (sub-ms). Persist (the expensive step) stays fully concurrent. Negligible at the 50-user target |

**Why this is the smallest safe design:** it adds one in-memory primitive, moves the *existing* forward block inside a delegate, and wraps the future revocation COMMIT — no schema change, no per-recipient queries, no new protocol types, no change to persist/ACK/idempotency.

## 5. Deterministic test reproducing the E2 counterexample (task §6)

**Test `Delivery_Counterexample_E2_Reproduced`** (unit test, fakes, no DB — deterministic by construction):

Setup: real `GroupDeliveryCoordinator` (E2 semantics, reconstructed in the test file), fake `SessionManager` with a live session for victim `V`, fake recipient snapshot returning `["V"]`.

Deterministic interleaving via `TaskCompletionSource` barriers:

```
1. removeCommittedGate  = new TaskCompletionSource();   // remove signals COMMIT done
2. sendInsideGate       = new TaskCompletionSource();   // send signals it holds the E2 gate
3. releaseSend          = new TaskCompletionSource();   // test releases the send
```

Steps:
1. Start `sendTask`: acquire E2 gate → signal `sendInsideGate` → **await `releaseSend`** (simulating a slow enqueue loop) → snapshot (pre-revocation list containing V) → `TrySend(V)`.
2. Await `sendInsideGate` (send now holds the gate, enqueue pending).
3. Start `removeTask`: perform the DB COMMIT (against a stub/fake — the COMMIT is represented by setting `removeCommittedGate`), **then** attempt to acquire the E2 gate (E2 acquires post-COMMIT).
4. Await `removeCommittedGate` — **revocation is now committed while the send still holds the gate.**
5. Release `releaseSend` → the send enqueues to V.
6. Assert: **V's fake session received the push AFTER the revocation commit signal** → reproduces the O5 violation under E2. (This test is the *counterexample proof*; it is expected to fail against a corrected coordinator and is kept as a regression guard documenting why the gate must span COMMIT.)

**Test `Delivery_Counterexample_Blocked_By_Corrected_Coordinator`** — identical interleaving against Approach A: the revocation acquires the gate *before* its COMMIT, so step 3's gate acquisition blocks until the send releases; the send's enqueue (step 5) completes *before* the revocation COMMIT signal → assert V received the push **before** the commit signal (permitted) and that no enqueue occurs after it.

## 6. Deterministic test plan proving the corrected guarantee (task §7)

Unit tests (fakes, no DB — fully deterministic via barriers):

| # | Test | Technique | Assertion |
|---|---|---|---|
| U1 | `Delivery_Counterexample_E2_Reproduced` | §5 barriers | documents the E2 flaw (fails on E2, passes on A) |
| U2 | `Delivery_Counterexample_Blocked_By_Corrected_Coordinator` | §5 barriers | enqueue strictly before revocation COMMIT signal |
| U3 | `Send_Enqueue_After_RevocationCommit_Is_Blocked` | barriers: revocation acquires gate → COMMIT signal → release; send starts delivery section after | snapshot post-revocation → V absent → zero `TrySend(V)` |
| U4 | `Concurrent_Sends_Serialize_Only_Delivery_Section` | two sends, barrier inside delivery | both complete; persist calls were concurrent (persist not under gate) |
| U5 | `Commit_Failure_Releases_Gate_No_Suppression` | revocation throws before COMMIT inside gate | gate released; subsequent send snapshots normally |
| U6 | `Cancellation_During_GateWait_RollsBack` | cancel revocation while awaiting gate | no COMMIT, gate free, no version bump |
| U7 | `Gate_Span_Commit_Invariant` | assert via instrumentation fake: gate is held at the moment COMMIT executes | structural proof the gate spans COMMIT |
| U8 | `Restart_Semantics` | new coordinator instance | no stale state; first snapshot fresh |

Integration tests (PostgreSQL `securechat_test`, per-class tags, FK-safe cleanup):

| # | Test | Technique | Assertion |
|---|---|---|---|
| I1 | `Remove_Then_Send_VictimNeverEnqueued` | sequential: remove commits → send | send's snapshot excludes victim; zero enqueue to victim's session fake |
| I2 | `Send_Committed_Before_Remove_VictimMayReceiveOneInFlight` | barrier-pinned: send's persist tx commits, delivery section starts, remove's row lock waits, send delivery completes, remove commits | victim receives ≤1 push, enqueued before COMMIT (permitted) |
| I3 | `Remove_Vs_Send_Repeat20_NoViolation` | 20 iterations, barrier-randomized order | invariant: every enqueue to victim happened before the revocation COMMIT timestamp (captured via test clock) |
| I4 | `Concurrent_Removes_Serialize_NoDeadlock` | two removes, `Task.WhenAll` + timeout | both complete; exactly one interval closed each; gate released |
| I5 | `SoftDelete_Span_Gate_CancelledInvitations` | delete under corrected gate | invitations CANCELLED atomically; subsequent send → GroupNotFound; zero enqueues post-delete |
| I6 | `FourWay_NoDeadlock_With_Gate` | leave+remove+role+delete + sends concurrently, timeout guard | completes; invariants hold |
| I7 | `GroupMessaging_Regression` | existing suite | all existing group messaging/history tests stay green |

## 7. Remaining risks

1. **Revocation latency:** the revocation now waits for at most one in-flight delivery section (sub-ms typical) while holding the DB row lock — bounded, same class of wait the approve path already accepts.
2. **Repository seam:** wrapping COMMIT inside the gate requires the gate to be reachable from `EfGroupRepository` (DI singleton injection). If the team prefers keeping the repository DI-pure, the alternative is moving the COMMIT decision to the handler — a larger refactor; the repository-injected gate is smaller and is the recommendation.
3. **Single-server assumption:** unchanged from M5-T6.1 (approved deployment); multi-server would need distributed coordination.
4. **Fairness:** `SemaphoreSlim` is not FIFO; a starved send could theoretically be repeatedly preempted by back-to-back revocations — practically impossible (revocations are rare admin actions); noted, not mitigated.
5. All M5-T6.1 risks that do not concern the delivery gate (retry-after-revocation idempotency, client UI staleness, coordinator memory) remain as documented there.

## 8. Recommended implementation plan (for approval — NOT started)

1. **T6.1a-a**: `GroupDeliveryCoordinator` (corrected, Approach A) + DI registration + unit tests U1–U8.
2. **T6.1a-b**: wire the send delivery section in `GroupSendMessageHandler` through the coordinator.
3. **T6.1a-c**: (with M5-T6 implementation) wrap leave/remove/role/delete COMMITs in `WithRevocationGateAsync`; integration tests I1–I7.
4. **T6.1a-d**: DECISION_OVERRIDES row recording the corrected linearization: *"The revocation path acquires the per-group delivery gate BEFORE its COMMIT and invalidates inside the gate; the send's snapshot+enqueue section runs under the same gate after its persist transaction committed."*

No migrations. ~2 production files + tests for this correction alone.

---

**Scope compliance:** no production code modified, no migrations, no Group Management implemented, no M5 Final Verification, M5 not frozen. Only file changed: this report, committed separately.
