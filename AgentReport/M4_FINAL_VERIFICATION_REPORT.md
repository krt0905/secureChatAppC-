# M4 Final Verification Report

**Milestone:** M4 — Private Messaging & Conversation List
**Task:** M4 Final Verification (pre-freeze)
**Branch:** `userGUIdev`
**Date:** 2026-12-07
**Status:** VERIFICATION COMPLETE — recommendation: **READY FOR MILESTONE FREEZE** (freeze not performed; awaiting review per instruction)

---

## 1. Environment

| Component | Value |
|---|---|
| OS | Windows |
| .NET | 8.0 (SDK 10.0.404 used for build) |
| Database | PostgreSQL 19, database `securechat_test` ONLY (`securechat_dev` untouched) |
| Server | `src/Chat.Server` via `dotnet run --no-build`, ports 5000 (TLS) + 5001 (file TLS) |
| TLS | `certs\server.pfx`, password from env, certificate pin `BF7F848B…D80E8` (recomputed — the older `B684C8A5…` pin documented in earlier notes is stale) |
| Clients | Two real WPF client instances (`Chat.Client.Wpf.exe`), driven via UI Automation |
| Test users | `m4final_a` (id 26254), `m4final_b` (id 26255) — registered fresh through the WPF register flow during this session |

## 2. Conversation List Verification

Code inspected: `EfConversationRepository.ListPrivateConversationsAsync`, `ConversationsListHandler`, `ConversationListWindow`, `PrivateChatWindow`.

| # | Rule | Result | Evidence |
|---|---|---|---|
| 1 | Only active participants see conversations | PASS | SQL filter `Members.Any(m => m.AccountId == accountId && m.LeftAt == null)`; integration test `List_NonParticipant_SeesNothing` |
| 2 | Conversations without messages appear | PASS | Integration test `List_ConversationWithoutMessages_AppearsWithNullPreview`; preview/timestamp null |
| 3 | Last message preview correct | PASS | E2E: list showed `Hello B from A - msg1` then `After unblock - msg4` after newer messages; integration tests assert exact preview |
| 4 | Last activity timestamp correct | PASS | E2E row showed `07/12 17:29` matching DB `17:29:41`; integration test asserts exact timestamp |
| 5 | Ordered by recent activity | PASS | Integration tests `List_OrderedByMostRecentActivity` and `List_ConversationWithoutMessages_SortsByCreation_NewestFirst` |
| 6 | Opening reuses existing conversation id | PASS | E2E: opened from list → same conversation 5716; msg3 saved to 5716 |
| 7 | No duplicate PRIVATE conversation | PASS | DB check: exactly **1** PRIVATE conversation between A and B after all flows |
| 8 | Blocking does not remove rows | PASS | E2E: after block, list still showed "Bạn có 1 cuộc trò chuyện."; integration test `List_BlockedConversation_RemainsListed` |
| 9 | Removing friendship does not remove conversation | PASS | E2E: friend removal → list still showed 1 conversation |
| 10 | Unauthorized users cannot access | PASS | Handler returns `unauthorized` without auth; unit tests `List_Unauthenticated_Rejects`, `List_UnknownCaller_Rejects` |

### Ordering: PostgreSQL vs in-memory — trade-off documented

Current implementation orders **in memory** after `ToListAsync` (`LastMessageAtUtc DESC, ThenByDescending ConversationId`). The last-message timestamp comes from a correlated subquery, so ordering in SQL would require either repeating the subquery in `ORDER BY` or a `DISTINCT ON`/lateral-join rewrite.

**Assessment: acceptable for P0.** The row count per user is the number of their private conversations (tens to low hundreds in realistic P0 usage); in-memory ordering of such small projections is negligible. The EF-generated SQL already computes the sort key per row, so correctness is unaffected. **No speculative optimization performed** per task instructions. Revisit only if a user's conversation count grows into the thousands (then: `LEFT JOIN LATERAL` for the last message + SQL-side `ORDER BY`).

## 3. WPF End-to-End Results (two real clients)

| # | Step | Result |
|---|---|---|
| 1 | Login A and B | PASS (both registered + logged in via WPF UI) |
| 2 | Search for User B | PASS (`m4final_b` found, 1 result) |
| 3 | Start Private Chat | PASS (SearchWindow → "Nhắn tin" → PrivateChatWindow) |
| 4 | Send messages both directions | PASS (A→B msg1, B→A msg2; B received msg1 in history, A received msg2 live) |
| 5 | Open Conversation List | PASS |
| 6 | Conversation appears | PASS ("Bạn có 1 cuộc trò chuyện.") |
| 7 | Correct recipient + last message | PASS (`m4final_b`, preview `Hello B from A - msg1`, timestamp `07/12 17:29`) |
| 8 | Open conversation from list | PASS ("Mở" button → PrivateChatWindow) |
| 9 | Existing history loads | PASS (msg1 shown with timestamp in reopened window) |
| 10 | Send another message | PASS (msg3 persisted to conversation 5716) |
| 11 | No duplicate conversation created | PASS (DB: exactly 1 PRIVATE conversation) |
| 12 | Logout and login again | PASS |
| 13 | Conversation remains available | PASS (list shows 1 conversation after re-login) |
| 14 | Remove friendship | PASS (friend list → "Xóa kết bạn") |
| 15 | Conversation remains listed | PASS |
| 16 | Block the other user | PASS (block row `26254 → 26255` in `blocked_users`) |
| 17 | Conversation remains listed | PASS |
| 18 | Sending rejected in both directions | PASS — A (blocker): status "Không thể gửi tin nhắn đến người dùng này.", nothing persisted; B (blocked): same rejection, nothing persisted |
| 19 | Unblock | PASS (blocked list → "Bỏ chặn" → block row removed) |
| 20 | Messaging works again | PASS (msg4 A→B persisted to 5716 and delivered live to B; B's list preview updated to `After unblock - msg4`) |

**E2E note (test-harness artifact, not a product bug):** the first two UIA-driven sends (msg1/msg2 at 17:23–17:24) landed in Global Chat (`conversation_id` NULL) because the automation typed into the main ChatWindow's message box instead of the PrivateChatWindow's `PrivateMessageTextBox`. Once automation targeted the correct window, the real `private.send` path worked exactly as specified. These two rows are synthetic test data in `securechat_test` only.

## 4. M4 Regression Results

| Feature | Result | Evidence |
|---|---|---|
| User Search | PASS | E2E searches both directions; server log `UserSearchMessageHandler: 1 result(s)` |
| Friend Requests | PASS | E2E: A sent request, B accepted via "Chấp nhận" |
| Friend List | PASS | E2E: friend list window opened, remove button present |
| Remove Friend | PASS | E2E removal succeeded; conversation unaffected |
| Blocking/Unblocking | PASS | E2E block + unblock with native MessageBox confirmations; DB rows verified |
| Private Messaging | PASS | E2E both directions, live delivery + history |
| Message History | PASS | History loaded on window open and after reopen from list |
| Offline Persistence | PASS | All messages persisted in PostgreSQL; B saw msg1 sent before B's window opened |
| Idempotency | PASS | `operation_id` unique lookup observed in server log before every insert; unit tests cover duplicate operationId |
| Global Chat Isolation | PASS | Private messages have `conversation_id` set; `GetHistoryAsync` filters `ConversationId == null`; integration tests assert isolation |
| TLS Validation | PASS | Both clients connected with certificate pinning enabled (`BF7F848B…`); no bypass |
| RequestId Correlation | PASS | All request/response flows (auth, search, friends, blocks, private, conversations.list) correlated; unit test asserts envelope RequestId preservation |
| Dark/Light Theme | PASS | All M4 windows (ConversationListWindow included) use semantic `DynamicResource` brushes only; theme toggle button present in both clients |

## 5. Security Verification

| # | Check | Result | Evidence |
|---|---|---|---|
| 1 | Unauthenticated requests rejected | PASS | Handler unit tests; server rejects before any repository call |
| 2 | Non-participants cannot access conversations | PASS | Integration test `List_NonParticipant_SeesNothing`; `IsParticipantAsync` gate on history/send |
| 3 | Private messages never appear in Global Chat | PASS | DB check: private rows all have `conversation_id` set; global query filters `conversation_id IS NULL` |
| 4 | Blocking bidirectional for private messaging | PASS | E2E: both blocker and blocked rejected; server log shows both directional `blocked_users` EXISTS checks |
| 5 | No sensitive user information exposed | PASS | List exposes only username, display name, avatar path, preview, timestamp — no emails, hashes, ids of third parties |
| 6 | Server-side authorization enforced | PASS | Caller identity resolved from authenticated session (`context.AuthenticatedUsername`), never from client payload; verified in handler code and logs |

## 6. Bugs Found and Fixes

**No product bugs found during final verification.** All 20 E2E steps, all 10 conversation-list rules, and all security checks passed.

Two environment/harness issues were resolved (no product code changes):
1. **Stale TLS pin in earlier notes** — the server refused to start with the previously documented pin. Root cause: certificate had been regenerated. Fix: recomputed the SHA-256 pin (`BF7F848B…D80E8`). No code change.
2. **Stale test accounts with unknown passwords** — `m4final_a/b` existed from an earlier session with unknown passwords, blocking registration. Fix: FK-safe deletion of the synthetic accounts from `securechat_test` (script `M4FinalVerification/cleanup-m4final3.sql`), then fresh registration. No code change.

## 7. Build and Test Results

```
dotnet build ChatApp.sln -p:EnableWindowsTargeting=true --nologo -v q
Build succeeded. 0 Error(s)
```
(One earlier build attempt failed with MSB3027 because the running server locked `Chat.Server.Core.dll`; resolved by stopping the server before building. Warnings are pre-existing only: NU1900, CS8602, xUnit1031, EF1002.)

| Suite | Command | Result |
|---|---|---|
| Protocol unit | `dotnet test Tests/UnitTests/Chat.Protocol.Tests/Chat.Protocol.Test.csproj --no-build --nologo` | **Passed: 49 / 49, Failed: 0** |
| Client unit | `dotnet test Tests/UnitTests/Chat.Client.Tests/Chat.Client.Tests.csproj --no-build --nologo` | **Passed: 63 / 63, Failed: 0** |
| Server integration (PostgreSQL `securechat_test`) | `$env:CHATAPP_TEST_DB='Host=localhost;Port=5432;Database=securechat_test;…'; dotnet test Tests/IntegrationTests/Chat.Server.Tests/Chat.Server.Tests.csproj --no-build --nologo` | **Passed: 495 / 495, Failed: 0** |

**Total: 607 / 607 passed, 0 failed, 0 skipped.** Only `securechat_test` was used; `securechat_dev` was never modified.

## 8. Files Changed

**None.** No product or test code was modified during final verification. The only working-tree changes are:
- `AgentReport/M4_T5_FINAL_VERIFICATION_REPORT.md` — pre-existing user modification (left unstaged, untouched).
- `AgentReport/M4_T6_REPORT.md` — pre-existing user modification (left unstaged, untouched).
- `M4FinalVerification/` — untracked verification scripts (UIA helper, SQL checks, cleanup). Not committed per rules against committing temporary/test artifacts; retained on disk for reference.

## 9. Commit Hash per File

No new commits were created for product code (nothing changed). This report is committed separately as its own commit:

| Commit | File |
|---|---|
| *(this commit)* | `AgentReport/M4_FINAL_VERIFICATION_REPORT.md` |

## 10. Remaining Risks

1. **Conversation list pagination** — no pagination; fine for P0 volumes, revisit for very large conversation counts (same trade-off as the in-memory ordering note above).
2. **Attachment previews** — attachment messages show their text content in the preview; no "[File]" marker yet.
3. **Unread counters** — `last_read_message_id` exists in schema but unread badges are not implemented (out of M4 scope).
4. **Group conversations** — the list covers PRIVATE only; GROUP listing is future work.
5. **Stale pin documentation** — earlier reports/notes reference the old TLS pin (`B684C8A5…`); the current valid pin is `BF7F848B…D80E8`. If the certificate is regenerated again, the pin must be recomputed.
6. **Synthetic test data** — `securechat_test` contains `m4final_*` accounts, one private conversation (5716) and a few messages, plus two stray Global Chat rows from the harness mis-send. Harmless (isolated test DB) but can be cleaned with `M4FinalVerification/cleanup-m4final3.sql` if desired.

## 11. Recommendation for Milestone Freeze

**RECOMMEND: FREEZE MILESTONE 4.**

- All M4 P0 features (private messaging, conversation list, friends, blocking, search) verified working together end-to-end with two real WPF clients against PostgreSQL.
- 607/607 automated tests pass; build is clean.
- All 10 conversation-list business rules and all 6 security checks verified.
- No open product bugs.

Suggested freeze steps (NOT executed, per instruction): verify working tree is clean of task changes, create branch `milestone4` at the final approved commit, record in `docs/MILESTONE_HISTORY.md`, and do not push automatically.
