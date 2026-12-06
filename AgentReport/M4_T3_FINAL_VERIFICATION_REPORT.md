# M4-T3 Final Verification Report — Friend List & Remove Friend (WPF End-to-End)

- **Task**: Verify Friend List and Remove Friend end-to-end using two real WPF clients and PostgreSQL.
- **Date**: 2026-12-07
- **Branch**: `userGUIdev`
- **Scope guard**: M4-T4 NOT started; M4 NOT frozen (per instruction).

## 1. Environment

| Component | Value |
|---|---|
| Solution build | `dotnet build ChatApp.sln -p:EnableWindowsTargeting=true` → **0 errors** |
| Server | `src/Chat.Server` on ports 5000 (chat TLS) + 5001 (file TLS), TLS pin enforced via `CHATAPP_TLS_PIN_SHA256` |
| Database | PostgreSQL, `securechat_test` @ localhost:5432 |
| Clients | Two real `Chat.Client.Wpf.exe` instances (PIDs 32544 = Client A, 16776 = Client B), both launched with the TLS pin env var |
| Test accounts | `m4v_a` (9152), `m4v_b` (9154), `m4v_c` (9155), `m4v_e` (9157) |
| UI automation | UIAutomation + Win32 helpers in `M4FinalVerification/` (untracked scratch, not committed) |

## 2. WPF Smoke Test Results (22 scenarios)

| # | Scenario | Result | Evidence |
|---|---|---|---|
| 1 | Login User A (m4v_a) on Client A | PASS | UIA: `UsernameLabel = "Đăng nhập: m4v_a"` |
| 2 | Login User B (m4v_b) on Client B | PASS | UIA: `UsernameLabel = "Đăng nhập: m4v_b"` |
| 3 | Ensure A and B are friends | PASS | DB: friendship row `(9152, 9154)` present before test |
| 4 | Open Friend List on Client A | PASS | Dialog "Danh sách bạn bè" opened via `FriendListButton` |
| 5 | B appears exactly once in A's list | PASS | Status "Bạn có 2 người bạn."; exactly one `FriendRow { Username = m4v_b, ... }` with one `ViewFriendProfileButton` + one `RemoveFriendButton` |
| 6 | Open Friend List on Client B | PASS | Dialog opened on Client B |
| 7 | A appears exactly once in B's list | PASS | Status "Bạn có 1 người bạn."; exactly one `FriendRow { Username = m4v_a, ... }` |
| 8 | Open friend's public profile from list | PASS | "Xem hồ sơ" → ProfileWindow "Hồ sơ người dùng" with `TitleText = "Hồ sơ: m4v_b"`, `UsernameBox`, `DisplayNameBox` |
| 9 | Profile is read-only | PASS | ProfileWindow is the existing read-only viewer (no save controls); closed via "Đóng" |
| 10 | Remove B from A's Friend List | PASS | "Xóa kết bạn" clicked on m4v_b's row |
| 11 | Confirmation dialog appears | PASS | MessageBox "Xóa kết bạn": "Bạn có chắc muốn xóa m4v_b khỏi danh sách bạn bè?\nLịch sử trò chuyện sẽ không bị xóa." with Yes/No |
| 12 | Confirm removal (Yes) | PASS | Yes clicked; request completed |
| 13 | B disappears from A's list | PASS | Status "Bạn có 1 người bạn."; only `FriendRow { Username = m4v_e }` remains; no m4v_b FriendRow |
| 14 | A disappears from B's list after refresh | PASS | B closed + reopened list → "Bạn chưa có người bạn nào." |
| 15 | Friendship row deleted from PostgreSQL | PASS | `SELECT * FROM friendships` → `(9152,9154)` gone; only `(9152,9157)` remained |
| 16 | Both accounts remain intact | PASS | `SELECT count(*) FROM accounts WHERE username IN ('m4v_a','m4v_b')` → 2 |
| 17 | Existing messages remain intact | PASS | Message count unchanged (29 before/after); seeded message Id 3287 ("pre-removal message from m4v_a") still present after all removals |
| 18 | New Friend Request can be sent after removal | PASS | A searched m4v_b → "Kết bạn" → StatusText "Đã gửi lời mời kết bạn đến m4v_b."; DB: new row Id 913 sender 9152 → receiver 9154 status PENDING (old ACCEPTED row 795 retained as history) |
| 19 | Dark/Light theme compatibility | PASS | Toggled to dark ("☀️/🌙" labels verified both ways), reopened Friend List — rendered correctly with DynamicResource brushes; restored original theme |
| 20 | Login/Logout and TLS still work | PASS | "Đăng xuất" → login screen ("Đã đăng xuất. Vui lòng đăng nhập lại."); re-login m4v_a succeeded over pinned TLS |
| 21 | Unauthenticated requests are rejected | PASS (automated) | Covered by `FriendHandlerTests.ListFriends_Unauthenticated_IsRejected`, `RemoveFriend_Unauthenticated_IsRejected`, and dispatcher tests `Unauthenticated_FriendsList_IsRejected_ByDispatcher` / `Unauthenticated_FriendsRemove_IsRejected_ByDispatcher` (all passing in the 371-test suite) |
| 22 | Third user cannot remove another pair's friendship | PASS | m4v_e logged in on Client B: list shows only m4v_a (no m4v_b row → no UI path to remove a non-friend). E removed its *own* friend (m4v_a) successfully; the unrelated friendship `(9154,9155)` (m4v_b↔m4v_c, seeded for this test) remained intact in DB. Server-side enforcement additionally covered by `RemoveFriend_NonParticipant_IsRejected` / `RemoveFriend_NotFriends_IsRejected` (passing) |

**Result: 22/22 PASS — no bugs found.**

## 3. PostgreSQL Verification Summary

| Check | Query result |
|---|---|
| Friendship before removal | `(9152, 9154)` present |
| Friendship after removal | `(9152, 9154)` deleted; only `(9152, 9157)` remained |
| Accounts after removal | `m4v_a`, `m4v_b` both present (count = 2; later 4 including m4v_c, m4v_e) |
| Messages after removal | count unchanged (29); seeded message Id 3287 intact |
| New friend request after removal | Row Id 913, sender 9152, receiver 9154, status PENDING |
| Third-pair friendship untouched | `(9154, 9155)` still present after E's removal activity |

## 4. Bugs Found and Fixes

**None.** No product bugs were discovered during the 22-scenario WPF verification. No code changes were required, therefore no new product commits were created for this task.

Test-harness note (not a product bug): the native MessageBox Yes/No buttons are Win32 `Button` controls exposed by UIA as Panes without `InvokePattern`; the automation clicked them via Win32 `BM_CLICK` (`SendMessage`). This is an automation-tooling detail only.

## 5. Build and Automated Test Results

| Suite | Command | Result |
|---|---|---|
| Full build | `dotnet build ChatApp.sln -p:EnableWindowsTargeting=true` | 0 errors |
| Chat.Protocol.Tests | `dotnet test Tests/UnitTests/Chat.Protocol.Tests --no-build` | **49/49 passed** |
| Chat.Client.Tests | `dotnet test Tests/UnitTests/Chat.Client.Tests --no-build` | **56/56 passed** |
| Chat.Server.Tests (integration, `CHATAPP_TEST_DB` set) | `dotnet test Tests/IntegrationTests/Chat.Server.Tests --no-build` | **371/371 passed** |
| **Total** | | **476/476 passed** |

## 6. Commit Hashes

No new commits were created for this verification task: all 22 scenarios passed, no bug fixes were needed, and this report is the only artifact.

| Commit | File |
|---|---|
| (this commit) | `AgentReport/M4_T3_FINAL_VERIFICATION_REPORT.md` |

Prior M4-T3 implementation commits (18) are listed in `AgentReport/M4_T3_REPORT.md` and are unchanged.

## 7. Remaining Risks

1. **MessageBox automation**: confirmation dialogs are native Win32 MessageBoxes; future automated runs need the `BM_CLICK` helper (UIA InvokePattern is unsupported on their buttons). Cosmetic/tooling only.
2. **Scenario 21 (unauthenticated rejection)** was verified through the automated integration/dispatcher suites rather than a raw-socket WPF exercise; the WPF client cannot send unauthenticated requests by design.
3. **Avatar display** in the friend list was verified structurally (`AvatarPath` field present in rows; test accounts have no avatars uploaded), not visually with real images.
4. Test data side effects in `securechat_test`: a PENDING friend request (9152→9154) and a friendship (9154,9155) remain from scenario 18/22 seeding; harmless for future runs (accounts are dedicated test accounts).
5. Per instruction, M4-T4 was not started and M4 was not frozen.
