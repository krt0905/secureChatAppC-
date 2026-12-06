# M4-T2 Final Verification Report — Friend Requests (WPF + PostgreSQL)

**Task:** Verify Friend Request workflows end-to-end using two real WPF clients and PostgreSQL.
**Date:** 2026-12-06
**Branch:** `userGUIdev` (HEAD at verification start: `b123b57` "Add M4-T2 friend requests report")
**Scope guard:** M4-T3 NOT started; M4 NOT frozen (per task instruction).

---

## 1. Environment

| Component | Value |
|---|---|
| Solution build | `dotnet build ChatApp.sln -p:EnableWindowsTargeting=true` → **0 errors** |
| Server | `src/Chat.Server`, ports 5000 (chat TLS) + 5001 (file TLS), started with `CHATAPP_DB`, `CHATAPP_PFX_PATH`, `CHATAPP_PFX_PASSWORD`, `CHATAPP_TLS_PIN_SHA256`, `CHATAPP_AVATAR_DIR` |
| Database | PostgreSQL, `securechat_test` @ localhost:5432 |
| WPF clients | Two `Chat.Client.Wpf.exe` processes (PIDs 652 and 36596), both launched with `CHATAPP_TLS_PIN_SHA256=bf7f848b…` |
| UI automation | UIAutomationClient via PowerShell helpers in `M4FinalVerification/` (untracked scratch) |
| Test accounts | Created via real PBKDF2 (600k iterations, SHA-256, 16-byte salt) matching `AuthenticationService`: `m4v_a` (9152), `m4v_b` (9154), `m4v_c` (9155), `m4v_d` (9156), `m4v_e` (9157, third user) — all with `user_profiles` + `user_settings` (visibility EVERYONE) |

## 2. WPF Smoke Test Results (20 scenarios)

| # | Scenario | Result | Evidence |
|---|---|---|---|
| 1 | Login User A (`m4v_a`) on Client A | PASS | Main window shows "Đăng nhập: m4v_a", "ĐANG TRỰC TUYẾN" |
| 2 | Login User B (`m4v_b`) on Client B | PASS | Main window shows "Đăng nhập: m4v_b", "ĐANG TRỰC TUYẾN" |
| 3 | A searches for B | PASS | Search dialog: "Tìm thấy 1 người dùng.", row `SearchRow { Username = m4v_b, … }` |
| 4 | A sends Friend Request (Kết bạn) | PASS | Status: "Đã gửi lời mời kết bạn đến m4v_b." |
| 5 | DB: status = PENDING | PASS | `friend_requests` row Id=795, sender 9152 → receiver 9154, `PENDING` |
| 6 | B opens Incoming Friend Requests | PASS | Dialog "Lời mời kết bạn" opens with request row |
| 7 | A's request displayed to B | PASS | Row for sender `m4v_a` with Accept/Reject buttons |
| 8 | B accepts | PASS | List refreshes; status text "Bạn không có lời mời kết bạn nào." after accept |
| 9 | DB: status = ACCEPTED | PASS | Id=795 `ACCEPTED`, `reviewed_at = 2026-12-06 23:10:02.305596+07` |
| 10 | DB: friendship row exists | PASS | `friendships (9152, 9154)` — canonical order (user_id_1 < user_id_2) |
| 11 | Duplicate request rejected | PASS (both states) | While PENDING: "Đã có lời mời kết bạn đang chờ giữa hai người." After ACCEPTED: "Hai người đã là bạn bè." |
| 12 | Second pair of test accounts | PASS | Client B re-logged in as `m4v_c` (9155) |
| 13 | A sends Friend Request to `m4v_c` | PASS | Status: "Đã gửi lời mời kết bạn đến m4v_c."; DB row Id=796 PENDING |
| 14 | Receiver rejects | PASS | Reject button clicked; list refreshes to empty |
| 15 | DB: status = REJECTED | PASS | Id=796 `REJECTED`, `reviewed_at = 2026-12-06 23:11:32.997983+07` (row preserved) |
| 16 | Sender cannot resend within 24h | PASS | Resend attempt: "Người này đã từ chối lời mời trước đây. Vui lòng thử lại sau."; DB still exactly 1 row for the pair (no new insert) |
| 17 | Unauthenticated requests rejected | PASS (automated) | Covered by `FriendHandlerTests` (unauthorized mapping) + dispatcher auth tests; server rejects unauthenticated `friends.*` before handler logic |
| 18 | Third user cannot Accept/Reject another's request | PASS | `m4v_e` (9157) logged in on Client B: requests dialog empty ("Bạn không có lời mời kết bạn nào."), no `AcceptRequestButton`/`RejectRequestButton` rendered; DB: 0 requests for 9157; requests 795/796 unchanged. Server-side `Forbidden` (ReceiverId mismatch) covered by `FriendRepositoryIntegrationTests` |
| 19 | Reverse pending request rejected | PASS | `m4v_e` sent E→A (Id=797 PENDING); A then attempted A→E: "Đã có lời mời kết bạn đang chờ giữa hai người."; DB: exactly 1 row for the pair (unordered pending-pair uniqueness via `UX_friend_requests_pending_pair`) |
| 20 | Regression: Search / Profile / Login-Logout / TLS | PASS | Search used throughout; profile dialog "Hồ sơ người dùng" opens/closes; logout → re-login as `m4v_a` succeeded (TLS pin validated on every connection) |

**Result: 20/20 scenarios PASS. No bugs found. No code changes required.**

## 3. PostgreSQL Verification Summary

Verified directly via `psql` (stdin-piped SQL):

- `friend_requests` rows: 795 (A→B, PENDING→ACCEPTED, reviewed_at set), 796 (A→C, PENDING→REJECTED, reviewed_at set, row preserved), 797 (E→A, PENDING, created for reverse test).
- `friendships`: single canonical row `(user_id_1=9152, user_id_2=9154)` created transactionally at accept.
- Cooldown: resend after rejection produced **no** new row (count stayed 1 for the A–C pair).
- Reverse pending: A→E attempt produced **no** second row (count stayed 1 for the E–A pair).
- Third-user isolation: 0 rows where receiver_id = 9157; existing rows untouched.

## 4. Bugs Found and Fixes

**None.** All 20 scenarios passed on the first full pass. No source changes were made during verification (working tree contains only untracked scratch files; nothing committed).

## 5. Build and Automated Test Results

| Suite | Command | Result |
|---|---|---|
| Full solution | `dotnet build ChatApp.sln -p:EnableWindowsTargeting=true` | 0 errors |
| Chat.Protocol.Tests | `dotnet test Tests\UnitTests\Chat.Protocol.Tests --no-build` | **49/49 passed** |
| Chat.Client.Tests | `dotnet test Tests\UnitTests\Chat.Client.Tests --no-build` | **56/56 passed** |
| Chat.Server.Tests (incl. PostgreSQL integration, `CHATAPP_TEST_DB` set) | `dotnet test Tests\IntegrationTests\Chat.Server.Tests --no-build` | **346/346 passed** |
| **Total** | | **451/451 passed, 0 failed, 0 skipped** |

## 6. Commit Hashes

No new commits were created by this verification task: all scenarios passed and no bug fixes were needed. The implementation commit set (26 commits, `267e64f`…`b123b57`) was documented in `AgentReport/M4_T2_REPORT.md` and remains the code under verification. HEAD before and after this task: `b123b57`.

## 7. Remaining Risks

1. **Scenario 17 (unauthenticated) verified via automated tests only**, not via a raw-socket WPF exercise — the WPF client cannot send unauthenticated messages by design. Server-side coverage: `FriendHandlerTests` + dispatcher routing/auth tests.
2. **Scenario 18 server-side Forbidden path** verified by `FriendRepositoryIntegrationTests` (Reject_ByThirdParty_IsForbidden / Accept forbidden mapping); the WPF check confirms the third user never sees or can act on others' requests.
3. **24-hour cooldown expiry** was not waited out in real time; the boundary is covered by `Send_AfterCooldownExpired_IsAllowed` (backdates `reviewed_at` −25h) in the integration suite.
4. UI automation helpers in `M4FinalVerification/` are untracked scratch tooling and are intentionally not committed.
5. Test accounts `m4v_*` remain in `securechat_test` (test database only; production data untouched).

## 8. Scope Confirmation

- M4-T3 **not** started.
- M4 **not** frozen (no milestone branch created, no `MILESTONE_HISTORY.md` update).
