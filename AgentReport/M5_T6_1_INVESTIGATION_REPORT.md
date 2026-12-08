# M5-T6.1 Investigation — Membership Revocation, Message Delivery & Admin Capacity Concurrency

**Milestone:** M5 · **Task:** T6.1 (INVESTIGATION ONLY) · **Branch:** `userGUIdev` · **Date:** 2026-12-08
**Status:** INVESTIGATION COMPLETE — no production code modified, no migrations, nothing implemented.

**Approved inputs:** decisions O1–O7 (M5-T6 review). Binding for all designs below.

---

## 1. Source-level evidence

All verified against HEAD `ca1e853`.

### 1.1 Send path (`src/Chat.Server/Handlers/GroupSendMessageHandler.cs`)

| Step | Lines | Detail |
|---|---|---|
| Auth + payload | 68–110 | authenticated identity; `GroupSendRequest` (ConversationId, OperationId, Text 1..4000) |
| Sender resolution | 112–145 | `FindByUsernameAsync` — id from identity, never client-supplied |
| **Authorization** | 147–186 | `FindGroupByIdAsync` (live GROUP) then `GetActiveMemberRoleAsync` (line 153) — **unlocked, AsNoTracking, single SELECT**; this is the only membership check |
| Persist | 188–231 | `SavePrivateAsync` (idempotent on `(sender, operation_id)`, `UX_messages_sender_operation`) — **no membership check inside** |
| ACK | 233–241 | `SendResult(... Ok ...)` |
| Recipient snapshot | 243–262 | `GetActiveMemberUsernamesAsync` (line 250) — **separate unlocked AsNoTracking query**, taken AFTER persist+ACK; failure is logged and swallowed (message stays persisted) |
| Enqueue loop | 264–296 | one `groups.received` push; per recipient `_sessions.Get(username)` + `session.TrySend(push)`; missing session silently skipped |

### 1.2 Delivery mechanics

- `ClientSession.TrySend` (`ClientSession.cs:56`) = `_outgoing.Writer.TryWrite` into a **bounded Channel(100, FullMode.Wait)** — fire-and-forget; false only when completed/full. Actual socket write happens later in `SendLoopAsync` (lines 58–66). **Enqueue ≠ delivery**: once `TryWrite` succeeds, the message is queued and will be written unless the session dies.
- `SessionManager` (`SessionManager.cs`): `ConcurrentDictionary<string, IChatSession>` (OrdinalIgnoreCase), one session per username, `Replace` on new login (old session's auth cleared), `Get` = TryGetValue. **No per-group structure exists.**
- Dispatch model (`server.cs:159–174`): each connection runs `SendLoopAsync` as a separate task; the receive loop `await`s `DispatchAsync` **per connection** — so a single user's requests are serialized, but different users' requests run **concurrently on the thread pool**. There is no global or per-group message pipeline today.

### 1.3 Membership mutation transactions (`EfGroupRepository`)

- `InviteUserAsync` / `RespondToInvitationAsync` / `ReviewInvitationAsync` all: `BEGIN` → `SELECT … FOR UPDATE` on conversations row → validate → mutate → `COMMIT`. Lock-order comment (ReviewInvitationAsync ~648): *"Future operations (leave, remove, role change, soft delete) MUST take the same conversation-row lock first."*
- **No production code writes `left_at` or `deleted_at` today** — every race analyzed below becomes reachable only when M5-T6 lands.
- `UX_conversation_members_active`: unique `(conversation_id, account_id)` **filter `left_at IS NULL`**. `CK_conversation_members_role`: `role IN ('ADMIN','MEMBER')`. `UX_group_join_requests_active`: partial unique on ACTIVE invitation statuses. `CK_group_join_requests_review`: reviewer metadata IFF APPROVED/REJECTED (so a `CANCELLED` transition must keep reviewer fields NULL — satisfied).
- `GetActiveMemberUsernamesAsync` / `GetActiveMemberRoleAsync` / `GetActiveMemberHistoryAccessFromAsync`: all unlocked AsNoTracking reads.

### 1.4 Process/restart facts

- Sessions are **in-memory only** (SDD-010/011): a server restart drops all sessions and all queued channel contents. No persistence of outbound queues → **restart cannot leak post-revocation enqueues** (the queue dies with the process).
- Multi-session per user is out of scope (one session per username; new login replaces old). A revoked member's *replacement* session (re-login) is still resolvable by username — so username-keyed suppression must be time/commit-scoped, not session-scoped (see §6).

## 2. Approved O1–O7 decisions (restated as design inputs)

| ID | Decision | Design consequence |
|---|---|---|
| O1 | Self-demotion allowed only if ≥1 other active ADMIN remains; self-removal = Leave Group | Demote path needs last-admin check for caller == target; no separate "remove self" op |
| O2 | Active ADMIN may remove/demote another active ADMIN; last ADMIN protected | Remove/demote target may be ADMIN → last-admin check applies whenever the mutation reduces the ADMIN count to 0 |
| O3 | Group-management push notifications deferred to M6 | No new `groups.*` event types in M5-T6; only `groups.received` exists |
| O4 | Soft delete transitions ACTIVE invitations (INVITED, WAITING_APPROVAL) → CANCELLED **atomically** with `deleted_at`; terminal history preserved | One transaction: lock row → `UPDATE conversations SET deleted_at` → conditional `UPDATE group_join_requests SET status='CANCELLED' WHERE status IN ('INVITED','WAITING_APPROVAL')` (reviewer fields stay NULL → CK satisfied) |
| O5 | After revocation COMMIT, server must not **enqueue** new group messages to the revoked member; already-enqueued may be delivered; no retraction | Guarantee is at **enqueue time** (`TrySend` call), not socket-write time; needs a synchronization point between revocation commit and the send path's enqueue decisions |
| O6 | Any active ADMIN may soft delete; WPF must confirm | Server: caller role check under lock; client: confirmation dialog (implementation task) |
| O7 | **1 ≤ active ADMINs ≤ 3** while group active; max 50 members incl. ADMINs | New invariant pair MIN=1/MAX=3 on `role='ADMIN' AND left_at IS NULL`; promotion must reject when count = 3; demotion/leave/remove must reject when count = 1 |

## 3. Admin-capacity enforcement design (O7)

**Counting rule:** `COUNT(*) WHERE conversation_id=@c AND role='ADMIN' AND left_at IS NULL` — exactly the approved predicate; no new role, no schema change.

**Mechanism: all four mutations take the conversations FOR UPDATE lock first (existing convention), then count-then-write.** Under the row lock, count-then-write is race-free — the identical pattern that makes the 50-cap check in `ReviewInvitationAsync` correct ("Under the conversation-row lock this count-then-insert sequence is race-free: any concurrent approval blocks on the row lock until this transaction commits, then re-validates").

Guarantee walk-through (task §2.1–2.7):

1. **Two concurrent promotions at ADMIN count = 2** → both serialize on the row lock; the first commits (count 3), the second re-validates AFTER the lock and sees 3 → rejected (`AdminCapacityReached`). Exactly one succeeds. ✔
2. **Concurrent demotions cannot go below 1** → each demotion re-counts under the lock; when count = 1 the demotion is rejected (`LastAdmin`). Two demotions at count = 2: first commits (count 1), second re-validates and is rejected. ✔
3. **Concurrent ADMIN leave/remove cannot go below 1** → same check in leave/remove when the affected row has `role='ADMIN'`. ✔
4. **ADMIN count never exceeds 3** → promotion pre-check under the lock; also holds for concurrent promote+approve because approval creates MEMBER only (§2.7). ✔
5. **Role changes preserve intervals** → role UPDATE touches only `role`; `joined_at`/`left_at`/`history_access_from`/`last_read_message_id` untouched (no new interval; M5-T6 report §4.6). ✔
6. **Group creation starts with exactly one ADMIN** → `CreateGroupAsync` already INSERTs the creator as ADMIN (verified); count = 1 ∈ [1,3]. ✔
7. **Admin Approval creates MEMBER only** → `ReviewInvitationAsync` INSERTs `Role = RoleMember` (verified, ~line 830). Approvals can never change the ADMIN count. ✔

**Edge — promotion vs demotion interleavings:** promote (needs count < 3) and demote (needs count > 1) both serialize on the same row lock, so every interleaving leaves the count in [1,3]; no combined invariant can be violated because each mutation re-validates after acquiring the lock.

**Edge — ADMIN removal when count = 1:** removing the last admin by another admin is impossible (there is no other admin); an admin removing *themselves* is Leave (O1) and hits the same check. `LastAdmin` status covers both.

## 4. Send authorization linearization point (task §3)

**The race:** (1) sender passes `GetActiveMemberRoleAsync` (unlocked read); (2) revocation transaction commits `left_at`; (3) sender's `SavePrivateAsync` persists the message. The message lands after revocation committed, authorized only by a stale read.

**Required guarantee:** a message must not be persisted as a *new authorized* send after revocation COMMIT unless its authorization was established at a properly synchronized point before that commit.

### Candidate linearization points

| Option | Mechanism | Correct? | Trade-off |
|---|---|---|---|
| **S1: unlocked check (today)** | `GetActiveMemberRoleAsync` before persist | **NO** — stale read, no ordering vs the revocation commit | current behavior |
| **S2: persist-then-verify** | persist, then re-check membership; if revoked, delete/tombstone the row | NO — delete-after-persist breaks idempotency and audit; "delete for everyone" semantics not approved | rejected |
| **S3: send takes the conversations FOR UPDATE lock** | `BEGIN; SELECT … FOR UPDATE; re-check membership; INSERT message; COMMIT` | **YES** — send and revocation serialize on the same row; a send either commits before the revocation (authorized) or re-validates after it (rejected `NotMember`) | serializes all sends of a group behind every membership mutation; membership mutations are rare, so steady-state cost ≈ one extra row lock per message |
| **S4: shared read lock via `FOR SHARE` on the conversations row** | send takes `FOR SHARE` (concurrent sends OK), revocation takes `FOR UPDATE` (blocks until sends commit) | **YES** — same linearization, concurrent sends do not block each other | slightly weaker than S3 only in that revocation waits for in-flight sends (bounded by message-insert duration); correct and cheaper |
| **S5: optimistic version token** | send reads a `membership_version` counter and CAS-updates it | requires new schema (version column) | violates "no migrations" for M5 |

**Recommendation: S4 (`FOR SHARE`) as the linearization point, with S3 as the simpler fallback.**

- Linearization point definition: **the commit of the send transaction**. A send is authorized IFF its transaction commits while the sender's membership row satisfies `left_at IS NULL` under row-lock synchronization with the revocation transaction. Formally: revocation's `FOR UPDATE` and send's `FOR SHARE` on the same conversations row are conflicting lock modes → the commit order defines a total order of send-vs-revocation; any send ordered after the revocation observes `left_at IS NOT NULL` (READ COMMITTED re-read under the lock) and is rejected.
- **Idempotency interaction:** the retry path (`WasDuplicate`) must NOT re-acquire authorization semantics — a retry of a message authorized before revocation replays the original row (already persisted) and is ACKed without re-persisting. The membership check under the lock happens only on the first persist; a retry that arrives after revocation still returns the original row (idempotency wins — the message *was* authorized at its original linearization point). This must be stated in the implementation: check membership only when the operation would create a NEW row.
- **Throughput impact:** `FOR SHARE` on one row; PostgreSQL row locks are cheap; sends of the same group still proceed concurrently (shared mode). Only a membership mutation (rare) briefly blocks new sends and waits for in-flight ones. At the 50-concurrent-users target this is negligible. If profiling ever shows contention, S3→S4 is the fallback direction, not the reverse.

**What S4 does NOT fix:** the recipient-snapshot/enqueue race (§5) — that is a separate linearization point.

## 5. Delivery authorization linearization point (task §4, O5)

**Required guarantee:** after revocation COMMIT, no **new** `groups.received` event may be **enqueued** for the revoked membership. Already-enqueued events may be delivered (no retraction).

**The race today (future):** revocation commits between `GetActiveMemberUsernamesAsync` (line 250) and the `TrySend` loop → the revoked username is in the snapshot with a live session → one post-revocation enqueue. An unlocked re-check per recipient (D2 in M5-T6) shrinks but does not close the window and costs N queries.

### Candidate mechanisms

| Option | Mechanism | Guarantee | Cost / risk |
|---|---|---|---|
| **E1: enqueue under the same DB transaction** | resolve recipients + enqueue inside the send transaction (S4) | enqueue ordered vs revocation commit — but enqueue is in-memory; if the DB commits and the process dies before enqueue, message is lost from pushes (history recovers) | couples memory op to DB tx; rollback of tx after enqueue impossible to undo (enqueue not transactional) — **only safe if enqueue happens AFTER commit** |
| **E2 (recommended): post-commit snapshot + per-group async coordination** | after the send transaction commits (S4), take a **per-group in-process `SemaphoreSlim(1,1)`** around [snapshot recipients → enqueue loop]; revocation, after its DB COMMIT, acquires the same semaphore and **invalidates the per-group recipient cache/version** before releasing | Any send whose snapshot+enqueue critical section *starts* after revocation's invalidation sees the new membership; any send that completed the critical section before revocation's invalidation is "in-flight" and may deliver ≤ its already-snapshotted list — but its snapshot was taken under S4's DB synchronization, i.e., before the revocation committed | in-process only (single-server deployment — approved); no DB round-trips per recipient |
| E3: per-recipient DB recheck before each `TrySend` | N queries per send | window still open between recheck and TrySend | cost N×, guarantee still not absolute — rejected |
| E4: serialize sends through PostgreSQL FOR UPDATE | every send locks the group row for snapshot+enqueue | absolute | violates the task's explicit "avoid serializing every group message through PostgreSQL FOR UPDATE unless proven necessary" — not necessary given E2 | 

**Recommended design (E2), precise protocol:**

```
Server singleton: GroupDeliveryCoordinator
  - ConcurrentDictionary<long, SemaphoreSlim> _groupLocks   (per conversationId)
  - ConcurrentDictionary<long, long> _membershipVersion     (per conversationId)

Membership mutation (leave/remove/role/delete), AFTER its DB COMMIT:
  1. var gate = _groupLocks.GetOrAdd(convId, _ => new SemaphoreSlim(1,1));
  2. await gate.WaitAsync();
  3. Interlocked.Increment(ref _membershipVersion[convId]);
  4. gate.Release();

Group send (after the S4 send transaction COMMITS):
  1. var gate = _groupLocks.GetOrAdd(convId, ...);
  2. await gate.WaitAsync();
  3. long versionAtSnapshot = _membershipVersion[convId];
  4. recipients = GetActiveMemberUsernamesAsync(convId);   // DB read
  5. foreach recipient: if session alive → TrySend(push);    // enqueue
  6. gate.Release();
```

**Why this satisfies O5:** the enqueue critical section and the revocation's version bump are mutually excluded by the per-group semaphore. Two cases:
- Send's critical section completes **before** revocation's version bump → the send's DB transaction (S4) committed before the revocation acquired the row lock (S4's `FOR SHARE` conflicts with revocation's `FOR UPDATE`), so the revocation had not committed when the snapshot was taken → recipients were legitimately active at that synchronized point → delivering to them is authorized.
- Send's critical section **starts after** revocation's version bump → the snapshot (step 4) reads committed post-revocation state → the revoked member is absent → **no enqueue**. ✔

The linearization point for delivery is therefore: **the ordered pair (send-transaction COMMIT under S4 row-lock sync, enqueue-critical-section under the per-group semaphore)** — the DB lock orders send-vs-revocation at the authorization level; the semaphore orders snapshot+enqueue vs the post-commit version bump at the delivery level. Neither alone is sufficient; together they close both races with zero per-recipient DB queries.

**Lock ordering / deadlock:** the semaphore is acquired only AFTER the DB transaction has fully committed (locks released), and the revocation acquires the semaphore only AFTER its COMMIT. **No thread ever holds a DB lock while waiting on the semaphore, nor the semaphore while waiting on the DB inside a transaction** — the classic lock-ordering inversion is structurally impossible. The semaphore is per-group, so cross-group sends never interact. `GetOrAdd` on `ConcurrentDictionary` is atomic; semaphores are never removed (bounded by group count; negligible).

**Process restart:** all state is in-memory; on restart, sessions and queues are empty and the version map resets — no stale suppression, no leaked enqueues. The first send after restart snapshots fresh from the DB. ✔

**Multi-session:** one session per username (SDD-010/011). Suppression is by *snapshot content* (the revoked username is simply absent from the post-revocation snapshot), not by session identity — so a re-login by the revoked user changes nothing until they rejoin (which requires a new invitation + approval, O-rules). ✔

**Already-enqueued delivery after revocation:** explicitly permitted by O5; `ClientSession`'s bounded channel may still contain events enqueued before the revocation; `SendLoopAsync` writes them. No retraction mechanism is needed or built. ✔

**Throughput:** per send, the added cost is one uncontended `SemaphoreSlim.WaitAsync` (nanoseconds when uncontended; sends of the same group briefly serialize only the *snapshot+enqueue* section, which is one DB read + K in-memory TryWrites — not the message persist). The message INSERT itself (the expensive part) remains fully concurrent under S4's `FOR SHARE`. Membership mutations additionally wait for in-flight enqueue sections (bounded, sub-millisecond typical). Impact on the 50-concurrent-users target: negligible.

## 6. Soft-delete transaction design (O4, O6; task §5)

```
BEGIN
1. SELECT "Id" FROM conversations
   WHERE "Id"=@c AND type='GROUP' AND deleted_at IS NULL
   FOR UPDATE                       -- serialization point; no row ⇒ already deleted/missing
2. Validate: caller is ACTIVE ADMIN of this group (role check under lock)
3. UPDATE conversations SET deleted_at=@now WHERE "Id"=@c
4. UPDATE group_join_requests SET status='CANCELLED'
   WHERE conversation_id=@c AND status IN ('INVITED','WAITING_APPROVAL')
   -- reviewer fields stay NULL ⇒ CK_group_join_requests_review satisfied;
   -- terminal rows (APPROVED/REJECTED/DECLINED) untouched ⇒ history preserved
5. COMMIT
```

1. **GROUP row lock** — same raw-SQL pattern as the three existing operations.
2. **Atomic `deleted_at`** — single UPDATE inside the transaction.
3. **Invitation cancellation** — conditional bulk UPDATE, atomic with step 3 (O4); a concurrent `RespondToInvitationAsync`/`ReviewInvitationAsync` serializes on the row lock and re-validates: if delete committed first, both fail their `deleted_at IS NULL` lock query (`GroupNotFound`); if respond/review committed first, the invitation is terminal and the bulk UPDATE skips it.
4. **Membership preservation** — no `left_at` writes; rows stay as-is (M5-T6 §7.4 rationale, now backed by O4's "terminal invitation history preserved" spirit: audit/history intact).
5. **Rejection of future operations** — every existing and future operation's lock query filters `deleted_at IS NULL` → `GroupNotFound` after commit. Verified today by `Approve_SoftDeletedGroup_GroupNotFound`, `Respond_SoftDeletedGroup_StillRejected_WithLock`, `Invite_UnderLock_SoftDeletedGroup_StillGroupNotFound`, `History_SoftDeletedGroup_FindGroupReturnsNull`.
6. **Concurrent delete vs send** — with S4, the send's `FOR SHARE` conflicts with delete's `FOR UPDATE`: either the send commits first (message persisted, sender was authorized; delete then proceeds) or the delete commits first and the send's lock query returns no row → `GroupNotFound`. No orphan "authorized" send after delete. ✔
7. **Concurrent delete vs approve** — already serialized by the row lock (both `FOR UPDATE`); approve re-validates after delete commits → `GroupNotFound`; zero partial state. ✔
8. **Delivery authorization after deletion** — the delete's post-COMMIT version bump (E2 protocol, §5) invalidates in-flight snapshots; the next send fails at the lock query anyway. A deleted group's member sessions may receive already-enqueued events (permitted). No push of the deletion itself (O3 — deferred to M6).

## 7. Lock-order and deadlock analysis (consolidated)

**DB locks (PostgreSQL):** single global order — conversations row (`FOR UPDATE` for mutations, `FOR SHARE` for sends) → group_join_requests rows → conversation_members rows. Every operation takes exactly one conversations-row lock before anything else; no operation ever locks members/requests first. Send (S4) and mutations conflict on the row → total order, no cycle. Multi-group operations do not exist (each op touches one group).

**In-process locks:** per-group `SemaphoreSlim` acquired only outside DB transactions (post-commit), always as the *only* held lock, always released in `finally`. SessionManager/Channel operations are lock-free (ConcurrentDictionary / Channel). **No path holds {DB lock, semaphore} simultaneously** → no lock-order inversion between the two lock families.

**Residual waits (bounded, not deadlocks):** revocation waits for in-flight send transactions (`FOR UPDATE` vs `FOR SHARE`) and for in-flight enqueue sections (semaphore) — both bounded by single-message durations.

## 8. Throughput and scalability implications

- Steady-state send cost added: 1 `FOR SHARE` row lock (shared, non-blocking between sends) + 1 uncontended semaphore acquire + 1 post-commit recipient snapshot (already exists today). The message INSERT remains the dominant cost and stays parallel across groups and within a group.
- Membership mutations (rare admin actions) serialize per group — by design and identical to the existing approve path's behavior.
- Memory: one `SemaphoreSlim` + one `long` per active group (bounded by group count; cleanup unnecessary for the 50-user target).
- Single-server assumption: the coordinator is in-process — valid for the approved self-hosted Windows PC deployment (PROJECT_CONTEXT). If a multi-server deployment ever existed, E2 would need a distributed coordination primitive — out of scope and flagged as a design boundary.

## 9. Deterministic concurrency test plan (task §6)

Principles: no reliance on random `Task.WhenAll` interleavings. Determinism tools: (a) **DB-level serialization** is already deterministic under the row lock — assertions assert *invariants*, not interleavings; (b) **`TaskCompletionSource` barriers** injected via test fakes to pin exact interleavings for in-process races (send-vs-revocation); (c) repeat counts (10–20 iterations) for DB races, as proven in M5-T5.1.

Integration tests (PostgreSQL `securechat_test`, per-class unique tags, FK-safe cleanup):

| # | Test | Determinism technique | Assertions |
|---|---|---|---|
| T1 | Two promotions at ADMIN count = 2 | `Task.WhenAll` + invariant assertion (row lock makes outcome deterministic) | exactly one `Success`; final ADMIN count = 3; both target rows same interval, role updated |
| T2 | Two demotions at ADMIN count = 2 | same | exactly one succeeds; count = 1; never 0 |
| T3 | Last ADMIN leave rejected | sequential (deterministic) | `LastAdmin`; `left_at` NULL |
| T4 | ADMIN removes another ADMIN (count = 2) | sequential | success; count = 1; interval closed |
| T5 | Concurrent leave vs remove of same member | `Task.WhenAll` | exactly one interval closed; loser gets clean not-member status; no double `left_at` write anomaly |
| T6 | Concurrent role change vs remove of same member | `Task.WhenAll` | terminal state consistent: either removed (role change lost cleanly) or role changed (remove failed); never both on different intervals |
| T7 | Send vs membership revocation | **barrier**: fake `IMessageRepository` pauses inside persist via `TaskCompletionSource` until the revocation transaction commits; then release | message either persisted-while-authorized (send tx committed first) or rejected `NotMember`; **never persisted after revocation commit without prior authorization** — assert `messages.created_at` ordering vs revocation commit, or rejection |
| T8 | Delivery vs membership revocation | **barrier**: fake `SessionManager`/session pauses between snapshot and enqueue; revocation + version bump runs; then release | revoked member's `TrySend` NOT called after version bump; ≤1 already-enqueued event delivered (permitted) |
| T9 | Soft delete vs send | `Task.WhenAll` (row lock orders them) | either send `GroupNotFound` or message persisted pre-delete; never both |
| T10 | Soft delete vs approval | `Task.WhenAll` | one terminal outcome; no membership for deleted group; approve → `GroupNotFound` if delete won |
| T11 | Soft delete cancels ACTIVE invitations | sequential | INVITED + WAITING_APPROVAL rows → CANCELLED; reviewer fields NULL; APPROVED/REJECTED/DECLINED untouched |
| T12 | Four-way no-deadlock (leave+remove+role+delete) | `Task.WhenAll` with timeout guard | completes; ADMIN count ∈ [1,3] or group deleted; no orphan active rows |
| T13 | No unauthorized persistence (S4 property) | repeat 20×: interleave sends and revocations via barriers | every persisted group message's send transaction committed before the revocation that removed its sender, or sender still active |
| T14 | No unauthorized post-revocation enqueue (E2 property) | repeat 20× with barriers | zero `TrySend` calls to a username whose revocation committed before the send's enqueue section started |
| T15 | Group History authorization regression | existing `GroupHistoryIntegrationTests` + new: history fetch immediately after revocation commit → `NotMember` | existing 15 tests stay green |

Unit tests (fakes, no DB): handler validation/status mapping for leave/remove/role/delete; `GroupDeliveryCoordinator` semaphore semantics (version bump excludes snapshot); last-admin/admin-capacity logic against fake repositories; dispatcher routing for the four new message types.

## 10. Remaining risks

1. **Single-server assumption (E2/S4):** the coordinator and row locks assume one server process. Multi-server deployment (not in scope, not approved) would require distributed coordination — flagged as a hard design boundary.
2. **`FOR SHARE` wait bound:** a revocation waits for in-flight send transactions; a pathologically slow send (e.g., DB hiccup) delays the revocation. Bounded by single-statement duration; acceptable.
3. **Idempotent retry semantics after revocation:** a retry of a pre-revocation message returns the original row (by design — idempotency wins). The implementation must ensure the membership check is skipped on the `WasDuplicate` path, or a legitimate retry would spuriously fail. Test T7 must cover the retry-after-revocation case explicitly.
4. **`conversations.list` / client UI after revocation:** a revoked member's client still shows the group until refresh; no push notifies them (O3 defers to M6). Cosmetic; documented.
5. **Coordinator memory:** per-group semaphores are never removed; bounded and negligible at target scale, but a long-lived server with many deleted groups accumulates entries — cleanup can be added later if ever measurable.
6. **Unchanged pre-existing risks:** M5-T4 in-flight push race is *superseded* by the E2 design (to be implemented); the timestamp-precision and soft-delete-coordination notes from earlier reports remain as documented.

## 11. Recommended implementation plan (for approval — NOT started)

Ordered, each step independently buildable/testable, one file per commit:

1. **T6.1-a Protocol contracts** (`Chat.Protocol`): `groups.leave`, `groups.remove_member`, `groups.set_role`, `groups.delete` + `groups.*_result`; status enums incl. `LastAdmin`, `AdminCapacityReached`.
2. **T6.1-b Core interfaces** (`Chat.Server.Core`): `IGroupRepository` += `LeaveGroupAsync`, `RemoveMemberAsync`, `SetMemberRoleAsync`, `DeleteGroupAsync` (each returning rich status); `GroupRules` += `MinAdmins=1`, `MaxAdmins=3`.
3. **T6.1-c EF implementations** (`EfGroupRepository`): four transactions per §3/§6 (FOR UPDATE first; count-then-write for admin capacity; conditional UPDATEs with affected-rows checks).
4. **T6.1-d Send linearization (S4)**: `GroupSendMessageHandler` send path wraps persist in a short transaction with `FOR SHARE` on the conversations row + membership re-check (skip on `WasDuplicate`); new `IMessageRepository`/repository seam as needed.
5. **T6.1-e Delivery coordinator (E2)**: new `GroupDeliveryCoordinator` (per-group semaphore + version map); wire into `GroupSendMessageHandler` (snapshot+enqueue section) and into the four mutation paths (post-commit version bump).
6. **T6.1-f Handlers + DI**: four handler classes in BOTH DI lists.
7. **T6.1-g Client transport + WPF**: `IChatTransport` methods, `TlsChatConnection` whitelist, GroupChatWindow actions with confirmation dialogs (delete per O6; Vietnamese labels, existing theme).
8. **T6.1-h Tests**: unit + the 15-test deterministic integration plan (§9).
9. **T6.1-i Docs**: DECISION_OVERRIDES rows for O1–O7 + the two linearization points; SRS/SDD reconciliation deferred per existing practice.

Estimate: ~9–11 production files, ~4–5 test files, **no migrations**.

---

**Scope compliance:** no production code modified, no migrations, no Group Management implemented, no M5 Final Verification, M5 not frozen. Only file changed: this report, committed separately.
