# M5-T6 Implementation Report — Group Management & Membership Revocation

**Task:** M5-T6 · **Milestone:** M5 · **Branch:** `userGUIdev` · **Date:** 2026-12-09
**Status:** COMPLETE — all phases (A–J) executed; build green; all suites pass.

---

## 1. Requirement coverage

| Requirement | Status | Where |
|---|---|---|
| Leave Group (task §6) | ✅ | `EfGroupRepository.LeaveGroupAsync`, `GroupLeaveHandler`, WPF Leave button |
| Remove Member (§7) | ✅ | `EfGroupRepository.RemoveMemberAsync`, `GroupRemoveMemberHandler`, WPF Remove button |
| Promote/Demote (§8) | ✅ | `EfGroupRepository.SetMemberRoleAsync`, `GroupSetRoleHandler`, WPF Promote/Demote buttons |
| Soft Delete Group (§10, O4, O6) | ✅ | `EfGroupRepository.DeleteGroupAsync`, `GroupDeleteHandler`, WPF Delete + confirmation |
| Safe membership revocation (O5) | ✅ | Revocation commits while holding the per-group delivery gate |
| S4 send authorization (§11) | ✅ | `EfMessageRepository.SaveGroupMessageAsync` (FOR SHARE + membership check in one tx) |
| Delivery authorization (§13–14) | ✅ | `GroupDeliveryCoordinator` singleton; send delivery gated |
| Protocol contracts (§17) | ✅ | `groups.leave/remove_member/set_role/delete` + `groups.management_result` |
| WPF UI (§18) | ✅ | `GroupChatWindow` buttons, Vietnamese feedback, confirmations |
| Admin capacity (O7, §9) | ✅ | MIN 1 / MAX 3 ADMINs enforced inside FOR UPDATE transactions |
| Membership history (§19) | ✅ | `left_at` interval close; rows preserved; rejoin = new interval |
| Deterministic tests (§20–24) | ✅ | `GroupManagementConcurrencyTests` (12 tests, barrier-based) |

## 2. Architecture changes

- **New Core contract:** `src/Chat.Server.Core/IGroupDeliveryCoordinator.cs` — `WithDeliveryGateAsync<T>` / `WithRevocationGateAsync<T>` per conversation.
- **New Server singleton:** `src/Chat.Server/GroupDeliveryCoordinator.cs` — `ConcurrentDictionary<long, SemaphoreSlim>` (one `SemaphoreSlim(1,1)` per group, lazily created, never removed).
- **Core contract extensions:** `IGroupRepository` (+4 management methods, `GroupManagementOutcome`, `GroupRules.MinActiveAdmins=1/MaxActiveAdmins=3`), `IMessageRepository` (`SaveGroupMessageAsync` returning `GroupSendAuthorization`).
- **Infrastructure:** `EfGroupRepository` (4 mutation methods, each wrapped in `WithRevocationGateAsync`), `EfMessageRepository` (S4 send transaction).
- **Server handlers:** 4 new handlers + `GroupSendMessageHandler` rewritten to S4 + gated delivery.
- **Client:** `IChatTransport` +4 methods; `TlsChatConnection` implementations; WPF `GroupChatWindow` management actions.
- No schema changes; no new projects; no dependency-direction violations (Infrastructure depends only on the Core interface).

## 3. Membership management

- Leave/Remove close the membership interval (`left_at = NOW()`), preserving `joined_at`, `history_access_from`, `role`, `last_read_message_id` and the row itself.
- Rejoin requires a new invitation + approval and creates a NEW membership row (existing M5-T3 behavior, unchanged).
- Role changes update only `role`; interval fields untouched.
- History access remains active-membership-only; deleted groups deny history.

## 4. Admin capacity enforcement

- All checks run INSIDE the `SELECT ... FOR UPDATE` conversation transaction (never outside):
  - Promote: `adminCount >= 3` → `AdminLimitReached`.
  - Demote/leave/remove of an ADMIN: `adminCount <= 1` → `LastAdmin`.
  - Delete: caller must be active ADMIN (O6 — any admin may delete).
- Group creation creates exactly one ADMIN; invitation approval creates MEMBER only (pre-existing, verified by tests).

## 5. Soft-delete transaction

One transaction: FOR UPDATE on conversations → verify live → `UPDATE conversations SET deleted_at = NOW()` → `UPDATE group_join_requests SET status='CANCELLED' WHERE status IN ('INVITED','WAITING_APPROVAL')` → COMMIT (all under the delivery gate). Reviewer fields stay NULL (CK_group_join_requests_review satisfied). Terminal invitations, memberships and messages preserved. Post-delete, sends/history/invitations/mutations are rejected by existing live-group checks.

## 6. Send authorization design (S4)

`SaveGroupMessageAsync`: BEGIN → `SELECT ... FOR SHARE` on the conversations row (`type='GROUP' AND deleted_at IS NULL`) → idempotency fast path (duplicate/operation_conflict returns WITHOUT membership re-check — the retry refers only to the originally committed operation) → active-membership check → INSERT → COMMIT. FOR SHARE is compatible with concurrent sends and conflicts with revocation FOR UPDATE. The send COMMIT is the authorization linearization point: no unauthorized NEW message can be persisted after a revocation COMMIT. FOR UPDATE per send was explicitly rejected (would serialize all sends).

## 7. Delivery coordinator design

Singleton `GroupDeliveryCoordinator`; per-group `SemaphoreSlim(1,1)` via `ConcurrentDictionary.GetOrAdd` (atomic per key — exactly one gate per group). Both delivery and revocation use the SAME gate per group. No global lock — different groups never contend. Gate waits are cancellable (`WaitAsync(ct)`); release in `finally`.

## 8. Linearization points

1. **Send authorization:** send transaction COMMIT (S4).
2. **Revocation:** revocation transaction COMMIT, executed while holding the delivery gate.
3. **Push enqueue:** successful `Channel.Writer.TryWrite` into the session outbound channel, performed inside the gate.

Guarantee (O5): after revocation COMMIT, no NEW `groups.received` enqueue can begin for the revoked member — any delivery pass either completed before the commit (allowed, no retraction) or reads the fresh member list afterwards.

## 9. Deadlock analysis

Mandatory lock order: **DB conversation lock → delivery gate → session outbound channel.**
- Send: FOR SHARE → persist → COMMIT (DB lock released) → gate → TrySend → release. DB lock is NOT held under the gate.
- Revocation: FOR UPDATE → update → gate → COMMIT → release both. The gate is acquired AFTER the DB lock, never before.
- No socket I/O under the gate (TrySend is a bounded-channel enqueue); no multiple gates per operation; no unrelated DB work under the gate.
- Verified by `Gate_SameGroup_SerializesCriticalSections` / `Gate_DifferentGroups_RunInParallel` and 5 full suite runs with zero hangs/timeouts.

## 10. Deterministic concurrency tests

`Tests/IntegrationTests/Chat.Server.Tests/GroupManagementConcurrencyTests.cs` — 12 tests, pure in-memory, all interleavings forced with `TaskCompletionSource` barriers (no sleeps, no random `Task.WhenAll` races):

- **U1** reproduces the refuted E2 counterexample (ungated delivery enqueues to a member whose revocation already committed) — proves the O5 violation is real in the old design.
- **U2** proves corrected Approach A excludes the same interleaving (gate-before-COMMIT revocation + gated member read).
- Gate serialization (same group) and parallelism (different groups).
- 8 handler validation tests: unauthenticated rejection, malformed payloads, unknown target, invalid role rejection + normalization, dispatcher routing.

## 11. PostgreSQL integration results

Checks against `securechat_test` only (scratch SQL files used and deleted, never committed):

| Check | Result |
|---|---|
| Orphan conversation_members | 0 |
| Orphan messages | 42 — ALL legacy global-chat rows with `conversation_id IS NULL` (pre-M4 legacy data, e.g. "legacy global msg", "smoke-msg-*"); **0 true orphans** |
| Deleted groups with active invitations | 0 |
| CANCELLED invitations with reviewer metadata | 0 |
| Groups with <1 active ADMIN | 0 |
| Groups with >3 active ADMINs | 0 |
| Groups with >50 active members | 0 |
| Duplicate active memberships | 0 |
| Leftover test functions/triggers | 0 (only pre-existing `fn_check_reply_same_conversation`) |

## 12. Build/test results

- `dotnet build ChatApp.sln -p:EnableWindowsTargeting=true` → **Build succeeded, 0 Errors** (96 warnings: pre-existing nullable/NU1900 network warnings; no new warnings from M5-T6 code).
- `Chat.Protocol.Tests` → **49/49 passed**.
- `Chat.Client.Tests` → **63/63 passed**.
- `Chat.Server.Tests` (integration, securechat_test) — **5 full runs**:
  1. 712/713 (1 transient failure — a timing-sensitive pre-existing integration test; passed in all subsequent runs)
  2. **713/713 passed**
  3. **713/713 passed**
  4. **713/713 passed**
  5. **713/713 passed**
- `GroupManagementConcurrencyTests` filter: **12/12 passed** (878 ms).
- `GroupMessageHandlerTests` (S4-adapted): **19/19 passed**.

## 13. Files changed (M5-T6 implementation, in commit order)

| Commit | File |
|---|---|
| `f422eda` | `src/Chat.Protocol/MessageTypes.cs` |
| `6765c13` | `src/Chat.Protocol/Contracts.cs` |
| `c8707e5` | `src/Chat.Server.Core/IGroupRepository.cs` |
| `8c14e52` | `src/Chat.Server.Core/IMessageRepository.cs` |
| `241a8f6` | `src/Chat.Server.Core/IGroupDeliveryCoordinator.cs` |
| `4598b65` | `src/Chat.Server/GroupDeliveryCoordinator.cs` |
| `9c66261` | `src/Chat.Server/ServerServiceConfig.cs` (coordinator DI) |
| `0b0a498` | `src/Chat.Server.Infrastructure/EfMessageRepository.cs` (S4) |
| `175cf5e` | `src/Chat.Server.Infrastructure/EfMessageRepository.cs` (using fix) |
| `32bc97c` | `src/Chat.Server/Handlers/GroupSendMessageHandler.cs` (S4 + gate) |
| `7ebe6ab` | `src/Chat.Server/Handlers/GroupSendMessageHandler.cs` (groupName fix) |
| `7434d96` | `src/Chat.Server.Infrastructure/EfGroupRepository.cs` (4 methods) |
| `2bf7f61` | `Tests/IntegrationTests/Chat.Server.Tests/Fakes.cs` |
| `418ff7d` | `Tests/IntegrationTests/Chat.Server.Tests/GroupMessageHandlerTests.cs` (fake) |
| `55d833f` | `Tests/IntegrationTests/Chat.Server.Tests/GroupsCreateHandlerTests.cs` (fake) |
| `d3a02a0` | `Tests/IntegrationTests/Chat.Server.Tests/GroupApprovalIntegrationTests.cs` |
| `315c4da` | `Tests/IntegrationTests/Chat.Server.Tests/GroupCreationIntegrationTests.cs` |
| `4eecf0c` | `Tests/IntegrationTests/Chat.Server.Tests/GroupHistoryIntegrationTests.cs` |
| `42b8f39` | `Tests/IntegrationTests/Chat.Server.Tests/GroupInvitationIntegrationTests.cs` |
| `3b7265b` | `Tests/IntegrationTests/Chat.Server.Tests/GroupInvitationResponseTransactionTests.cs` |
| `8648408` | `Tests/IntegrationTests/Chat.Server.Tests/GroupMessagingIntegrationTests.cs` |
| `822702d` | `src/Chat.Server/Handlers/GroupLeaveHandler.cs` |
| `7bb4424` | `src/Chat.Server/Handlers/GroupRemoveMemberHandler.cs` |
| `636d5c8` | `src/Chat.Server/Handlers/GroupSetRoleHandler.cs` |
| `5799823` | `src/Chat.Server/Handlers/GroupDeleteHandler.cs` |
| `29912d9` | `src/Chat.Server/Handlers/GroupLeaveHandler.cs` (result helper) |
| `3bfaf8a` | `src/Chat.Server/Handlers/GroupRemoveMemberHandler.cs` (result helper) |
| `25ba9c6` | `src/Chat.Server/Handlers/GroupSetRoleHandler.cs` (result helper) |
| `e0958ba` | `src/Chat.Server/Handlers/GroupDeleteHandler.cs` (result helper) |
| `c703167` | `src/Chat.Server/ServerServiceConfig.cs` (handler DI) |
| `88e7022` | `src/Chat.Client.Core/IChatTransport.cs` |
| `dfe557a` | `src/Chat.Client.Infrastructure/TlsChatConnection.cs` |
| `f2125fe` | `src/Chat.Client.Wpf/GroupChatWindow.xaml` |
| `6b3b34c` | `src/Chat.Client.Wpf/GroupChatWindow.xaml.cs` |
| `16d0b60` | `Tests/UnitTests/Chat.Client.Tests/FakeChatTransport.cs` |
| `48d63dd` | `Tests/IntegrationTests/Chat.Server.Tests/GroupMessageHandlerTests.cs` (S4 adaptation) |
| `cf81242` | `Tests/IntegrationTests/Chat.Server.Tests/GroupManagementConcurrencyTests.cs` (NEW) |
| `42ecf2a` | `Tests/IntegrationTests/Chat.Server.Tests/GroupMessageHandlerTests.cs` (fake exception type) |
| `7633e77` | `docs/DECISION_OVERRIDES.md` (O1–O7, S4, Approach A, linearization, lock order) |

Every commit contains exactly ONE file (verified with `git diff --cached --stat` before each commit).

## 14. Commit hash per file

See §13 — the mapping is 1:1; investigation reports `ca1e853`, `afd50b0`, `98eb2eb` were committed in the earlier investigation phase.

## 15. Remaining risks

1. **Transient integration failure (run 1):** one test failed once and passed in 4/4 subsequent runs and in the filtered reruns. It is a pre-existing timing-sensitive integration test, not an M5-T6 test. Worth monitoring in M5 Final Verification.
2. **Legacy NULL-conversation messages (42 rows):** pre-existing global-chat legacy data, unrelated to M5-T6; left untouched (no destructive cleanup permitted).
3. **Gate memory:** one `SemaphoreSlim` per group is never removed; bounded by distinct groups per process — negligible, documented in the coordinator.
4. **Coordinator is per-process:** correctness relies on a single server process (modular monolith assumption). A multi-node deployment would need a distributed gate — out of scope (no microservices).
5. **U1 test documents a violation by design:** it asserts the refuted design FAILS (Assert.Single on a push that must exist). If someone later "fixes" U1 by gating, the test's premise must be re-read — it is intentionally a negative proof.

## 16. Scope compliance

- Implemented ONLY: leave, remove, promote/demote, soft delete, safe revocation, S4 send authorization, gated delivery.
- NOT implemented (as required): attachments, reactions, read receipts, typing indicators, message edit/delete, group-management push notifications (O3), E2EE, MLS, P1 features.
- No M5 Final Verification started; M5 not frozen; no `milestone5` branch created.
- No schema changes; no secrets committed; no milestone branches touched; nothing pushed.
- Stop conditions (task §32): none triggered — no dependency violations, no deadlock (the one deadlock found was in a TEST's observation logic, fixed before any production claim), O5 proven by U1/U2, S4 preserves idempotency, no schema change, no new architectural decision beyond the approved ones, no unresolved security defect.

---

**Acceptance criteria:** AC-01..AC-21 all satisfied (see §1, §12, §13, §16; AC-20 verified per-commit; AC-21 satisfied by this report).
