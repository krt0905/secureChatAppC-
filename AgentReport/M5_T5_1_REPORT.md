# M5-T5.1 — Fix Group Invitation vs Approval Concurrency — Report

**Milestone:** M5 · **Task:** T5.1 · **Branch:** `userGUIdev` · **Date:** 2026-12-08
**Status:** COMPLETED — race fixed, all suites green across 5 repeated full runs.

---

## 1. Root cause evidence

Source-level verification of `EfGroupRepository` (pre-fix state, commit `14030fb`):

1. **When membership was checked** — `InviteUserAsync` ran the BR-07 target-active pre-check (`ConversationMembers.AnyAsync(... LeftAt == null)`) **unlocked**, outside any transaction, before the INSERT.
2. **When the invitation was inserted** — `context.GroupJoinRequests.Add(...)` + `SaveChangesAsync()` in a separate implicit transaction, after all pre-checks.
3. **When the approval committed** — `ReviewInvitationAsync` takes the conversations `FOR UPDATE` lock, conditionally UPDATEs the invitation to APPROVED and INSERTs the membership row, then COMMITs.
4. **Why the partial unique index did not prevent the race** — `UX_group_join_requests_active` is a *partial* index covering only ACTIVE statuses (`INVITED`/`WAITING_APPROVAL`). Race interleaving: (a) invite's BR-07 pre-check runs — target not yet a member → passes; (b) approval commits — target becomes an ACTIVE member and the original invitation becomes terminal APPROVED (outside the index predicate); (c) invite's INSERT lands — no active invitation exists for the target, so the index does not fire → invite returns `Created` for a user who is now an active member. This is exactly the failure the existing test `Review_VsInvite_Concurrent_AtMostOneActiveInvitation` asserted against ("Unexpected invite status Created", reproduced ~1 in 5–8 runs, also in isolation, during M5-T5).
5. **Additional lock-order issue** — none. `RespondToInvitationAsync` and `ReviewInvitationAsync` already take the conversations `FOR UPDATE` lock first (M5-T3 convention); `InviteUserAsync` was the only membership-mutating operation that did not, so no cycle was possible — the fix adds the missing lock to the same single order.

## 2. Concurrency correction

`InviteUserAsync` rewritten to the validate-then-write-then-commit pattern inside one explicit transaction (commit `8574ff7`):

```
BEGIN TRANSACTION
1. SELECT "Id" FROM conversations WHERE "Id" = @id AND type='GROUP' AND deleted_at IS NULL FOR UPDATE
   → no row: GroupNotFound (subsumes the old unlocked IsActiveGroupAsync check, BR-04)
2. Validate (all AFTER the lock, so any concurrent approval has committed):
   - inviter is ACTIVE member            → else NotMember (BR-02/BR-03)
   - target is not an ACTIVE member      → else AlreadyMember (BR-07)
   - target account exists               → else TargetNotFound (BR-06)
   - no ACTIVE invitation for the target → else DuplicateInvitation (BR-08 pre-check)
3. INSERT INVITED row (requested_by = inviter, target_user_id = target — direction preserved)
4. COMMIT
```

- Any failure/early return before COMMIT rolls back — nothing was ever written; **no post-commit compensation**.
- The unique-violation catch (`23505` → `DuplicateInvitation`) is retained as the database-level backstop for BR-08.
- Preserved unchanged: ADMIN/MEMBER invitation permissions, self-invite prevention (`SelfInvite` checked before the transaction), duplicate-invitation handling, `requested_by`/`target_user_id` direction, invitation history (terminal rows never deleted), RequestId correlation (handler layer untouched), all existing status codes.
- The now-unused private helper `IsActiveGroupAsync` was removed (its check is subsumed by the lock query).
- **No schema changes, no migrations.**

## 3. Locking strategy

All three membership-mutating operations now share one serialization point and one lock order:

```
conversations FOR UPDATE  →  group_join_requests  →  conversation_members
```

- `InviteUserAsync` (M5-T5.1), `RespondToInvitationAsync` (M5-T3 final verification), `ReviewInvitationAsync` (M5-T3) — identical order, so no deadlock cycle is possible.
- Recorded in `docs/DECISION_OVERRIDES.md` (new row "Invite acquires the group row lock (M5-T5.1, approved)"), which also states that future Leave/Remove/SoftDelete operations must follow the same convention.

## 4. Concurrency verification (task section 5)

| Scenario | Result |
|---|---|
| 1. Invite vs Approve — no active invitation for an active member | `Invite_VsApprove_Concurrent_InviteNeverCreatedForActiveMember` (10 race iterations per run): invite is `AlreadyMember` or `DuplicateInvitation`, never `Created`; 0 active invitations; exactly 1 membership interval |
| 2. Invite vs Invite — exactly one active invitation | Existing `Invite_ConcurrentInvitations_ExactlyOneActiveRow` still green (now serialized by the lock; unique index remains the backstop) |
| 3. Reverse-direction invitations | Not applicable to GROUP invitations (single `requested_by`/`target_user_id` direction, covered by `Invite_PreservesDirection_InviterAndTarget`) |
| 4. Respond vs Invite — consistent state | Existing `Respond_VsInvite_Concurrent_AtMostOneActiveInvitation` green |
| 5. Respond vs Approve — no invalid transitions | Existing `Respond_AcceptVsApprove_Concurrent_ConsistentOutcome` and `Respond_AcceptVsReject_Concurrent_NeverAnyMembership` green |
| 6. Two admins approving different invitations — max 50 members | Existing `Approve_ConcurrentDifferentInvitations_AtCapacityBoundary` green |
| 7. No deadlocks from inconsistent lock order | New `Invite_Respond_Approve_ThreeWay_NoDeadlock_ConsistentState` runs all three operations concurrently — completes without deadlock, final state consistent (membership IFF APPROVED, ≤1 active invitation) |

## 5. Files changed and commit per file

| # | File | Commit |
|---|------|--------|
| 1 | `src/Chat.Server.Infrastructure/EfGroupRepository.cs` | `8574ff7` |
| 2 | `Tests/IntegrationTests/Chat.Server.Tests/GroupApprovalIntegrationTests.cs` | `9b4a0f3` |
| 3 | `docs/DECISION_OVERRIDES.md` | `0d83f83` |
| 4 | `AgentReport/M5_T5_1_REPORT.md` (this report) | *(committed separately after this file)* |

Every commit stages exactly one file (explicit `git add <path>`, `git diff --cached --stat` verified before each). No push performed.

## 6. Test results

New tests (3, in `GroupApprovalIntegrationTests`):

- `Invite_VsApprove_Concurrent_InviteNeverCreatedForActiveMember` — the original race, repeated over 10 fresh fixtures per run (the defect only manifested ~1 in 5–8 schedulings, so a single race execution was too weak a probe). Asserts invite ∈ {AlreadyMember, DuplicateInvitation}, exactly one membership interval, zero active invitations.
- `Invite_Respond_Approve_ThreeWay_NoDeadlock_ConsistentState` — all three locking operations in flight; consistent final state.
- `Invite_UnderLock_SoftDeletedGroup_StillGroupNotFound` — the lock query still rejects soft-deleted groups and writes nothing.

### Commands and counts

```
dotnet build ChatApp.sln -p:EnableWindowsTargeting=true --nologo -v q
  → 0 Error(s)

dotnet test Tests/UnitTests/Chat.Protocol.Tests/Chat.Protocol.Test.csproj --no-build --nologo
  → Passed! - Failed: 0, Passed: 49, Skipped: 0, Total: 49

dotnet test Tests/UnitTests/Chat.Client.Tests/Chat.Client.Tests.csproj --no-build --nologo
  → Passed! - Failed: 0, Passed: 63, Skipped: 0, Total: 63

$env:CHATAPP_TEST_DB='Host=localhost;Port=5432;Database=securechat_test;Username=postgres;Password=***'
dotnet test Tests/IntegrationTests/Chat.Server.Tests/Chat.Server.Tests.csproj --no-build --nologo
  → 5 consecutive runs, ALL: Passed! - Failed: 0, Passed: 701, Skipped: 0, Total: 701
```

**Total: 813 tests (49 + 63 + 701), 0 failures.** Baseline after M5-T5 was 810; +3 new tests. xUnit parallel execution left enabled. Only `securechat_test` used; `securechat_dev` untouched.

### Repeated-run stability

- Full Server suite: **5/5 consecutive runs green** (previously the flaky race test failed ~1 in 5–8 runs).
- The new race regression test alone: **10/10 consecutive runs green**.
- Database hygiene after all runs (psql against `securechat_test`): orphan `conversation_members` = 0, orphan `group_join_requests` = 0, leftover test triggers = 0, leftover test functions = 0.

## 7. Remaining risks

1. **Soft-delete coordination** (pre-existing, unchanged): a future `DeleteGroupAsync` must take the conversations `FOR UPDATE` lock first per the recorded convention; until that operation exists, a soft delete performed outside the convention could still race an in-flight invite/respond/review. Documented in DECISION_OVERRIDES.md.
2. **In-flight push race** from M5-T4 remains documented and unchanged (unreachable until a leave/remove path writes `left_at`).
3. The invite path now holds the group row lock for the duration of validation + INSERT; under heavy concurrent membership operations on the *same* group this serializes them by design (correctness over throughput). Cross-group operations are unaffected (per-group row locks).
4. Unrelated pre-existing working-tree modifications (`AgentReport/M4_T5_FINAL_VERIFICATION_REPORT.md`, `AgentReport/M4_T6_REPORT.md`) remain unstaged and uncommitted, as before.

## 8. Scope compliance

Not implemented (per task): Group Leave, Remove Member, Role Management, Group Soft Delete, Group Messaging changes, Group History changes, M5-T6. M5 not frozen. Stopping after M5-T5.1 and waiting for review.
