# M5-T6 Final Security & Concurrency Verification Report

**Task:** M5-T6 Final Security Verification — prove S4 and O5 using the real PostgreSQL transaction paths and the corrected coordinator.
**Branch:** `userGUIdev` · **Date:** 2026-12-09 · **Base commit:** `94973d5` (M5-T6 implementation report)

---

## 1. Source-Level Findings (S4 / O5 paths)

### S4 — `EfMessageRepository.SaveGroupMessageAsync` (`src/Chat.Server.Infrastructure/EfMessageRepository.cs`)
Verified line-by-line against the approved decision:
1. `BEGIN` transaction.
2. `FOR SHARE` on the conversations row (`type = 'GROUP' AND deleted_at IS NULL`) — the group-liveness serialization point. Empty result → `GroupNotFound`.
3. Idempotency fast path: existing row for `operation_id` → text comparison → `Duplicate` (returns original row, `WasDuplicate=true`) or `OperationConflict` (returns original row, `IsConflict=true`). The fast path intentionally SKIPS the membership check — a retry after revocation still resolves to the original outcome.
4. Membership check (`left_at IS NULL`) → `NotMember` when revoked.
5. `INSERT`; unique-violation (23505) catch re-reads the winner row and returns its outcome (lost-race safety).
6. `COMMIT` — the authorization linearization point.

### O5 — corrected Approach A (`src/Chat.Server/GroupDeliveryCoordinator.cs`)
- One `SemaphoreSlim(1,1)` per GROUP conversation in a `ConcurrentDictionary` (atomic `GetOrAdd` — exactly one gate per group).
- `WithDeliveryGateAsync` and `WithRevocationGateAsync` share the SAME per-group gate: delivery (read fresh member list → enqueue pushes) and revocation (commit) can never interleave for one group.
- No global lock: different groups never contend (proven by `O5_MultipleGroups_RevocationsAreIndependent`).
- `EfGroupRepository` management operations (`LeaveGroupAsync`, `RemoveMemberAsync`, `SetMemberRoleAsync`, `DeleteGroupAsync`) each acquire the revocation gate around their `FOR UPDATE` transaction, so the COMMIT happens while the gate is held.
- Lock ordering (DB conversation lock → delivery gate → session outbound channel) is respected by callers.

**Finding:** implementation matches the approved decisions. No source changes were required for this task.

---

## 2. O5 Integration Evidence (real PostgreSQL + real coordinator)

New file: `Tests/IntegrationTests/Chat.Server.Tests/GroupSecurityVerificationTests.cs` (20 tests, all against `securechat_test` with the real `EfGroupRepository`, `EfMessageRepository`, `GroupDeliveryCoordinator`, real `SessionManager` and observable `FakeChatSession` recipients; every interleaving forced with `TaskCompletionSource` barriers — no sleeps, no random races).

| Test | Proves |
|---|---|
| `O5_DeliveryInsideGate_BeforeRevocationCommit_MayEnqueue` | Delivery pass inside the gate enqueues to the member before the revocation COMMIT — allowed (no retraction). |
| `O5_DeliveryAfterRevocationCommit_NeverEnqueuesToRevoked` | New delivery pass after the leave COMMIT reads the fresh member list; revoked member gets 0 pushes; DB shows `left_at` set. |
| `O5_ConcurrentRemoveVsSend_SendAfterCommit_Rejected` | Send started after `RemoveMemberAsync` COMMIT → `NotMember`. |
| `O5_LeaveVsSend_SendStartedBeforeCommit_CanCommitFirst` | Send authorized before the leave persists; message survives revocation. |
| `O5_DeleteVsSend_SendAfterDeleteCommit_Rejected` | Send after `DeleteGroupAsync` COMMIT → `GroupNotFound` (live-GROUP predicate fails). |
| `O5_RevocationCommitFailure_ReleasesGate` | Failed (rolled-back) revocation still releases the gate; subsequent delivery proceeds. |
| `O5_CancellationDuringGateWait_PropagatesAndReleasesNothing` | Cancelled waiter propagates `OperationCanceledException` without corrupting the gate; holder completes; gate reusable. |
| `O5_MultipleGroups_RevocationsAreIndependent` | Group A's gate held does not block group B's revocation — no global lock. |

**Result: 8/8 passed.**

---

## 3. S4 Integration Evidence (real transactions)

| Test | Proves |
|---|---|
| `S4_SendHoldsForShare_RevocationWaits` | A held `FOR SHARE` blocks a `FOR UPDATE NOWAIT` probe (exception raised) — the exact lock conflict S4 relies on; an authorized send still commits. |
| `S4_SendAfterRevocationCommit_Rejected_NoPersistence` | Send after leave COMMIT → `NotMember`, no row persisted. |
| `S4_ConcurrentSends_RemainPossible` | Concurrent sends by active members both succeed (`FOR SHARE` is compatible with `FOR SHARE`). |
| `S4_IdempotentRetry_AfterRevocation_ReturnsOriginal` | Same `operation_id` after revocation → `Duplicate` with the ORIGINAL row (`WasDuplicate=true`, `IsConflict=false`); exactly 1 row in DB. |
| `S4_RetryWithDifferentText_AfterRevocation_IsConflict` | Same `operation_id`, different text, after revocation → `OperationConflict` returning the ORIGINAL row with `IsConflict=true` and the original text; no new row. |
| `S4_UnknownOperationId_AfterRevocation_CannotCreate` | Unknown `operation_id` after revocation → `NotMember`; nothing persisted. |

**Result: 6/6 passed.**

---

## 4. Idempotency Verification

- Duplicate retry (same text): returns original row, `WasDuplicate=true`, `IsConflict=false`, `IsOk=true` — works even after the sender was revoked (fast path skips membership check by design).
- Conflict retry (different text): returns original row, `IsConflict=true`, `IsOk=false`, original text preserved — never the new text.
- Unknown operation id after revocation: cannot create a new row (`NotMember`).
- Unique-violation race path: concurrent duplicate inserts resolve to one winner row (23505 catch re-reads winner) — covered by `S4_ConcurrentSends_RemainPossible` and the idempotency tests asserting `COUNT == 1`.

---

## 5. Management Regression (repository level, real PostgreSQL)

| Test | Proves |
|---|---|
| `Mgmt_Leave_PreservesInterval_AndDeniesHistory` | Leave closes the interval (`left_at` set), history boundary becomes null. |
| `Mgmt_LastAdmin_Protected_FromLeaveRemoveDemote` | Last active ADMIN protected from leave, remove, and demotion (O1/O2). |
| `Mgmt_AdminCap_ThreeMax_FourthPromotionRejected` | 4th ADMIN promotion rejected (`AdminLimitReached`, O7: max 3). |
| `Mgmt_SoftDelete_CancelsInvitations_PreservesTerminal` | Soft delete sets `deleted_at`, cancels INVITED/WAITING_APPROVAL invitations atomically, preserves terminal rows (O4). |
| `Mgmt_RoleChange_PreservesIntervalFields` | Role change touches only `role`; `joined_at`/`left_at`/`history_access_from` untouched. |
| `Mgmt_GroupHistoryAuthorization_Preserved` | Active member has a history boundary; outsider and former member have none; history rows remain readable for remaining members. |

**Result: 6/6 passed.**

---

## 6. Test Stability Investigation

**Flaky test identified:** `MessagingSchemaIntegrationTests.ExistingAccountsAndConversations_Unchanged_AfterMigration`.

**Root cause:** the test snapshotted account ids and conversation rows in two SEPARATE queries. Concurrent xUnit test classes delete their own accounts in cleanup between the two reads, so a conversation could appear to reference a "missing" creator that actually existed at snapshot time.

**Fix (commit `3b44851`):** the orphan check is now a single self-consistent database query (`conversations WHERE NOT EXISTS matching account`), so the assertion can no longer race concurrent cleanups. The test was NOT skipped or weakened — it still verifies FK integrity and conversation types.

**Stability evidence — 5 consecutive full Server suite runs, all green:**

| Run | Result | Duration |
|---|---|---|
| 1 | 733/733 passed, 0 failed | 45 s |
| 2 | 733/733 passed, 0 failed | 38 s |
| 3 | 733/733 passed, 0 failed | 37 s |
| 4 | 733/733 passed, 0 failed | 35 s |
| 5 | 733/733 passed, 0 failed | 38 s |

---

## 7. Build & Test Results

- **Build:** `dotnet build ChatApp.sln -p:EnableWindowsTargeting=true --nologo -v q` → **Build succeeded** (only NU1900 NuGet-index connectivity warnings; no errors).
- **Chat.Protocol.Tests:** `dotnet test Tests/UnitTests/Chat.Protocol.Tests/Chat.Protocol.Test.csproj --no-build` → **49/49 passed**.
- **Chat.Client.Tests:** `dotnet test Tests/UnitTests/Chat.Client.Tests/Chat.Client.Tests.csproj --no-build` → **63/63 passed**.
- **Chat.Server.Tests (integration, real PostgreSQL `securechat_test`):** `CHATAPP_TEST_DB=... dotnet test Tests/IntegrationTests/Chat.Server.Tests/Chat.Server.Tests.csproj --no-build` → **733/733 passed** (was 713 before this task; +20 new security verification tests), verified stable across 5 consecutive runs.

---

## 8. Files Changed

| File | Change |
|---|---|
| `Tests/IntegrationTests/Chat.Server.Tests/GroupSecurityVerificationTests.cs` | NEW — 20 integration tests (8 O5, 6 S4, 6 management regression) against real PostgreSQL. |
| `Tests/IntegrationTests/Chat.Server.Tests/MessagingSchemaIntegrationTests.cs` | FIXED — flaky account-cleanup race in `ExistingAccountsAndConversations_Unchanged_AfterMigration` (single self-consistent orphan query). |
| `AgentReport/M5_T6_FINAL_SECURITY_REPORT.md` | NEW — this report. |

No production source files were changed — the S4/O5 implementation passed verification as-is.

---

## 9. Commit Hashes

| Commit | File |
|---|---|
| `b200a19` | `Tests/IntegrationTests/Chat.Server.Tests/GroupSecurityVerificationTests.cs` |
| `3b44851` | `Tests/IntegrationTests/Chat.Server.Tests/MessagingSchemaIntegrationTests.cs` |
| *(this commit)* | `AgentReport/M5_T6_FINAL_SECURITY_REPORT.md` |

---

## 10. Remaining Risks

1. **Test-hang history (resolved but noteworthy):** two of the new tests initially deadlocked in TEST code (not production code): `O5_MultipleGroups` and `O5_ConcurrentRemoveVsSend` nested `LeaveGroupAsync`/`RemoveMemberAsync` (which acquire the per-group gate themselves) inside an explicit `WithRevocationGateAsync` — a non-reentrant semaphore deadlock. Fixed by calling the repository methods directly (the production shape). `O5_CancellationDuringGateWait` initially never cancelled its token; fixed with a pre-cancelled token for deterministic behaviour. These were test-authoring errors; the production coordinator was correct.
2. **42 legacy messages with `conversation_id IS NULL`** exist in `securechat_test`. Verified intentional: they are pre-migration global-chat rows preserved by the schema and explicitly covered by `LegacyMessages_Preserved_WithNullConversationId`. Not a hygiene violation; no action taken.
3. **DB hygiene checks all clean:** 0 orphan memberships, 0 active invitations on deleted groups, 0 cancelled invitations with reviewer fields, 0 admin-cap violations, 0 duplicate active memberships, 0 leftover M5-T6 functions/triggers.
4. **NuGet connectivity warnings (NU1900)** during build — environment-only (offline index check), no impact on build output.
5. **Gate memory growth:** per-group semaphores are never removed (documented design trade-off in `GroupDeliveryCoordinator`); negligible per group, bounded by distinct groups served per process.
6. **Pre-existing unstaged changes** in `AgentReport/M4_T5_FINAL_VERIFICATION_REPORT.md` and `AgentReport/M4_T6_REPORT.md` were left untouched and unstaged, per instructions.

**Status:** M5-T6 Final Security Verification COMPLETE. Per instructions: M5 Final Verification NOT started, M5 NOT frozen — stopping and waiting for review.
