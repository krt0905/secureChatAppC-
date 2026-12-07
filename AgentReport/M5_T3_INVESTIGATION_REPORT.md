# M5-T3 Investigation Report — Admin Approval & Membership

**Milestone:** M5 · **Task:** T3 (INVESTIGATION ONLY — no implementation) · **Branch:** `userGUIdev` · **Date:** 2026-12-07
**Scope:** Design a safe Admin Approval + Membership workflow. **No production code modified, no migrations created, no Admin Approval implemented, M5-T4 not started, M5 not frozen.**

---

## 1. Existing-Code Evidence

### 1.1 What already exists (verified in source)

| Component | Location | Evidence |
|---|---|---|
| Invitation state machine through WAITING_APPROVAL | `EfGroupRepository.RespondToInvitationAsync` | M5-T2.1: validation (invitation + target-only + `Status=='INVITED'` + live GROUP) and conditional UPDATE inside ONE explicit transaction; accept → `WAITING_APPROVAL` with `responded_at` set, reviewer fields NULL. |
| `GroupJoinRequestEntity` full lifecycle columns | `ChatDbContext.cs:299` | `Status`, `RespondedAt`, `ReviewedBy`, `ReviewedAt`, `ShareAllHistory`, `CreatedAt` — everything Admin Approval needs already exists. |
| `ConversationMemberEntity` interval model | `ChatDbContext.cs:224` | `JoinedAt`, `LeftAt`, `HistoryAccessFrom`, `LastReadMessageId`; re-join = new row. |
| Active-membership uniqueness | `UX_conversation_members_active` (ChatDbContext.cs:610-615) | Partial unique index on `(conversation_id, account_id) WHERE left_at IS NULL` — DB-enforced, race-safe. |
| Review metadata constraint | `CK_group_join_requests_review` (ChatDbContext.cs:867-871) | `APPROVED`/`REJECTED` **require** `reviewed_by` + `reviewed_at`; all other statuses **require** them NULL. The approval write is therefore constraint-guarded. |
| Status domain | `CK_group_join_requests_status` | 6 statuses incl. `APPROVED`, `REJECTED`. |
| Active-invitation uniqueness | `UX_group_join_requests_active` | `(conversation_id, target_user_id) WHERE status IN ('INVITED','WAITING_APPROVAL')` — a WAITING_APPROVAL row blocks duplicate invitations; terminal rows free the pair for re-invite. |
| Role domain | `CK_conversation_members_role` | `ADMIN`/`MEMBER` only; no OWNER possible. |
| Active-member count | `IGroupRepository.CountActiveMembersAsync` (EfGroupRepository.cs:262) | `CountAsync(cm.LeftAt == null)` — the capacity check primitive exists. |
| Active-role lookup | `IGroupRepository.GetActiveMemberRoleAsync` | Returns `"ADMIN"`/`"MEMBER"`/null for active memberships — the admin-authorization primitive exists. |
| Live-group check | `IsActiveGroupAsync` (EfGroupRepository.cs:186) | `Type == "GROUP" && DeletedAt == null` — reused by invite and respond. |
| Transactional pattern | M5-T1 `CreateGroupAsync`, M5-T2.1 `RespondToInvitationAsync` | Both use explicit `BeginTransactionAsync` + validate-then-write + commit/rollback. The approval workflow can follow the identical, already-proven pattern. |
| History read authorization (today) | `PrivateHistoryHandler` + `EfConversationRepository.IsParticipantAsync` (line 165) | Only PRIVATE history exists (`private.history_get`); authorization = active membership (`LeftAt == null`). **No group history read path exists yet** — `history.get` is the legacy global room. |
| Schema tests | `GroupJoinRequestSchemaIntegrationTests` (18 tests) | Proves: APPROVED/REJECTED require reviewer metadata; DECLINED must not carry it; `share_all_history` persists; WAITING_APPROVAL blocks new invitations; terminal rows free the pair; FK cascade/restrict behavior. |
| Invitation tests | `GroupInvitationIntegrationTests` (27) + `GroupInvitationResponseTransactionTests` (10) | Prove the M5-T2/M5-T2.1 behavior the approval flow builds on. |

### 1.2 Approved decisions governing the design (docs)

- **SDD §2.2 / line 51:** "Invite → INVITED → invitee accepts → WAITING_APPROVAL → admin APPROVED or REJECTED; invitee can DECLINE… **Admin selects share_all_history on approval. Transaction updates request and inserts membership; no duplicate active membership.**"
- **SDD line 53:** "If history shared: `history_access_from` set to **group creation timestamp**. Otherwise set to **join timestamp**. On leave/remove, server denies any further history fetch… Rejoin creates a new membership interval with fresh approval."
- **SDD line 115 / SDD-014:** max **50 members**; two equal roles; soft delete via `conversations.deleted_at` rejecting new operations.
- **DECISION_OVERRIDES:** equal admins, no OWNER; last admin cannot leave without replacement; each join is a separate interval; rejoin requires approval.
- **SAD line 89:** "Historic access policy is enforced in SQL/service queries, not only UI."
- **PROJECT_CONTEXT line 25:** all members can invite; admin approves/rejects and selects share_all_history or new-only.

### 1.3 Known unresolved design details (DECISION_OVERRIDES "Known unresolved")

Two directly affect M5-T3 and are flagged in §6:
1. "Confirm whether group invitation by a member who later leaves remains actionable."
2. "Define history visibility for rejoin with `share_all_history=false` and precise timestamp/message-id boundary semantics."

---

## 2. Proposed Transaction Workflow (Admin Approval)

New repository method (proposed signature, Core contract):

```csharp
Task<GroupApprovalStatus> ApproveInvitationAsync(
    long invitationId, long adminId, bool approve,
    bool shareAllHistory, CancellationToken ct = default);
```

Single explicit transaction (same pattern as M5-T2.1 — validate-then-write-then-commit):

```
BeginTransaction
 1. Read invitation (Id)                          → NotFound if missing
 2. invitation.TargetUserId / ConversationId captured
 3. Check Status == 'WAITING_APPROVAL'            → InvalidState otherwise
 4. Check caller is ACTIVE member with Role=='ADMIN'
    of invitation.ConversationId                  → NotAdmin/NotFound otherwise
 5. Check group still live (IsActiveGroupAsync)   → GroupNotFound otherwise
 6. Check target has no ACTIVE membership         → AlreadyMember otherwise
 7. IF approve:
      a. Count ACTIVE members                     → GroupFull if >= 50
      b. UPDATE group_join_requests
           SET status='APPROVED', reviewed_by=@admin,
               reviewed_at=@now, share_all_history=@share
           WHERE id=@id AND status='WAITING_APPROVAL'   (conditional)
      c. affected == 0 → lost race → InvalidState
      d. INSERT conversation_members
           (conversation_id, target, role='MEMBER',
            joined_at=@now, left_at=NULL,
            history_access_from = share ? group.CreatedAt : @now)
 8. IF !approve:
      UPDATE ... SET status='REJECTED', reviewed_by=@admin,
             reviewed_at=@now, share_all_history=false
      WHERE id=@id AND status='WAITING_APPROVAL'   (conditional)
      (no membership write; share_all_history forced false —
       meaningless for a rejected request)
 9. COMMIT  (steps b+d commit atomically or not at all)
catch → RollbackAsync + rethrow → handler maps to `unavailable`
```

Key properties:
- **Steps 7b + 7d are one atomic unit** — the SDD requirement "transaction updates request and inserts membership" is satisfied literally; a crash can never leave APPROVED-without-membership or membership-without-APPROVED.
- **No best-effort compensation** (M5-T2.1 lesson applied from the start).
- Rejection path writes only the request row — no membership, no capacity check needed.

## 3. Proposed Concurrency Strategy

| Scenario | Mechanism | Outcome |
|---|---|---|
| Two admins approve the SAME invitation | Both run the conditional UPDATE guarded on `status='WAITING_APPROVAL'`; PostgreSQL row-lock serializes them; the second re-evaluates the WHERE against the committed `APPROVED` → 0 rows → `InvalidState`. The membership INSERT (7d) only executes when `affected > 0`, so **only one membership row can ever be created**. | one Success + one InvalidState |
| Two admins approve DIFFERENT invitations (same group, near-full) | **Count-check race** — see below. | at most 50 |
| Approve vs Reject (same invitation) | Same conditional UPDATE guard — exactly one wins. | one terminal state |
| Approval vs group soft-delete | Group check inside the transaction (step 5) catches deletes committed before it. A delete committing between step 5 and COMMIT is the same READ COMMITTED window documented in M5-T2.1 — carried as a risk (§6), to be solved by the coordinated locking protocol when group deletion is implemented. | fail-closed for pre-commit deletes |
| Approval vs member leaving | Independent rows; `UX_conversation_members_active` prevents any duplicate-active anomaly; capacity count reads committed state. | consistent |

### 3.1 Capacity count-check race (the hard problem)

`CountActiveMembersAsync` (step 7a) followed by INSERT is a classic TOCTOU: two approvals for two different targets in a 49-member group can both count 49 and both insert → 51 members. **The schema has no declarative guard for member count** (a CHECK with a subquery is not possible in PostgreSQL; a trigger was ruled out by the M4-T4.1 lesson about global triggers interfering with parallel tests — though a *scoped* trigger would be an option, it adds hidden behavior).

**Recommended solution — serialization on the group row:**

```sql
SELECT ... FROM conversations WHERE id = @id FOR UPDATE;  -- step 0 inside tx
```

Taking a row lock on the conversation **inside the approval transaction** serializes all approvals (and any future member-add/remove path that takes the same lock) per group. The count-then-insert sequence is then race-free: the second approver blocks until the first commits, then counts 50 → `GroupFull`. Cost: approvals to the same group serialize (acceptable — they are rare, human-driven operations). This lock also mitigates the approval-vs-soft-delete window **if** the future `DeleteGroupAsync` takes the same lock — that coordination requirement is stated explicitly in §6.

Alternative considered and rejected: `advisory_xact_lock(hashtext('group:' || id))` — works but is invisible in the schema and easy to forget in future code paths; the `FOR UPDATE` lock is discoverable and standard.

## 4. Proposed History-Sharing Semantics

Per SDD line 53 (approved):

| `share_all_history` | `history_access_from` | Effect |
|---|---|---|
| `true` | **group creation timestamp** (`conversations.created_at`) | member may read the entire group history |
| `false` | **join timestamp** (= approval time = `joined_at`) | member may read only messages sent from the join moment onward |

Boundary semantics (resolving the DECISION_OVERRIDES open point for the join case): a message is readable iff `message.created_at >= membership.history_access_from` (inclusive). Since `history_access_from = joined_at = approval time`, messages sent *before* the approval instant are excluded — no leakage of pre-join content. For `share_all_history=true`, `created_at` of the group is the lower bound, which includes every group message by construction.

Enforcement point: **server-side query filter** in the future group-history read path (SAD: "enforced in SQL/service queries, not only UI") — the read query must join the caller's ACTIVE membership and filter `m.created_at >= cm.history_access_from`. This does not exist yet (only PRIVATE history exists); it is an M5-T4+ concern, but the approval workflow must write `history_access_from` correctly now, which the design above does.

Rejoin semantics: each approval creates a NEW membership interval with a fresh `history_access_from` (per SDD "Rejoin creates a new membership interval with fresh approval"). A rejoining user's access is governed by their newest interval only.

## 5. Existing Schema Compatibility — **No migration required**

Verified against `ChatDbContext` model + migrations snapshot:

- `group_join_requests`: has `reviewed_by`, `reviewed_at`, `share_all_history` columns; `CK_group_join_requests_review` already enforces the exact reviewer-metadata rule the approval write needs; `UX_group_join_requests_active` frees the (conversation, target) slot when the row leaves INVITED/WAITING_APPROVAL.
- `conversation_members`: has `history_access_from`; `UX_conversation_members_active` already prevents duplicate active memberships at the DB level (the "no duplicate active membership" SDD requirement is DB-enforced, not just application logic).
- `CK_conversation_members_role` restricts the inserted role to ADMIN/MEMBER — approval inserts `MEMBER`.
- FKs: `conversation_id` CASCADE, `account_id`/`reviewed_by` RESTRICT — an approval cannot reference a deleted account/group.
- Capacity (50) is **not** DB-enforceable declaratively → application logic + `FOR UPDATE` serialization (§3.1). This is an application-logic gap, not a schema gap.

**Conclusion: zero schema changes; the entire workflow fits the existing tables and constraints.**

## 6. Risks and Unresolved Decisions

1. **Approval-vs-soft-delete window (READ COMMITTED):** same residual race as M5-T2.1. Mitigation available: the proposed `FOR UPDATE` on the conversation row must ALSO be taken by the future `DeleteGroupAsync` — **explicit coordination requirement** to be written into the deletion task. Until deletion exists, the in-transaction check is the only guard (fail-closed for already-deleted groups).
2. **Inviter who later left (DECISION_OVERRIDES open point):** the invitation row stays WAITING_APPROVAL even if the inviter has since left the group. Recommended rule (needs approval before coding): the invitation remains actionable — approval authorization depends on the *approving* admin's current membership, not the (historical) inviter's. The `requested_by` FK is RESTRICT so the history is preserved either way.
3. **Rejoin with `share_all_history=false` boundary:** proposed inclusive `created_at >= history_access_from` semantics in §4; needs explicit sign-off since DECISION_OVERRIDES lists it as unresolved.
4. **`share_all_history` on REJECTED:** forced `false` (proposed) — the column is meaningless for a rejected request; constraint-compatible (review constraint only mandates reviewer fields).
5. **Last-admin rule** ("last admin cannot leave without replacement") belongs to LeaveGroup/RemoveMember (M5-T4+), not approval — out of scope here but must not be broken by approval logic (approval never touches existing memberships' roles).
6. **Group history read path does not exist yet:** approval writes `history_access_from` correctly, but there is no consumer until group messaging/history (M5-T4+). Tests can only assert the stored value, not end-to-end visibility.
7. **`FOR UPDATE` lock scope:** every future membership-mutating operation (leave, remove, assign admin) must take the same lock or the capacity guarantee weakens — must be documented in the implementation.

## 7. Recommended Implementation Plan (for approval before coding)

1. **Core contract** (`IGroupInvitationRepository` or new `IGroupApprovalRepository` — recommend extending the existing interface, same aggregate): add `GroupApprovalStatus` enum (`Success`, `NotFound`, `InvalidState`, `NotAdmin`, `GroupNotFound`, `AlreadyMember`, `GroupFull`, `Failed`) + `ApproveInvitationAsync(invitationId, adminId, approve, shareAllHistory, ct)`.
2. **EF implementation** in `EfGroupRepository`: transaction per §2, `FOR UPDATE` on `conversations` row (raw SQL via `SqlQuery` or `FromSqlRaw` inside the transaction) before the capacity count, conditional UPDATE + membership INSERT.
3. **Handler** `GroupApprovalHandler` (message types `groups.approve_invitation` / `groups.approval_result` — or a single `groups.review_invitation` with an `approve` flag, mirroring `groups.respond_invitation`): unauthenticated → `unauthorized`; payload validation; resolve admin from auth identity; map statuses to error codes; register in BOTH DI lists.
4. **Protocol**: new request/result contracts in `Contracts.cs` + message types in `MessageTypes.cs` (additive only).
5. **Client transport + WPF**: admin review UI (list WAITING_APPROVAL requests for groups the user admins, Approve/Reject + share-history toggle). Needs a new "list pending approvals for my groups" repository method — flag as a design decision (new message type vs. extending `groups.list_invitations`).
6. **Tests** (§8), then build + full regression.

Estimated touchpoints: ~8-10 files, same one-file-per-commit discipline.

## 8. Required Tests

**Unit (in-memory, no PostgreSQL):**
1. Unauthenticated approve/reject → `unauthorized`.
2. Missing/invalid payload → `invalid_request`.
3. Status mapping: `NotAdmin`→`not_member`/`forbidden`, `GroupFull`→`group_full`, `AlreadyMember`→`already_member`, `InvalidState`→`invalid_state`, `NotFound`→`invitation_not_found`, `GroupNotFound`→`group_not_found`, `Failed`→`unavailable`.
4. RequestId correlation preserved.
5. Dispatcher routing + unknown-type error envelope.

**PostgreSQL integration (securechat_test only):**
6. Admin approve → `APPROVED` + reviewer metadata set + membership row created with correct `history_access_from` (both share=true → group `created_at`, and share=false → `joined_at`).
7. Admin reject → `REJECTED` + reviewer metadata + **no** membership row + `share_all_history=false`.
8. MEMBER (non-admin) attempt → rejected, nothing written.
9. Former admin (left group) attempt → rejected.
10. Wrong invitation id / other group's admin → `NotFound` (no enumeration).
11. Non-WAITING_APPROVAL row (INVITED, DECLINED, APPROVED) → `InvalidState`, nothing written.
12. Group full (seed 50 members) → `GroupFull`, no membership, request still WAITING_APPROVAL.
13. Target already active member → `AlreadyMember`.
14. **Two admins approve same invitation concurrently** (`Task.WhenAll`) → one Success + one InvalidState; exactly ONE membership row.
15. **Two admins approve different invitations concurrently at capacity boundary** (49 members) → exactly one Success + one GroupFull; exactly 50 active members.
16. Approve vs Reject concurrently → exactly one terminal state.
17. Soft-deleted group → `GroupNotFound`, nothing written.
18. Transaction rollback: simulated pre-commit failure (raw ADO.NET dispose-without-commit pattern from M5-T2.1) → no APPROVED row, no membership row.
19. Rejoin scenario: approve → member leaves (`left_at` set) → re-invite → approve again → second interval with fresh `history_access_from`; `UX_conversation_members_active` holds.
20. Regression: group creation, invitation accept (WAITING_APPROVAL), private messaging all still green.

---

**Status: INVESTIGATION COMPLETE — no code changed, nothing to build/test, no migrations. Awaiting review before implementation.**
