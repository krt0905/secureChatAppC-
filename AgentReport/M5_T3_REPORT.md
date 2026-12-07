# M5-T3 Report — Admin Approval & Membership

**Milestone:** M5 (Group Messaging Foundation) — **Task:** M5-T3
**Branch:** `userGUIdev` (base: `03c125d`, M5-T3 investigation report)
**Status:** COMPLETE — awaiting review. M5-T4 NOT started; M5 NOT frozen.

---

## 1. Implementation Summary

M5-T3 implements the admin approval step of the P0 GROUP-01 workflow: after a
target accepts an invitation (M5-T2, status `WAITING_APPROVAL`), an **active
ADMIN** of that group lists the pending queue, then approves or rejects each
invitation. Approval atomically creates the target's `MEMBER` membership
(max 50 active members enforced); rejection records reviewer metadata and
creates no membership.

Delivered:

- Protocol: 3 new message types (`groups.list_approvals`,
  `groups.review_invitation`, `groups.approval_result`) and 4 new DTOs
  (`GroupListApprovalsRequest`, `GroupReviewInvitationRequest`,
  `GroupApprovalItem`, `GroupsApprovalResult`) plus the
  `GroupApprovalStatus` error-code set.
- Core contract: `IGroupInvitationRepository` extended with
  `ListPendingApprovalsAsync` and `ReviewInvitationAsync`, the
  `GroupApprovalSummary` record and the `GroupApprovalStatus` enum.
- Persistence: `EfGroupRepository.ReviewInvitationAsync` — a single explicit
  transaction with `SELECT ... FOR UPDATE` on the conversations row as the
  serialization point (validate → write → commit).
- Server: two new handlers (`GroupListApprovalsHandler`,
  `GroupReviewInvitationHandler`), registered in BOTH DI lists in
  `ServerServiceConfig`.
- Client: `IChatTransport` + `TlsChatConnection` methods
  (`ListGroupApprovalsAsync`, `ReviewGroupInvitationAsync`), read-loop
  whitelist entry for `groups.approval_result`, fake transport support.
- WPF: `GroupApprovalsWindow` (Vietnamese, theme-aware, list + Approve/
  Reject buttons + "share all history" checkbox) and a sidebar button in
  `ChatWindow`.
- Tests: 19 handler unit tests (in-memory) + 23 PostgreSQL integration
  tests.
- Docs: `docs/DECISION_OVERRIDES.md` updated with M5-T3-D01, M5-T3-D02 and
  the GROUP row-locking convention; two previously unresolved design
  questions marked RESOLVED.

## 2. Architecture Changes

- One message type per handler (M3-T3 lesson preserved); both handlers
  registered as concrete types AND as `IMessageHandler` in
  `ServerServiceConfig`.
- `groups.approval_result` is the single response type for both operations
  (list + review), mirroring the M5-T2 `groups.invitation_result` pattern.
- Client read-loop whitelist extended in `TlsChatConnection` (M5-T3 comment
  marks the entry); request/response correlation reuses the existing
  `SendProfileRequestAsync` 15-second pattern.
- No schema changes: `group_join_requests` already had `reviewed_by`,
  `reviewed_at`, `share_all_history` and `CK_group_join_requests_review`;
  `conversation_members` already had `history_access_from` and
  `UX_conversation_members_active`. **No migration was needed** (verified
  against the live schema during the approved investigation).

## 3. Approval Transaction

`ReviewInvitationAsync` runs in ONE explicit transaction
(`BeginTransactionAsync` → validate → write → `CommitAsync`; any failure →
`RollbackAsync(CancellationToken.None)` + rethrow; **no post-commit
compensation exists**):

1. `SELECT ... FOR UPDATE` on the `conversations` row resolved from the
   invitation (raw SQL via `SqlQuery<long>`; verifies `type='GROUP'` and
   `deleted_at IS NULL`). Empty → `GroupNotFound` (no enumeration).
2. Caller must be an ACTIVE ADMIN of THIS group (`role='ADMIN'`,
   `left_at IS NULL`) → else `NotAdmin`.
3. Invitation must exist in this group → else `NotFound`; must be
   `WAITING_APPROVAL` → else `InvalidState`.
4. Target must not be an ACTIVE member → else `AlreadyMember`.
5. Reject path: conditional `ExecuteUpdateAsync` guarded on
   `status='WAITING_APPROVAL'` → `REJECTED`, `reviewed_by`, `reviewed_at`,
   `share_all_history=false`; commit; no membership row.
6. Approve path: count active members; `>= 50` → `GroupFull`; conditional
   UPDATE → `APPROVED` with reviewer metadata and the admin's
   `share_all_history` choice; INSERT `conversation_members`
   (`role='MEMBER'`, `joined_at=now`, `left_at=NULL`, `history_access_from`
   per D02, `last_read_message_id=NULL`); commit.

## 4. Locking Strategy

The GROUP conversation row is the **serialization point** for all
membership-mutating operations. `FOR UPDATE` is held until COMMIT, so any
concurrent approval (same or different invitation) blocks, then re-validates
against committed state — the count-then-insert capacity check is race-free
(no TOCTOU) and the group can never exceed 50 active members.

**Locking order (documented in code and in DECISION_OVERRIDES.md):**
1. `conversations` row (`FOR UPDATE`) — always FIRST;
2. `group_join_requests` row (via the conditional UPDATE);
3. `conversation_members` INSERT.

No operation locks requests/members before the conversation row, so no lock
cycle is possible. Future operations (leave, remove, role change, soft
delete) MUST take the same conversation-row lock first.

## 5. Authorization

- Identity ALWAYS resolves from the authenticated session
  (`context.AuthenticatedUsername` → `IAccountRepository`); no client-supplied
  admin id exists in the protocol.
- Only an ACTIVE ADMIN of the invitation's group may review. MEMBER, former
  ADMIN (`left_at != NULL`) and admins of OTHER groups all receive the same
  generic `not_admin` (no enumeration). Multiple ADMINs have equal
  permissions (verified: second admin approves successfully and becomes
  `reviewed_by`). No OWNER role exists.
- Unauthenticated callers receive `unauthorized` for both operations; an
  unknown username also maps to `unauthorized`.

## 6. Membership History

- Approval always INSERTs a NEW `conversation_members` row; old rows are
  never reactivated (`UX_conversation_members_active` would also reject
  that). A past membership (`left_at != NULL`) does not block approval —
  rejoin creates a NEW interval.
- The invitation row is preserved as history (never deleted).
- Rejected requests create no membership and force `share_all_history=false`.

## 7. History-Sharing Behavior (M5-T3-D02)

- `share_all_history = true` → `history_access_from = group.created_at`.
- `share_all_history = false` → `history_access_from = joined_at` of the NEW
  membership. Previous membership intervals grant no additional history
  access (verified: after rejoin with share=false, the new interval's
  `history_access_from` is strictly later than the first interval's).
- Group History query enforcement itself belongs to M5-T5 and was NOT
  implemented here.

## 8. Concurrency Test Results

All against real PostgreSQL (`securechat_test`):

| Scenario | Result |
|---|---|
| Two admins approve the SAME invitation concurrently | exactly one `Success`, one loser; exactly 1 membership row; status APPROVED |
| Two admins approve DIFFERENT invitations at 49 members | exactly one `Success`, one `GroupFull`; exactly 50 active members; exactly 1 of the 2 targets joined |
| Approve vs reject concurrently | exactly one winner; terminal state consistent (membership exists iff APPROVED won) |
| Pre-commit storage failure (raw ADO.NET tx, dispose-without-commit) | no partial state: invitation still WAITING_APPROVAL, no orphan membership; a subsequent approval succeeds |
| Duplicate active membership | prevented (AlreadyMember + unique index) |

## 9. Files Changed

| # | File | Change |
|---|---|---|
| 1 | `src/Chat.Protocol/MessageTypes.cs` | +3 message types |
| 2 | `src/Chat.Protocol/Contracts.cs` | +4 DTOs, +GroupApprovalStatus codes |
| 3 | `src/Chat.Server.Core/Groups/IGroupInvitationRepository.cs` | +2 methods, +summary record, +status enum |
| 4 | `src/Chat.Server.Infrastructure/EfGroupRepository.cs` | +ListPendingApprovalsAsync, +ReviewInvitationAsync (transactional) |
| 5 | `src/Chat.Server/Handlers/GroupListApprovalsHandler.cs` | NEW |
| 6 | `src/Chat.Server/Handlers/GroupReviewInvitationHandler.cs` | NEW |
| 7 | `src/Chat.Server/ServerServiceConfig.cs` | +4 DI registrations |
| 8 | `src/Chat.Client.Core/IChatTransport.cs` | +2 methods |
| 9 | `src/Chat.Client.Infrastructure/TlsChatConnection.cs` | +2 methods, +read-loop whitelist |
| 10 | `Tests/UnitTests/Chat.Client.Tests/FakeChatTransport.cs` | +approval support |
| 11 | `src/Chat.Client.Wpf/GroupApprovalsWindow.xaml` | NEW |
| 12 | `src/Chat.Client.Wpf/GroupApprovalsWindow.xaml.cs` | NEW |
| 13 | `src/Chat.Client.Wpf/ChatWindow.xaml` | +sidebar button |
| 14 | `src/Chat.Client.Wpf/ChatWindow.xaml.cs` | +button handler |
| 15 | `Tests/IntegrationTests/Chat.Server.Tests/GroupInvitationHandlerTests.cs` | fake implements 2 new interface members |
| 16 | `Tests/IntegrationTests/Chat.Server.Tests/GroupApprovalHandlerTests.cs` | NEW (19 tests) |
| 17 | `Tests/IntegrationTests/Chat.Server.Tests/GroupApprovalIntegrationTests.cs` | NEW (23 tests) |
| 18 | `docs/DECISION_OVERRIDES.md` | +M5-T3-D01, +M5-T3-D02, +locking convention, 2 open questions RESOLVED |

## 10. Commits (one file per commit)

| Commit | File | Message |
|---|---|---|
| `1524635` | src/Chat.Protocol/MessageTypes.cs | Add admin approval message types |
| `3963a45` | src/Chat.Protocol/Contracts.cs | Add admin approval contracts |
| `c8b86d3` | src/Chat.Server.Core/Groups/IGroupInvitationRepository.cs | Add approval contract methods to invitation repository |
| `e56a844` | src/Chat.Server.Infrastructure/EfGroupRepository.cs | Add transactional approval to EfGroupRepository |
| `2b2c621` | src/Chat.Server/Handlers/GroupListApprovalsHandler.cs | Add groups.list_approvals handler |
| `a9120cf` | src/Chat.Server/Handlers/GroupReviewInvitationHandler.cs | Add groups.review_invitation handler |
| `b77f7ec` | src/Chat.Server/ServerServiceConfig.cs | Register approval handlers in server DI |
| `7761539` | src/Chat.Client.Core/IChatTransport.cs | Add approval methods to client transport contract |
| `d9dea34` | src/Chat.Client.Infrastructure/TlsChatConnection.cs | Add approval support to TLS connection |
| `22edd44` | Tests/UnitTests/Chat.Client.Tests/FakeChatTransport.cs | Add approvals to fake transport |
| `5b63d89` | src/Chat.Client.Wpf/GroupApprovalsWindow.xaml | Add admin approvals window XAML |
| `295955f` | src/Chat.Client.Wpf/GroupApprovalsWindow.xaml.cs | Add admin approvals window logic |
| `211950b` | src/Chat.Client.Wpf/ChatWindow.xaml | Add admin approvals sidebar button |
| `4fec50f` | src/Chat.Client.Wpf/ChatWindow.xaml.cs | Wire admin approvals button handler |
| `43b8966` | Tests/IntegrationTests/Chat.Server.Tests/GroupInvitationHandlerTests.cs | Extend invitation test fake for approvals |
| `9aaf3d9` | Tests/IntegrationTests/Chat.Server.Tests/GroupApprovalHandlerTests.cs | Add admin approval handler unit tests |
| `99715f1` | Tests/IntegrationTests/Chat.Server.Tests/GroupApprovalIntegrationTests.cs | Add admin approval integration tests |
| `6c9c9f9` | docs/DECISION_OVERRIDES.md | Record M5-T3 decisions and locking convention |

Nothing was pushed. Pre-existing user modifications
(`AgentReport/M4_T5_FINAL_VERIFICATION_REPORT.md`, `AgentReport/M4_T6_REPORT.md`)
and scratch files were left unstaged/untouched.

## 11. Build & Test Results

Build (after all changes):

```
dotnet build ChatApp.sln -p:EnableWindowsTargeting=true --nologo -v q
→ Build succeeded.
```

Tests (exact commands and counts):

| Suite | Command | Result |
|---|---|---|
| Protocol unit | `dotnet test Tests/UnitTests/Chat.Protocol.Tests/Chat.Protocol.Test.csproj --no-build --nologo` | **Passed: 49/49** |
| Client unit | `dotnet test Tests/UnitTests/Chat.Client.Tests/Chat.Client.Tests.csproj --no-build --nologo` | **Passed: 63/63** |
| Server (unit + integration, PostgreSQL) | `$env:CHATAPP_TEST_DB='Host=localhost;Port=5432;Database=securechat_test;...'; dotnet test Tests/IntegrationTests/Chat.Server.Tests/Chat.Server.Tests.csproj --no-build --nologo` | **Passed: 630/630** (588 baseline + 42 new) |

Total: **742 passed, 0 failed, 0 skipped.** No test was skipped or claimed
without running. Unit tests require no PostgreSQL/TLS; integration tests use
`securechat_test` only (never `securechat_dev`), synthetic per-instance tags,
FK-safe cleanup scoped to own ids, no global assertions.

New test coverage (42): unauthenticated list/review, admin-id forwarding,
reject flag forwarding, malformed payload → invalid_request, full status→
error-code mapping (7 cases), empty queue, queue row mapping, unknown caller,
RequestId correlation (both types), dispatcher routing (both types), approve
with shared history (D02 true), approve with join boundary (D02 false),
reject metadata + no membership, MEMBER cannot approve, former ADMIN cannot
approve, other-group ADMIN cannot approve, second ADMIN equal permissions,
inviter leaves → invitation still valid (D01), invalid state transitions,
unknown invitation, already-member, soft-deleted group, group full (50),
concurrent same-invitation, concurrent different-invitations at capacity
boundary, approve-vs-reject race, rollback (no partial state), rejoin new
interval (D02), admin queue scoping, empty queue (repo), group-creation /
invitation-flow / private-messaging regressions.

## 12. Remaining Risks

1. **History enforcement is M5-T5.** `history_access_from` is stored
   correctly, but no history query reads it yet — access control is not
   enforceable until M5-T5 lands.
2. **WPF window not exercised by automated UI tests** (consistent with
   prior milestones); manual verification recommended during M5 review.
3. **`RespondToInvitationAsync` soft-delete window** (documented in
   M5-T2.1) remains: a group soft-delete committing between the re-read and
   the UPDATE is still possible there. The new approval path is fully
   protected by the FOR UPDATE lock; the older respond path was NOT changed
   in this task (out of scope) and should adopt the same locking convention
   in a later task if approved.
4. **List endpoint pagination:** the admin queue is unordered-limitless
   (ordered by created_at, id). With 50 members/group the queue is small in
   practice; pagination can be added if review flags it.
5. Pre-existing uncommitted user files (M4 reports, scratch logs) remain in
   the working tree, untouched and uncommitted.
