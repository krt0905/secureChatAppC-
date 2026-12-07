# M5-T3 Final Verification Report — Group Invitation & Admin Approval E2E

**Milestone:** M5 — **Task:** M5-T3 Final Verification
**Branch:** `userGUIdev` (base: `65f0ce1`, M5-T3 report)
**Status:** COMPLETE — awaiting review. M5-T4 NOT started; M5 NOT frozen.

---

## 1. Locking Consistency Findings

### Inspection scope
- `EfGroupRepository.RespondToInvitationAsync` (M5-T2.1 transactional respond)
- `EfGroupRepository.ReviewInvitationAsync` (M5-T3 transactional approval)
- The M5-T3 GROUP row-locking convention (`docs/DECISION_OVERRIDES.md`):
  conversations row `FOR UPDATE` FIRST → `group_join_requests` UPDATE →
  `conversation_members` INSERT.
- Existing PostgreSQL concurrency tests
  (`GroupInvitationResponseTransactionTests`, `GroupApprovalIntegrationTests`).

### Analysis (PostgreSQL READ COMMITTED semantics)

**Race 1 — respond(accept) vs review(approve), same invitation: SAFE even
without the lock.** The review's `FOR UPDATE` + conditional UPDATE guarded on
`status='WAITING_APPROVAL'` and the respond's conditional UPDATE guarded on
`status='INVITED'` (with EvalPlanQual re-evaluation after blocking) make a
corrupt outcome impossible: no interleaving exists where both succeed badly,
an APPROVED invitation is flipped back, or a membership exists for a
non-APPROVED invitation. One benign anomaly existed: the admin could read a
stale INVITED state and report a spurious `InvalidState` (zero writes,
practically unreachable through the API because the queue only lists
committed WAITING_APPROVAL rows).

**Race 2 — respond vs respond (accept vs decline): SAFE** — exactly one
conditional UPDATE matches the INVITED guard; already covered by
`Respond_ConcurrentAcceptAndDecline_ExactlyOneWins`.

**Race 3 — respond vs invite (same target/group): SAFE** —
`UX_group_join_requests_active` (partial unique on active invitations) is a
complete boundary; worst case a conservative `DuplicateInvitation`.

**The real gap:** respond's group check (`IsActiveGroupAsync`, an unlocked
`AnyAsync`) and its UPDATE were two separate statements — the documented
M5-T2.1 remaining risk: a group soft-delete committing between them was
undetected. Respond was also the only group-mutating operation outside the
documented lock order.

### Verdict
`RespondToInvitationAsync` SHOULD acquire the conversations `FOR UPDATE`
lock. Not strictly required for state-transition correctness (the
conditional UPDATE already guarantees that), but it (a) closes the
soft-delete window once the future soft-delete follows the convention,
(b) eliminates the benign stale-read anomaly, (c) puts every group-mutating
operation in one lock order before leave/remove/role-change/soft-delete
land.

### Deadlock analysis
With the change, respond and review both take `conversations FOR UPDATE`
first, then touch `group_join_requests` — identical order, no cycle.
`InviteUserAsync` (lock-free) holds only an implicit FK `FOR KEY SHARE` on
`conversations`, which can wait for a `FOR UPDATE` holder but never causes
one to wait on it — blocking, not deadlock. A single global lock order on
the serialization point makes no cycle constructible among
respond/review/future operations.

## 2. Changes Made

**Smallest safe change** in `RespondToInvitationAsync`
(`src/Chat.Server.Infrastructure/EfGroupRepository.cs`, commit `8a02513`):

- Added the identical `SELECT ... FOR UPDATE` raw-SQL lock on the
  conversations row (resolved from the invitation, verifying
  `type='GROUP' AND deleted_at IS NULL`) at the top of the existing
  transaction — the same serialization point and lock order as
  `ReviewInvitationAsync`.
- The lock query **subsumes** the previous unlocked `IsActiveGroupAsync`
  check (removed from this method; the helper remains for
  `InviteUserAsync`).
- The invitation existence/target check stays BEFORE the lock so `NotFound`
  keeps precedence over `GroupNotFound`.
- The `status='INVITED'` conditional UPDATE, affected-rows check, loser
  re-read, and all status mappings are UNCHANGED — invitation state
  transitions, target-only authorization, and transaction atomicity are
  preserved byte-for-byte in single-threaded behavior.
- Lock acquisition order documented in the method comment and reflected in
  `docs/DECISION_OVERRIDES.md` (convention row already mandates it; no doc
  change needed — the convention text already covers "every
  membership-mutating group operation").

**No schema changes.** No new migrations.

## 3. WPF End-to-End Results (3 real clients, TLS pinning, securechat_test)

Accounts: `m5t3fv_admin` (A, ADMIN), `m5t3fv_bob` (B, invited),
`m5t3fv_carol` (C, second ADMIN). Group: `M5T3 Verify Group`
(conversation `7535`). All UI automation via UIA; all state verified in
PostgreSQL.

| # | Test | Result |
|---|---|---|
| 1 | A creates GROUP via `CreateGroupSidebarButton` → `Tạo nhóm` | PASS — conversation 7535 created |
| 2 | A becomes ADMIN | PASS — `m5t3fv_admin\|ADMIN` in conversation_members |
| 3 | A invites B via invite panel | PASS — "Đã gửi lời mời vào nhóm cho m5t3fv_bob." |
| 4 | Invitation status INVITED | PASS — row 3506 `INVITED` |
| 5 | B opens Group Invitations | PASS — window lists invitation 3506 with group/inviter/time |
| 6 | B accepts (`Đồng ý`) | PASS — list empties, "Bạn không có lời mời vào nhóm nào." |
| 7 | Status WAITING_APPROVAL | PASS — row 3506 `WAITING_APPROVAL`, responded_at set, reviewer NULL |
| 8 | B not yet a member | PASS — only admin in conversation_members |
| 9 | A opens Admin Approvals (`Phê duyệt thành viên`) | PASS — queue shows 3506 with group/invited/inviter/time |
| 10 | A approves B (`Duyệt`) | PASS — queue empties with Vietnamese feedback |
| 11 | Status APPROVED | PASS — row 3506 `APPROVED`, reviewed_by = A, reviewed_at set |
| 12 | B becomes MEMBER | PASS — `m5t3fv_bob\|MEMBER` |
| 13 | history_access_from correct | PASS — share checkbox unchecked → `history_access_from` = B's `joined_at` (NOT group created_at; D02 false-branch) |
| 14 | Duplicate approval rejected | PASS — second WAITING_APPROVAL for B approved → "Người này đã là thành viên của nhóm." (`already_member`); exactly 1 membership |
| 15 | Non-admin cannot approve | PASS — C (no membership) sees empty queue; repo-level `NotAdmin` covered by automated tests (MEMBER/former ADMIN/other-group ADMIN) |
| 16 | Multiple ADMINs supported | PASS — C seeded as second ADMIN; C sees the queue and successfully rejected invitation 3508 (reviewed_by = C) |
| 17 | Rejected invitation creates no member | PASS — 3508 `REJECTED` by C; `m5t3fv_dave` has NO membership row |
| 18 | Dark/Light theme | PASS — toggle alternates `🌙 Chế độ tối` ↔ `☀️ Chế độ sáng`; approvals dialog renders theme-aware in both (screenshots captured) |
| 19 | Private messaging unaffected | PASS — A searched B, opened private chat, sent message; message 8492 persisted in PostgreSQL |
| 20 | TLS validation preserved | PASS — correct pin: all 3 clients connected and operated; WRONG pin: login fails closed with "Không xác thực được chứng chỉ TLS của server." |

## 4. PostgreSQL Verification

All E2E state verified read-only against `securechat_test` (psql, SQL files
in `M5T3FinalVerification/`):

- `conversations`: 7535 GROUP, not deleted.
- `conversation_members`: exactly 3 rows (ADMIN/MEMBER/ADMIN), no
  duplicates, `left_at` NULL, `history_access_from` per D02.
- `group_join_requests`: 3506 APPROVED (reviewer A), 3507 WAITING_APPROVAL
  (untouched after already-member rejection), 3508 REJECTED (reviewer C);
  reviewer metadata exactly per `CK_group_join_requests_review`.
- `messages`: private message 8492 persisted.

`securechat_dev` was NOT touched (server processes from earlier terminals
exited with code 1 and never started against dev; all verification used
`CHATAPP_TEST_DB`/`CHATAPP_DB=securechat_test`).

## 5. Security Verification

| Check | Result | Evidence |
|---|---|---|
| Unauthenticated operations rejected | PASS | `ListApprovals_Unauthenticated_Rejects`, `Review_Unauthenticated_Rejects` (+ all M5-T2 auth tests) |
| Non-member cannot invite | PASS | `InviteUserAsync` BR-02/BR-03 (`NotMember`); covered by M5-T2 suite |
| Only target may Accept/Decline | PASS | `Respond_WrongTarget_Rejected_NoStateChange` + guard `target_user_id = caller` |
| Only active ADMIN may Approve/Reject | PASS | `Approve_MemberCannotApprove`, `Approve_FormerAdminCannotApprove`, `Approve_OtherGroupAdminCannotApprove`, `Approve_SecondAdminHasEqualPermissions` |
| No unauthorized membership creation | PASS | membership INSERT only inside the approval transaction after all checks; reject path writes none (E2E test 17) |
| No duplicate active memberships | PASS | `UX_conversation_members_active` + AlreadyMember check; E2E test 14 (exactly 1 membership) |
| Maximum 50 active members | PASS | `Approve_GroupFull_Rejected`, `Approve_ConcurrentDifferentInvitations_AtCapacityBoundary` (exactly 50) |
| RequestId correlation | PASS | `Review_Response_PreservesEnvelopeRequestId`, `ListApprovals_Response_PreservesEnvelopeRequestId` |

## 6. Build & Test Results

Build (after the locking change):

```
dotnet build ChatApp.sln -p:EnableWindowsTargeting=true --nologo -v q
→ Build succeeded. (NU1900 nuget-index warnings only — offline nuget
  vulnerability feed, not a build failure.)
```

| Suite | Command | Result |
|---|---|---|
| Protocol unit | `dotnet test Tests/UnitTests/Chat.Protocol.Tests/Chat.Protocol.Test.csproj --no-build --nologo` | **49/49 passed** |
| Client unit | `dotnet test Tests/UnitTests/Chat.Client.Tests/Chat.Client.Tests.csproj --no-build --nologo` | **63/63 passed** |
| Server (unit + integration) | `$env:CHATAPP_TEST_DB='Host=localhost;Port=5432;Database=securechat_test;...'; dotnet test Tests/IntegrationTests/Chat.Server.Tests/Chat.Server.Tests.csproj --no-build --nologo` | **636/636 passed** |

Total: **748 passed, 0 failed, 0 skipped** (742 baseline + 6 new locking
regression tests). Focused re-runs during development: approval integration
29/29, invitation transaction + invitation suites 34/34, handler unit tests
48/48.

**New regression tests (6, in `GroupApprovalIntegrationTests.cs`, commit
`0b5ede`):** respond-accept vs approve concurrent (membership IFF APPROVED,
reviewer metadata IFF review won), respond-accept vs reject concurrent
(never any membership), respond vs invite concurrent (at most one active
invitation, `DuplicateInvitation`), review vs invite concurrent (at most one
active invitation + exactly one membership), three-way
respond+approve+reject (single consistent terminal outcome), respond on
soft-deleted group still `GroupNotFound` with the lock.

## 7. Files Changed

| # | File | Change |
|---|---|---|
| 1 | `src/Chat.Server.Infrastructure/EfGroupRepository.cs` | `RespondToInvitationAsync` takes the conversations FOR UPDATE lock first (subsumes the unlocked group check); locking-order comment |
| 2 | `Tests/IntegrationTests/Chat.Server.Tests/GroupApprovalIntegrationTests.cs` | +6 cross-operation locking regression tests |
| 3 | `AgentReport/M5_T3_FINAL_VERIFICATION_REPORT.md` | this report |

(`M5T3FinalVerification/` — UIA scripts, SQL probes, screenshots — is
untracked scratch and was NOT committed, consistent with prior milestones.)

## 8. Commits (one file per commit)

| Commit | File | Message |
|---|---|---|
| `8a02513` | src/Chat.Server.Infrastructure/EfGroupRepository.cs | Lock group row in RespondToInvitationAsync |
| `0b5fede` | Tests/IntegrationTests/Chat.Server.Tests/GroupApprovalIntegrationTests.cs | Add cross-operation locking regression tests |
| *(this commit)* | AgentReport/M5_T3_FINAL_VERIFICATION_REPORT.md | Add M5-T3 final verification report |

Nothing was pushed. Pre-existing user modifications and scratch files were
left unstaged/untouched.

## 9. Remaining Risks

1. **History enforcement is M5-T5.** `history_access_from` is stored and
   verified correct, but no history query reads it yet.
2. **`InviteUserAsync` remains lock-free** (by design — its unique index is
   a complete boundary and it holds no pre-locks, so it cannot deadlock).
   If it ever gains a multi-row invariant it must adopt the convention
   lock.
3. **Group soft-delete does not exist yet** (explicitly out of scope). When
   implemented it MUST take the conversations `FOR UPDATE` lock first; the
   respond/approve paths are then fully serialized with it.
4. **Second-admin seeding in E2E** was done via direct SQL because role
   changes are out of M5-T3 scope; the automated suite covers multi-admin
   equality at the repository level.
5. **WPF theme captures** show the dialog re-rendering with the theme
   brushes; automated UI tests remain out of scope (consistent with prior
   milestones).
6. Pre-existing uncommitted user files (M4 reports, scratch logs) remain in
   the working tree, untouched and uncommitted.
