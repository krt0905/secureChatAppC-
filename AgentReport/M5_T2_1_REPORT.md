# M5-T2.1 Report — Group Invitation Response Transaction Consistency

**Milestone:** M5 · **Task:** T2.1 · **Branch:** `userGUIdev` · **Date:** 2026-12-07
**Scope:** Transaction/atomicity correction of `EfGroupRepository.RespondToInvitationAsync` only. No Admin Approval, no membership creation, no M5-T3, no schema changes.

---

## 1. Root Cause

The M5-T2 implementation of `RespondToInvitationAsync` performed the conditional UPDATE **first**, committed it (EF `ExecuteUpdateAsync` auto-commits outside an explicit transaction), and only **then** validated that the group was still an active GROUP. If that post-commit validation failed, the code attempted a **best-effort compensation**: a second `ExecuteUpdateAsync` restoring `Status = 'INVITED'` and `RespondedAt = null`.

That compensation was not an atomic rollback:

- The invalid state (`WAITING_APPROVAL` on an invitation whose group is gone) was **visible to other transactions** between the first COMMIT and the compensation UPDATE.
- The compensation itself could fail (connection loss, process crash between the two statements), leaving the invalid state permanently.
- A future Admin Approval (M5-T3) reading in that window would observe `WAITING_APPROVAL` for a dead group.

## 2. Source-Level Evidence

**Before (M5-T2, `src/Chat.Server.Infrastructure/EfGroupRepository.cs`):**

```csharp
int affected = await context.GroupJoinRequests
    .Where(g => g.Id == invitationId && g.TargetUserId == targetId &&
                g.Status == StatusInvited)
    .ExecuteUpdateAsync(...);          // ← auto-COMMIT happens HERE

if (affected > 0)
{
    var invitation = await context.GroupJoinRequests
        .AsNoTracking()
        .SingleAsync(g => g.Id == invitationId, ...);   // ← validation AFTER commit

    if (!await IsActiveGroupAsync(context, invitation.ConversationId, ...))
    {
        await context.GroupJoinRequests
            .Where(g => g.Id == invitationId)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(g => g.Status, StatusInvited)
                .SetProperty(g => g.RespondedAt, (DateTimeOffset?)null),
                CancellationToken.None);               // ← best-effort restore
        return GroupInvitationRespondStatus.GroupNotFound;
    }
    ...
}
```

Supporting facts verified in source:

- `ChatDbContext` / `GroupJoinRequestEntity` (`src/Chat.Server.Infrastructure/ChatDbContext.cs:299`): no transaction is opened implicitly by `ExecuteUpdateAsync`; each call is its own auto-committed statement.
- `IsActiveGroupAsync` (EfGroupRepository.cs:186) filters `Type == "GROUP" && DeletedAt == null` — the check the old code ran too late.
- **No group soft-delete operation exists yet**: `grep DeleteGroup|DeleteConversation` over `src/` returns nothing; `IGroupRepository` has only Create/Find/Role/Count methods. Soft-delete is only exercised by tests (`SoftDeleteGroupAsync` writes `DeletedAt` directly). So the race window is real at the data level but no production deleter exists today.
- `UX_group_join_requests_active` (ChatDbContext.cs:863-870) covers invite-side uniqueness only; it does not protect the respond path.
- `CK_group_join_requests_review` requires `reviewed_by/reviewed_at` NULL for `WAITING_APPROVAL` — the invalid intermediate state was constraint-legal, i.e. nothing would have blocked it.

## 3. Transaction Boundaries (after correction)

| Step | Statement | Visibility |
|---|---|---|
| 1 | `BeginTransactionAsync` | transaction opens |
| 2 | Read invitation (`SingleOrDefaultAsync`) | uncommitted read of committed data |
| 3 | Authorization checks (`TargetUserId`, `Status == 'INVITED'`) | no writes yet |
| 4 | `IsActiveGroupAsync` (live GROUP check) | no writes yet |
| 5 | Conditional `ExecuteUpdateAsync` guarded on `Id + TargetUserId + Status='INVITED'` | visible only inside the transaction |
| 6 | `CommitAsync` | the UPDATE becomes visible atomically — or |
| 6′ | any failure / early return | `RollbackAsync` (explicit in catch, implicit on dispose) — **nothing was ever written** |

Answers to the required questions:

1. **When does the transaction begin?** Immediately after the context is created, before any read (EfGroupRepository.cs, `RespondToInvitationAsync`).
2. **When does the UPDATE become visible?** Only at COMMIT (step 6); before that, other sessions under READ COMMITTED see the old `INVITED` row.
3. **When does COMMIT occur?** Only after validation (steps 2–4) succeeded and the conditional UPDATE reported `affected > 0`.
4. **Can another transaction observe WAITING_APPROVAL before group validation?** No — validation now happens before the UPDATE, inside the same transaction; the invalid intermediate state no longer exists even transiently.
5. **Can a concurrent group soft-delete invalidate the operation?** A soft-delete that commits **before** step 4 is caught (test `Respond_SoftDeletedGroup_Rejected_InvitationUntouched`). A soft-delete committing **between step 4 and step 6** is still possible under READ COMMITTED — see §9 (documented risk, not claimed solved).
6. **Can the compensation UPDATE fail?** The compensation no longer exists. Any failure before COMMIT rolls back; there is nothing to compensate.
7. **Could future Admin Approval observe an invalid intermediate state?** No — the only states ever committed are `INVITED` (untouched) or the final `WAITING_APPROVAL`/`DECLINED` of a validated, live group.

## 4. Concurrency Strategy

- **Accept vs Decline:** unchanged conditional UPDATE guarded on `Status == 'INVITED'`. Under PostgreSQL READ COMMITTED, two concurrent responses serialize on the row lock; the second re-evaluates the WHERE clause against the committed new status, matches 0 rows, and maps to `InvalidState`. Verified by `Respond_ConcurrentAcceptAndDecline_ExactlyOneWins`.
- **Lost race path:** `affected == 0` → re-read inside the same transaction → `NotFound` (null / wrong target) or `InvalidState`. The transaction wrote nothing; dispose rolls it back.
- **Invite-side uniqueness:** unchanged — `UX_group_join_requests_active` remains the final boundary (23505 → `DuplicateInvitation`).

## 5. Changes Made

| File | Change |
|---|---|
| `src/Chat.Server.Infrastructure/EfGroupRepository.cs` | `RespondToInvitationAsync` rewritten: explicit `IDbContextTransaction` wrapping validation (invitation exists, target-only, still INVITED, group still live) + conditional UPDATE + COMMIT; catch → `RollbackAsync` + rethrow; post-commit compensation deleted. |
| `src/Chat.Server.Core/Groups/IGroupInvitationRepository.cs` | Interface/enum doc comments updated to describe the transactional respond (documentation only — no signature change). |
| `Tests/IntegrationTests/Chat.Server.Tests/GroupInvitationResponseTransactionTests.cs` | New: 10 PostgreSQL integration tests (§6). |

No handler, protocol, client, WPF, or schema changes. No new abstractions.

## 6. PostgreSQL Integration Results (securechat_test only)

New suite `GroupInvitationResponseTransactionTests` — **10/10 passed**:

1. `Accept_Succeeds_Transactionally` — WAITING_APPROVAL, responded_at set, reviewer fields NULL.
2. `Decline_Succeeds_Transactionally` — DECLINED, responded_at set, reviewer fields NULL.
3. `Respond_ConcurrentAcceptAndDecline_ExactlyOneWins` — one Success + one InvalidState; single terminal state.
4. `Respond_InvalidTransition_Rejected_NoStateChange` — WAITING_APPROVAL row never re-answered.
5. `Respond_WrongTarget_Rejected_NoStateChange` — row untouched, still INVITED.
6. `Respond_SoftDeletedGroup_Rejected_InvitationUntouched` — GroupNotFound **before any write**; row stays INVITED with NULL responded_at (no compensation needed).
7. `Respond_PreCommitFailure_RollsBack_NoPartialState` — raw ADO.NET transaction UPDATEs the row to WAITING_APPROVAL then disposes **without Commit** (the exact failure window); row remains INVITED, and the repository's transactional respond still succeeds afterwards.
8. `Respond_HistoryPreserved_NoMembershipCreated` — DECLINED row preserved; no `conversation_members` row.
9. `GroupCreation_StillWorks_AfterTransactionalRespond` — regression.
10. `PrivateMessaging_StillWorks_AfterTransactionalRespond` — regression.

No global test triggers used (per task requirement); cleanup is scoped to per-instance ids in FK-safe order.

## 7. Build and Regression Results (exact commands and counts)

```
dotnet build ChatApp.sln -p:EnableWindowsTargeting=true --nologo -v q
→ Build succeeded. 0 errors.

dotnet test Tests/UnitTests/Chat.Protocol.Tests/Chat.Protocol.Test.csproj --no-build --nologo
→ Passed! Failed: 0, Passed: 49, Skipped: 0

dotnet test Tests/UnitTests/Chat.Client.Tests/Chat.Client.Tests.csproj --no-build --nologo
→ Passed! Failed: 0, Passed: 63, Skipped: 0

$env:CHATAPP_TEST_DB='Host=localhost;Port=5432;Database=securechat_test;...'
dotnet test Tests/IntegrationTests/Chat.Server.Tests/Chat.Server.Tests.csproj --no-build --nologo
→ Passed! Failed: 0, Passed: 588, Skipped: 0
```

**Total: 49 + 63 + 588 = 700/700 passed, 0 failed, 0 skipped** (578 prior + 10 new).

Note: during development, two intermediate full-suite runs showed transient cross-class failures (up to 9) caused by the first version of the pre-commit test killing PostgreSQL backends of the shared test database (`pg_terminate_backend` on all other pids). That approach was replaced with the scoped raw-transaction rollback simulation; after the fix, three consecutive full-suite runs are green (588/588). `securechat_dev` was never touched.

## 8. Commit Hash per File (one file per commit)

| Commit | File |
|---|---|
| `72f44c2` | `src/Chat.Server.Core/Groups/IGroupInvitationRepository.cs` |
| `bffc62d` | `src/Chat.Server.Infrastructure/EfGroupRepository.cs` |
| `3923dde` | `Tests/IntegrationTests/Chat.Server.Tests/GroupInvitationResponseTransactionTests.cs` |

Report committed separately (see git log). Pre-existing user modifications (`AgentReport/M4_T5_FINAL_VERIFICATION_REPORT.md`, `AgentReport/M4_T6_REPORT.md`) remain unstaged and untouched.

## 9. Remaining Risks

1. **Concurrent soft-delete race window (documented, not solved):** under READ COMMITTED, a group soft-delete committing between the in-transaction group check and the COMMIT could still let the response advance on a just-deleted group. Full protection requires a **coordinated locking protocol with the future group-deletion operation** (e.g. the deleter takes a row lock on active `group_join_requests` for the conversation, or both operations run under a shared advisory lock / `SELECT ... FOR UPDATE` on the conversation row). No production soft-delete path exists yet, so this cannot be implemented or tested today — it is explicitly **not** claimed as solved and must be carried into the group-deletion task.
2. **Admin Approval (M5-T3)** must re-validate the group state when approving; the corrected respond path guarantees it will never see an invalid intermediate state from this operation.
3. **50-member cap** remains an M5-T3 (membership creation) concern, unchanged.

## 10. Scope Confirmation

- ✅ M5-T2.1 only — no Admin Approval, no membership creation, no group messaging/history/management, no M5-T3.
- ✅ M5 not frozen; no `milestone5` branch; frozen milestone branches untouched.
- ✅ No schema changes; no new abstractions; target-only authorization and invitation history preserved.
- ✅ `securechat_test` only; `securechat_dev` untouched; no global test triggers.
- ✅ All reported results are actual executed runs.
