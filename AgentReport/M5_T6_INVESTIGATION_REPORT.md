# M5-T6 Investigation — Group Management & Membership Revocation

**Milestone:** M5 · **Task:** T6 (INVESTIGATION ONLY) · **Branch:** `userGUIdev` · **Date:** 2026-12-08
**Status:** INVESTIGATION COMPLETE — no production code modified, no migrations, no features implemented.

---

## 1. Existing-code evidence

All findings verified against the current tree (HEAD `31cecb3`).

### 1.1 What exists today

| Area | Evidence |
|---|---|
| Locking convention | `EfGroupRepository.ReviewInvitationAsync` (~line 648): *"LOCKING ORDER (deadlock prevention): every membership-mutating operation must take locks in this single order: 1. conversations row (FOR UPDATE) — always FIRST; 2. group_join_requests row (via the conditional UPDATE); 3. conversation_members INSERT. … Future operations (leave, remove, role change, soft delete) MUST take the same conversation-row lock first."* |
| Locked operations | `InviteUserAsync` (M5-T5.1), `RespondToInvitationAsync` (M5-T3 FV), `ReviewInvitationAsync` (M5-T3) — all take `SELECT … FOR UPDATE` on the conversations row first, inside one explicit transaction. |
| `left_at` writers | **NONE.** No production code writes `ConversationMemberEntity.LeftAt`. It is only read (`cm.LeftAt == null` filters) and written as `null` on INSERT. |
| `deleted_at` writers | **NONE.** `ConversationEntity.DeletedAt` is only read (filters `DeletedAt == null` in `FindGroupByIdAsync`, the FOR UPDATE raw queries, `ListPendingApprovalsAsync`). The entity comment says *"Soft delete (deleted_at) is reserved for a later milestone."* |
| Send path | `GroupSendMessageHandler.HandleAsync`: auth → payload (OperationId, text 1..4000) → `FindByUsernameAsync` → `FindGroupByIdAsync` (live GROUP) → `GetActiveMemberRoleAsync` (line 153, the ONLY membership check) → `SavePrivateAsync` (group messages reuse the private save path; idempotent on `(sender, operation_id)` via `UX_messages_sender_operation`) → ACK → **if `!saved.WasDuplicate`**: snapshot `GetActiveMemberUsernamesAsync` (line 250, separate unlocked AsNoTracking query) → build one `groups.received` push → loop `_sessions.Get(username)` + `session.TrySend(push)`. Missing session = silently skipped (offline). Delivery-list failure after persist/ACK is logged and swallowed (message stays persisted). |
| Push mechanics | `ClientSession.TrySend` = `Channel.Writer.TryWrite` into a **bounded channel (100, FullMode.Wait)** — fire-and-forget; returns false only when completed/full. Actual socket write happens later in `SendLoopAsync`. `SessionManager.Get` = `ConcurrentDictionary` TryGetValue (case-insensitive, one session per username, new login replaces old). |
| History authorization | `GroupHistoryHandler`: `FindGroupByIdAsync` → `GetActiveMemberHistoryAccessFromAsync` (null boundary + no active membership → `NotMember`; null boundary + active membership = creator full access) → boundary enforced **in the SQL query** (`created_at >= history_access_from`). Former members already get `NotMember` today because the query filters `left_at == null`. |
| Schema (authoritative: `ChatDbContext.cs` + migration `20261204052819_AddConversations.cs`) | `UX_conversation_members_active`: unique `(conversation_id, account_id)` **filter `left_at IS NULL`**. `CK_conversation_members_role`: `role IN ('ADMIN','MEMBER')`. `CK_group_join_requests_status` includes `CANCELLED`. `CK_group_join_requests_review`: reviewer metadata required IFF APPROVED/REJECTED. `UX_group_join_requests_active`: unique `(conversation_id, target_user_id)` filter `status IN ('INVITED','WAITING_APPROVAL')`. FK `conversation_members → conversations` **ON DELETE CASCADE** (irrelevant for soft delete — no row is deleted). **No CK on `left_at` or `deleted_at`.** |
| Interfaces | `IGroupRepository`: CreateGroupAsync, FindGroupByIdAsync, GetActiveMemberRoleAsync, CountActiveMembersAsync, GetActiveMemberUsernamesAsync, GetActiveMemberHistoryAccessFromAsync. `IGroupInvitationRepository`: InviteUserAsync, ListIncomingInvitationsAsync, RespondToInvitationAsync, ListPendingApprovalsAsync, ReviewInvitationAsync. SDD §6 already names the target operations: `RemoveMemberAsync, LeaveGroupAsync, AssignAdminAsync, DeleteGroupAsync`. |
| Handler convention | 29 handlers exist; one class per message type, registered in BOTH DI lists in `ServerServiceConfig.cs`; dispatcher rejects duplicate MessageType. Naming: `groups.leave`, `groups.remove_member`, `groups.set_role`, `groups.delete` would follow `groups.*`. |
| Docs | SRS §3.6: GROUP-04 (Admin removes members, P0), GROUP-05 (Leave group, P0), GROUP-06 (Admin management, P0); GROUP-14 ownership transfer **Removed**. SRS §3.13: *"Admins have equal permissions and may appoint/remove admins, remove members and delete group. Last admin cannot leave or be demoted without replacement."* SDD §2.1/§2.2: intervals, last-admin rule, *"On leave/remove, server denies any further history fetch even if past interval existed. Rejoin creates a new membership interval with fresh approval."* SDD-015: soft delete group. PROJECT_CONTEXT: leave is P0; soft delete approved. |

### 1.2 Key structural facts that shape the design

1. **Group messages reuse `SavePrivateAsync`** — the message table has no membership coupling; authorization is purely handler-side. This means messaging needs no schema change for revocation, but also that **nothing in the persistence layer re-checks membership**.
2. **The recipient snapshot is a separate, unlocked query taken AFTER the ACK** — the in-flight push race documented in M5-T4/M5-T5.1 reports becomes *reachable* the moment any code writes `left_at`.
3. **`UX_conversation_members_active` is a partial unique index on `left_at IS NULL`** — closing an interval (setting `left_at`) is the *only* way to allow a future rejoin; reactivating an old row is impossible by design (M5-T3-D02).
4. **`CK_group_join_requests_review`** forbids reviewer metadata on non-terminal statuses — any new "CANCELLED by leave/delete" transition must keep `reviewed_by/reviewed_at` NULL.
5. **`CANCELLED` already exists in the status domain** but no code produces it — a natural fit for invitations invalidated by soft delete (needs approval, see §7).

## 2. Current concurrency risks

| # | Risk | Status today |
|---|---|---|
| R1 | **In-flight push race**: member removed between the recipient snapshot (line 250) and `TrySend` still receives one `groups.received` push. | Unreachable (nothing writes `left_at`). Becomes REAL with M5-T6. |
| R2 | **Send-vs-remove race**: sender passes `GetActiveMemberRoleAsync` (line 153), then is removed before persist; the message is still persisted and ACKed. | Real once removal exists. Persisted-message outcome is acceptable (the sender *was* active at send time); must be decided explicitly (§7.4). |
| R3 | **Remove-vs-approve race**: approval commits membership while a concurrent remove closes it — or remove commits first and approval re-adds. | Prevented IF remove takes the conversations FOR UPDATE lock (approval serializes behind it and re-validates). |
| R4 | **Last-admin races**: two admins leave/demote concurrently; both pass the "another admin remains" check → group with zero admins. | Prevented only under the conversations row lock (count-then-write becomes race-free, same pattern as the 50-cap check in `ReviewInvitationAsync`). |
| R5 | **Delete-vs-invite/respond/approve/send**: soft delete commits while another operation is mid-flight. | Prevented IF delete takes the conversations FOR UPDATE lock first; all four other operations already re-validate after acquiring the lock (M5-T5.1 verified for invite). |
| R6 | **Role-change-vs-leave**: demotion of an admin who concurrently leaves. | Prevented under the same lock; both mutate the same active membership row. |
| R7 | **History fetch during removal**: history handler reads membership unlocked (AsNoTracking). A fetch that passed the check just before `left_at` commits still returns one page. | Benign (read-only, one page, same as in-flight push); documented, not locked. |

## 3. Proposed locking strategy

**Every new operation takes the conversations row lock FIRST — no exceptions, no new lock types.**

```
BEGIN TRANSACTION
1. SELECT "Id" FROM conversations
   WHERE "Id" = @id AND type = 'GROUP' AND deleted_at IS NULL
   FOR UPDATE                      -- serialization point; subsumes live-GROUP check
2. Validate (all AFTER the lock):
   - caller/target membership state (active row, role)
   - last-admin protection (count active ADMINs)
   - capacity (only rejoin paths, already covered)
3. Mutate:
   - leave/remove  → UPDATE conversation_members SET left_at = @now WHERE active row
   - role change   → UPDATE conversation_members SET role = @role WHERE active row
   - soft delete   → UPDATE conversations SET deleted_at = @now
                     (+ optional invitation invalidation, §7.5)
4. COMMIT
```

Per-operation answers (task §4.1–4.4):

1. **Leave Group** — lock group row → caller must have an ACTIVE membership → last-admin check (if caller role = ADMIN: `CountActiveAdmins > 1` required) → `UPDATE … SET left_at = now()` on the caller's active row → COMMIT. Self-leave never needs a role check beyond the last-admin rule.
2. **Remove Member** — lock group row → caller must be ACTIVE ADMIN → target must have an ACTIVE membership (removing a former member = `NotFound`/`NotMember`, no enumeration) → last-admin check **if the target is an ADMIN being removed** (removing the last admin by another admin is impossible anyway — see §6.7) → close the target's interval → COMMIT.
3. **Role Change** — lock group row → caller ACTIVE ADMIN → target ACTIVE member → if demoting: last-admin check → conditional `UPDATE … SET role` guarded on the expected current role (same single-winner pattern as the invitation conditional UPDATEs) → COMMIT. Role change must **not** touch `joined_at`, `left_at`, or `history_access_from` (no new interval — task §5.6).
4. **Soft Delete** — lock group row → caller ACTIVE ADMIN (policy option, §7.2) → `UPDATE conversations SET deleted_at = now()` → COMMIT. Because every other operation's lock query filters `deleted_at IS NULL`, a committed delete makes every subsequent invite/respond/approve/send/history/leave/remove fail their lock query (GroupNotFound) — **rejection of new operations falls out of the existing convention with zero extra checks**.

**4.5 Must Group Messaging participate in the locking protocol?** No — and it should not. `groups.send` is a high-frequency read-mostly path; taking a FOR UPDATE lock per message would serialize all sends in a group and destroy throughput (task §4.10). The send path's *authorization* (`GetActiveMemberRoleAsync`) stays lock-free; the only ordering guarantee needed is that a membership mutation commits atomically (single UPDATE), which the partial unique index and row-level UPDATE atomicity already provide. See §8 for the delivery analysis.

**4.9 Deadlock analysis.** With the convention extended as above, every mutation acquires locks in the identical order `conversations → group_join_requests → conversation_members`, and each operation takes exactly ONE conversations row lock before anything else. Two operations on *different* groups lock different rows (no interaction); two on the *same* group serialize on the row (no cycle). No operation locks members/requests before the conversation row. The only multi-row writers remain the existing approve path (request UPDATE + member INSERT, already ordered). **No new deadlock vector is introduced.** The three-way test added in M5-T5.1 (`Invite_Respond_Approve_ThreeWay_NoDeadlock_ConsistentState`) is the template for a four-way leave/remove/role/delete test.

**4.10 Throughput impact.** Membership mutations are rare administrative events; serializing them per group is acceptable. Messaging (the hot path) is untouched. `GetActiveMemberUsernamesAsync` stays an unlocked read. Expected impact on the 50-concurrent-users target: none measurable from locking; the only added cost is one extra per-recipient membership recheck *if* option D2 is chosen in §8 (see trade-off there).

## 4. Proposed membership revocation model

Task §5 semantics map onto the existing schema with **zero migrations**:

1. **Leave/Remove closes the ACTIVE interval**: `UPDATE conversation_members SET left_at = @now WHERE conversation_id = @c AND account_id = @a AND left_at IS NULL` — a conditional single-row UPDATE; affected-rows 0 ⇒ the member already left/was removed (map to a clean status, idempotent-friendly).
2. **Old rows preserved**: no DELETE anywhere; `UX_conversation_members_active` keeps exactly one open interval per (conversation, user).
3. **Rejoin = NEW interval**: already guaranteed — the closed row no longer matches the partial unique index, and `ReviewInvitationAsync` always INSERTs a fresh row (M5-T3-D02 verified by `Rejoin_CreatesNewInterval_NoHistoryInheritance`).
4. **Previous intervals grant nothing**: `GetActiveMemberHistoryAccessFromAsync` reads only the `left_at IS NULL` row — former members already get `NotMember` from `GroupHistoryHandler` today (verified by `FormerMember_NoActiveMembership_NullBoundaryMustBeRejected`).
5. **History requires ACTIVE membership**: already implemented and tested (M5-T5); rule 7 of the task is satisfied with no change.
6. **Role changes create no interval**: role UPDATE must not modify `joined_at`/`left_at`/`history_access_from`. `history_access_from` semantics on promotion/demotion stay exactly as set at approval time (M5-T3-D02) — a promoted member does not gain retroactive history.
7. **No duplicate active memberships**: enforced by `UX_conversation_members_active`; the conditional UPDATE (not INSERT) can never violate it.
8. **`last_read_message_id`**: lives on the membership row. Closing an interval freezes the read cursor for that interval; a rejoin starts with `last_read_message_id = NULL` (fresh unread state) — consistent with SDD §2.3 ("last_read_message_id per active membership"). Unread computation must only ever consider the ACTIVE row (already the case for any query filtering `left_at IS NULL`).

## 5. Admin role policy options (task §6)

Approved rules (DECISION_OVERRIDES, SRS §3.13): ADMIN/MEMBER only, equal admins, no OWNER, last admin cannot leave **or be demoted** without replacement.

| Question | Option A (recommended) | Option B | Notes |
|---|---|---|---|
| 6.1 ADMIN→MEMBER demotion | Any active ADMIN may demote any other active ADMIN; last-admin check applies | Only self-demotion allowed | SRS says admins "may appoint/remove admins" — mutual demotion fits |
| 6.2 MEMBER→ADMIN promotion | Any active ADMIN promotes any active MEMBER | Any member promotes self | Self-promotion contradicts the role model; reject |
| 6.3 Last-admin protection | Count active ADMINs under the row lock; demote/leave/remove of the last admin → `LastAdmin` error | Allow, rely on future ops to fix | Approved rule mandates protection |
| 6.4 Concurrent admin demotions | Serialized by the row lock; second demotion re-counts and fails with `LastAdmin` if it would empty the admin set | — | Same pattern as the 50-cap check |
| 6.5 Concurrent admin leave/remove | Same serialization; exactly one wins, the loser re-validates | — | — |
| 6.6 Multiple admins acting simultaneously | Safe by design (row lock) | — | — |
| 6.7 May admins demote/remove **themselves**? | **OPEN DECISION O1** — recommend: self-demotion allowed if another active ADMIN remains (symmetric with leave); self-removal treated as leave | Forbid entirely | SRS silent; needs approval |
| 6.8 Can an ADMIN remove/demote another ADMIN? | **OPEN DECISION O2** — recommend YES (equal admins, SRS "may appoint/remove admins") | MEMBER-target only | Needs approval |

Unresolved product policy (do NOT invent without approval): O1, O2, plus whether a demotion/role change should push an event to the affected member (new `groups.*` push type — protocol addition needs approval).

## 6. In-flight message delivery analysis (task §4.5–4.8, §7 of the objective)

**4.6 Can a member receive a message after membership revocation?** Yes — today's design allows at most ONE in-flight push: the recipient snapshot (`GetActiveMemberUsernamesAsync`, line 250) is taken after persist+ACK and is unlocked; a removal committing between snapshot and `TrySend` leaves the username in the list with a live session. The message itself was sent by a member who *was* active at send time, so the content is not unauthorized — but the revoked member sees one message they "should not".

**4.7 Is a per-recipient membership recheck sufficient?** It shrinks but does not close the window (a removal can commit after the recheck, before `TrySend`), and it costs one DB query per recipient per message (N queries per group send — measurable at 50 members). **It is sufficient only if the product accepts "at most one in-flight message" as the guarantee.**

**4.8 Is a transaction boundary or delivery serialization required?** Options:

| Option | Mechanism | Guarantee | Cost |
|---|---|---|---|
| **D1 (recommended)** | Accept the one-in-flight-push window; document it. Revoked member's next history fetch is denied; the push is a single message already paid for. | At most 1 leaked push per revocation | Zero |
| D2 | Per-recipient active-membership recheck before `TrySend` (batched: one query `WHERE conversation_id=@c AND left_at IS NULL` re-snapshot immediately before the push loop) | Same window, smaller; still not zero | +1 query per send |
| D3 | Resolve the delivery list inside the membership-mutating transaction (remove operation returns the "final recipient list") | Does not help — the race is on the *send* side, not the remove side | Complexity, no gain |
| D4 | Serialize sends with membership mutations (send takes the conversations FOR UPDATE lock, or a shared lock) | Zero leaked pushes | **Destroys send throughput** — all sends in a group serialize behind every membership change; rejected |

**Recommendation: D1**, with D2 as an approved optional hardening. Rationale: the leaked push is a single message whose sender was authorized; the revoked member cannot fetch further history (server-enforced); offline recovery never re-delivers to revoked members because history authorization is checked per request. This matches the already-documented M5-T4 position ("document, don't lock") and avoids touching the hot path.

**Additional delivery note:** removal/leave should NOT generate a push to the removed member (no `groups.received` after revocation); whether the *group* is notified ("X left") is a new push event type — **OPEN DECISION O3** (protocol addition needs approval).

## 7. Group soft-delete policy options (task §7)

| Question | Options | Recommendation (needs approval) |
|---|---|---|
| 7.1 Who may delete | (a) any active ADMIN; (b) creator only — **contradicts "no OWNER"**; (c) all members | **(a)** — consistent with equal-admin model and SRS "admins … delete group" |
| 7.2 Any ADMIN may delete | Yes (equal admins) vs require N admins | Yes, single admin suffices |
| 7.3 Confirmation required | Server-side cannot confirm; WPF confirmation dialog before sending `groups.delete` | Client-side confirm dialog; server treats the request as final |
| 7.4 Does soft delete revoke all memberships? | (a) leave `left_at` untouched — rows stay "active" but every operation is blocked by `deleted_at`; (b) bulk-close all intervals | **(a)** — zero writes beyond `deleted_at`; history/membership rows remain queryable for audit; `UX_conversation_members_active` stays satisfied; if the group were ever restored (not planned), memberships are intact. Bulk-closing adds a second write for no benefit. |
| 7.5 Invitation handling | (a) leave invitation rows as-is (they become unreachable — every path rejects deleted groups); (b) transition ACTIVE invitations (INVITED/WAITING_APPROVAL) to `CANCELLED` (status already in the CK domain, no reviewer metadata needed → satisfies `CK_group_join_requests_review`) | **(b)** is cleaner for history/audit and uses the existing `CANCELLED` status; **(a)** is fewer writes. **OPEN DECISION O4.** |
| 7.6 Historical rows remain | Both messages and membership history preserved (approved rule 13) — guaranteed by (a) in 7.4 and no message deletion | — |
| 7.7 How messaging/history reject deleted groups | Already implemented: `FindGroupByIdAsync` filters `DeletedAt == null` → `GroupNotFound`; the FOR UPDATE lock queries also filter `deleted_at IS NULL`; `GroupHistoryHandler` fails at `FindGroupByIdAsync`. **No new checks needed.** | Verified by existing tests (`History_SoftDeletedGroup_FindGroupReturnsNull`, `Approve_SoftDeletedGroup_GroupNotFound`, `Invite_UnderLock_SoftDeletedGroup_StillGroupNotFound`, `Respond_SoftDeletedGroup_StillRejected_WithLock`) |
| 7.8 Concurrent delete vs invite/approve/send | Delete takes the conversations FOR UPDATE lock first → all four serialize; the loser re-validates after the lock and sees `deleted_at IS NOT NULL` → GroupNotFound. Delete-vs-send: the send's unlocked membership check may pass just before delete commits; the message persists (sender was authorized) — same class as R2, acceptable under D1. | Convention already covers this; add regression tests |

**Unresolved decisions requiring approval:** O4 (invitation invalidation), O5 (does the deleter's client need a distinct error/push when the group vanishes — e.g. `conversations.list` refresh semantics), O3 (group-notification push events for leave/remove/delete).

## 8. Recommended implementation plan (for approval — NOT started)

Ordered to keep every step independently testable, following the one-file-per-commit rule:

1. **T6-a Core contracts**: new status enums + request/result records in `Chat.Protocol` (`groups.leave`, `groups.remove_member`, `groups.set_role`, `groups.delete` + `*_result`); `IGroupRepository` additions: `LeaveGroupAsync`, `RemoveMemberAsync`, `SetMemberRoleAsync`, `DeleteGroupAsync` (+ `CountActiveAdminsAsync` internal or returned statuses).
2. **T6-b EF implementation**: four methods in `EfGroupRepository`, each = the §3 transaction skeleton. Conditional UPDATEs with affected-rows checks; statuses: `Success / NotMember / NotAdmin / LastAdmin / GroupNotFound / InvalidTarget / Unavailable`.
3. **T6-c Handlers + DI**: four handler classes (one per message type) registered in BOTH DI lists; generic error codes, no enumeration.
4. **T6-d Client transport + WPF**: `IChatTransport` methods, `TlsChatConnection` implementations + result whitelist; GroupChatWindow context actions (leave/remove/promote/demote/delete) with confirmation dialogs (Vietnamese labels, existing theme).
5. **T6-e Delivery decision**: implement D1 (documentation only) or D2 (one batched recheck) per approval.
6. **T6-f Tests**: unit (fakes) + PostgreSQL integration per §9.
7. **T6-g Docs**: DECISION_OVERRIDES rows for O1–O5 outcomes; SRS/SDD reconciliation left to a documentation-maintenance task per existing practice.

Estimate: ~6–8 production files, ~4 test files, no migrations.

## 9. Required tests (task §8)

Integration (PostgreSQL `securechat_test`, per-class unique tags, FK-safe cleanup — existing patterns):

| # | Test | Key assertions |
|---|---|---|
| 1 | Member_Leave_ClosesInterval_PreservesHistory | `left_at` set; old row intact; no delete |
| 2 | Admin_Leave_Success_WithOtherAdmin | second admin remains |
| 3 | LastAdmin_CannotLeave | `LastAdmin` status; `left_at` still NULL |
| 4 | Admin_RemovesMember | interval closed by admin action |
| 5 | Remove_LastAdmin_ByOtherAdmin | impossible/`LastAdmin` (per O2 outcome) |
| 6 | Promote_Member_ToAdmin | role changed; same interval (`joined_at`/`history_access_from` unchanged) |
| 7 | Demote_Admin_ToMember_LastAdmin_Rejected | `LastAdmin` |
| 8 | Concurrent_Demotions_ExactlyOneSucceeds | serialized by row lock; admin set never empty |
| 9 | Concurrent_Leave_And_Remove_SameMember | exactly one wins; single interval closed |
| 10 | SoftDelete_Group_RejectsNewOperations | invite/respond/approve/send/history/leave/remove all → GroupNotFound after delete |
| 11 | Concurrent_Delete_Vs_Approve | one terminal outcome; no membership for deleted group |
| 12 | Concurrent_Delete_Vs_Send | message persisted (sender was active) OR GroupNotFound; never a push to a deleted group's non-members |
| 13 | Membership_Interval_Preservation_Across_Rejoin | 2 intervals after leave+rejoin; new interval fresh `history_access_from`/`last_read_message_id` |
| 14 | History_Access_Revoked_After_Leave | `groups.history_get` → NotMember immediately after `left_at` commit |
| 15 | InFlight_Push_After_Remove_AtMostOne | removed member with live session receives ≤1 push (D1) or 0 (D2) |
| 16 | FourWay_NoDeadlock | leave+remove+role+delete concurrently on one group — completes, consistent state |
| 17 | GroupMessaging_Regression | existing `GroupMessagingIntegrationTests` all still green |
| 18 | PrivateMessaging_Regression | existing private tests still green |

Unit tests (fakes, no DB): handler auth/validation/status mapping for all four new handlers; dispatcher routing; last-admin logic against fake repositories.

## 10. Open decisions requiring approval

| ID | Decision | Recommendation |
|---|---|---|
| **O1** | May an admin demote/remove **themselves**? | Self-demotion allowed iff another active ADMIN remains; self-removal = leave |
| **O2** | May an ADMIN remove/demote **another ADMIN**? | Yes (equal admins, SRS wording) |
| **O3** | Push notifications for leave/remove/role-change/delete to remaining members (new `groups.*` event types = protocol addition)? | Defer to a later task; M5-T6 core needs no push |
| **O4** | Soft delete: leave invitations as-is vs transition ACTIVE invitations to `CANCELLED` | Transition to `CANCELLED` (status exists; CK-safe) |
| **O5** | Send-path guarantee: accept one in-flight push (D1) vs batched recheck (D2) | D1 now; D2 optional hardening |
| **O6** | Soft-delete permission: any active ADMIN (recommended) vs stricter rule | Any active ADMIN |

## 11. Scope compliance

- No production code modified; no migrations; no Group Management implemented; no M5 Final Verification; M5 not frozen.
- Only file changed: this report (`AgentReport/M5_T6_INVESTIGATION_REPORT.md`), committed separately per the one-file-per-commit rule.
