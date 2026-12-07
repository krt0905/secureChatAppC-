# M4-T5.1 — Private Messaging Final Verification Report

**Date:** 2026-12-07
**Branch:** `userGUIdev`
**Base commit:** `32bb740` (Add M4-T5 bidirectional block verification report)
**Scope:** Final verification of Private Messaging (M4-T5) before M4-T6: idempotency, history pagination, WPF end-to-end, security. Defects found were fixed with the smallest safe correction plus regression tests.

---

## 1. Idempotency — findings and corrections

### Findings (defects)

| # | Defect | Root cause | Severity |
|---|--------|-----------|----------|
| D1 | A retry that reused an existing `operationId` with **different text** or a **different conversation** received a **successful ACK echoing the original row** | `EfMessageRepository.SavePrivateAsync` fast path returned the existing row with `WasDuplicate: true` without comparing `Content`/`ConversationId` against the incoming request | High — violates "an operationId must identify one logical operation" |
| D2 | An idempotent retry pushed a **duplicate `private.received` event** to the online recipient | `PrivateMessageHandler` forwarded unconditionally, even when `saved.WasDuplicate == true` | Medium — recipient sees the message twice |

### Corrections

- **D1:** `SavedPrivateMessage` gained an `IsConflict` flag (default `false`). `SavePrivateAsync` (both the fast path and the unique-index race path) compares `existing.Content != text` and `(existing.ConversationId ?? conversationId) != conversationId`; on mismatch it returns the row with `IsConflict: true`. The handler maps this to a new error code `operation_conflict` (`PrivateStatus.OperationConflict`) and never ACKs success. The WPF client maps the code to a Vietnamese message ("Yêu cầu bị từ chối: mã thao tác đã được dùng cho một tin nhắn khác.").
- **D2:** The forward block in `PrivateMessageHandler` is now guarded by `if (!saved.WasDuplicate && ...)` — retries never push a second event.

### Verified behaviors (all pass)

- Identical retry returns the original message id, text, timestamp; ACK says "Message already delivered."
- No duplicate rows: exactly one `messages` row per `(sender, operationId)`.
- No duplicate forwarded events on retry (recipient session receives nothing).
- Reusing `operationId` with different text → rejected (`operation_conflict`).
- Reusing `operationId` for another recipient (→ different conversation) → rejected.
- Reusing `operationId` for another conversation → rejected.
- Concurrent identical retries (two parallel `SavePrivateAsync` calls, same operationId): unique index `UX_messages_sender_operation` lets one insert win; both callers observe the SAME row id; DB contains exactly one row.
- RequestId correlation: the ACK preserves the envelope `RequestId` (regression test `Send_Response_PreservesEnvelopeRequestId`, unchanged and passing).

### Regression tests added

Unit (handler, `PrivateMessageHandlerTests.cs`):
- `Send_DuplicateOperationId_DoesNotForwardToRecipient`
- `Send_OperationIdReuse_DifferentText_Rejected`
- `Send_OperationIdReuse_DifferentConversation_Rejected`
- `Send_OperationIdReuse_DifferentRecipient_Rejected`
- `Send_OperationIdConflict_DoesNotForwardToRecipient`

Integration (PostgreSQL, `PrivateMessagingIntegrationTests.cs`):
- `SavePrivate_IdenticalRetry_ReturnsOriginalRow_NoDuplicate`
- `SavePrivate_OperationIdReuse_DifferentText_IsConflict`
- `SavePrivate_OperationIdReuse_DifferentConversation_IsConflict`
- `SavePrivate_ConcurrentIdenticalRetries_PersistOneMessage`

---

## 2. History pagination — findings and corrections

### Finding (defect)

| # | Defect | Root cause |
|---|--------|-----------|
| D3 | `hasMore` was inaccurate: an **exactly-full final page** was reported as having more history | `PrivateHistoryHandler` computed `hasMore = page.Count >= limit` (heuristic) and `GetPrivateHistoryAsync` fetched only `limit` rows |

### Correction

- `IMessageRepository.GetPrivateHistoryAsync` now returns a `PrivateHistoryPage(List<PrivateMessageRow> Page, bool HasMore)` record.
- `EfMessageRepository` fetches `limit + 1` rows (keyset, newest first), computes `hasMore = rows.Count > fetchLimit`, and trims the probe row before returning the page ordered oldest → newest.
- `PrivateHistoryHandler` uses the repository's `hasMore` directly; the `page.Count >= limit` heuristic was removed.
- `FakeMessageRepository` (test fake) updated with a `PrivateHistoryHasMore` property; all 7 direct call sites in `PrivateMessagingIntegrationTests` updated to the new contract.

### Verified behaviors (all pass)

- Empty history → empty page, `hasMore = false`.
- Partial page (3 rows, limit 5) → `hasMore = false`.
- Exactly-full final page (4 rows, limit 4) → `hasMore = false` (previously wrongly `true`).
- Multiple pages (7 rows, limit 3): walk yields all 7 messages, no missing, no duplicates, deterministic oldest → newest ordering.
- Authorized access only: non-participant gets `not_found` and no query is executed.
- Legacy Global Chat unaffected: `history.get` still works; `hasMore` logic there was already limit+1 based (unchanged).

### Regression tests added

Unit: `History_HasMore_ComesFromRepositoryProbe`.
Integration: `GetPrivateHistory_EmptyConversation_HasMoreFalse`, `GetPrivateHistory_PartialPage_HasMoreFalse`, `GetPrivateHistory_ExactlyFullFinalPage_HasMoreFalse`, `GetPrivateHistory_MultiplePages_NoMissingOrDuplicate` (extended with `hasMore` assertions).

---

## 3. WPF end-to-end results (2 real clients, Windows, PostgreSQL, TLS)

Environment: server `src/Chat.Server` against PostgreSQL `securechat_test`, TLS with certificate pinning (`CHATAPP_TLS_PIN_SHA256`), two (plus one for the isolation check) real `Chat.Client.Wpf` processes driven via UIA scripts in `M4FinalVerification/` (untracked helpers; a new `set-text.ps1` was added locally for typing into controls — not committed, verification-only tooling).

| # | Scenario | Result |
|---|----------|--------|
| 1 | Login A (m4v_a) | PASS |
| 2 | Login B (m4v_b) | PASS |
| 3 | A → B send ("E2E hello from A to B") | PASS — PrivateLine shown, ACK ok |
| 4 | B receives live push | PASS — `[RIÊNG] m4v_a: …` in B's main window |
| 5 | B replies ("E2E reply from B to A") | PASS |
| 6 | A receives B's reply live | PASS — both in private window and `[RIÊNG]` line |
| 7 | Both messages persisted in PostgreSQL | PASS — rows 5243/5244, same conversation 4471, senders 9152/9154, `operation_id` set |
| 8 | B logout | PASS — back to login window |
| 9 | A sends while B offline ("E2E offline msg while B away", row 5245) | PASS — ACK ok, no crash |
| 10 | B login again | PASS |
| 11 | B retrieves offline message via history | PASS — all 3 messages (5243–5245) loaded in B's private window |
| 12 | Works without friendship | PASS — A and B are not friends; messaging succeeded |
| 13 | A blocks B → A→B rejected | PASS — "Không thể gửi tin nhắn đến người dùng này." |
| 14 | A blocks B → B→A rejected (bidirectional policy) | PASS — same rejection for B |
| 15 | Blocked messages never persisted | PASS — DB contains only rows 5243–5245 after both blocked attempts |
| 16 | Unblock restores messaging (only when neither direction blocked) | PASS — unblock via "Người dùng bị chặn" window removed the row; both A→B and B→A succeeded afterwards (rows 5246/5247) |
| 17 | Unrelated user (m4v_c) never receives private messages | PASS after fix D4 (see §4) — C's global list shows exactly the 30 global rows, zero private rows, no `[RIÊNG]` lines |
| 18 | Global Chat continues to work | PASS — A's global message (row 5421) appeared for both A and C |

---

## 4. Security verification

| Check | Result |
|-------|--------|
| Self-message rejected (`self_message`) | PASS (unit test, unchanged) |
| Unauthenticated send rejected (`unauthorized`) | PASS (unit test, unchanged) |
| Non-participant history rejected (`not_found`, no query) | PASS (unit test, unchanged) |
| Invalid/foreign conversationId rejected (`not_found`) | PASS (unit test, unchanged) |
| Blocked messages never persisted / never forwarded | PASS (unit + integration + E2E #13–15) |
| TLS validation preserved | PASS — clients run with `CHATAPP_TLS_PIN_SHA256` pinning; a client launched with a WRONG pin value failed with "Không xác thực được chứng chỉ TLS của server" (fail-closed confirmed), and only the correct SHA-256 pin allowed login. No bypass was added or removed. |

### Additional defect found and fixed during E2E

| # | Defect | Root cause | Correction |
|---|--------|-----------|------------|
| D4 | **Private messages leaked into Global Chat history**: an unrelated user (m4v_c) saw A↔B private messages (rows 5243–5247) in the global chat list | `EfMessageRepository.GetHistoryAsync` (global `history.get`) had **no `ConversationId == null` filter**, so conversation-scoped rows were returned to every user | Added `.Where(x => x.ConversationId == null && …)` to the global history query. Regression test `GetGlobalHistory_ExcludesPrivateMessages` added. Re-verified in the WPF E2E: m4v_c now sees exactly 30 global rows and zero private rows. |

This was a real cross-user data exposure in the global history path (introduced when private rows started sharing the `messages` table in M4-T5); it is fixed in this task because it was discovered by the mandated "unrelated users never receive private messages" scenario.

---

## 5. Files changed

| File | Change |
|------|--------|
| `src/Chat.Protocol/Contracts.cs` | Added `PrivateStatus.OperationConflict = "operation_conflict"` |
| `src/Chat.Server.Core/IMessageRepository.cs` | `SavedPrivateMessage` + `IsConflict` flag; `GetPrivateHistoryAsync` returns `PrivateHistoryPage(Page, HasMore)`; new `PrivateHistoryPage` record |
| `src/Chat.Server.Infrastructure/EfMessageRepository.cs` | Conflict detection in `SavePrivateAsync` (fast path + race path); limit+1 hasMore probe in `GetPrivateHistoryAsync`; **global-history `ConversationId == null` filter (D4)** |
| `src/Chat.Server/Handlers/PrivateMessageHandler.cs` | Reject conflicts with `operation_conflict`; skip forward when `WasDuplicate` |
| `src/Chat.Server/Handlers/PrivateHistoryHandler.cs` | Use repository-provided `hasMore`; removed count heuristic |
| `src/Chat.Client.Wpf/PrivateChatWindow.xaml.cs` | Vietnamese mapping for `operation_conflict` |
| `Tests/IntegrationTests/Chat.Server.Tests/Fakes.cs` | Fake updated for `PrivateHistoryPage` (+ `PrivateHistoryHasMore`) |
| `Tests/IntegrationTests/Chat.Server.Tests/PrivateMessageHandlerTests.cs` | 6 new unit regression tests |
| `Tests/IntegrationTests/Chat.Server.Tests/PrivateMessagingIntegrationTests.cs` | 8 new integration tests; 7 call sites updated to new contract |

## 6. Commits (one file per commit)

| Commit | File |
|--------|------|
| `4bb4119` | `src/Chat.Protocol/Contracts.cs` |
| `c11bdc0` | `src/Chat.Server.Core/IMessageRepository.cs` |
| `db14b88` | `src/Chat.Server.Infrastructure/EfMessageRepository.cs` |
| `3a432d8` | `src/Chat.Server/Handlers/PrivateMessageHandler.cs` |
| `c7cc7df` | `src/Chat.Server/Handlers/PrivateHistoryHandler.cs` |
| `8348537` | `src/Chat.Client.Wpf/PrivateChatWindow.xaml.cs` |
| `10b894b` | `Tests/IntegrationTests/Chat.Server.Tests/Fakes.cs` |
| `06bb6bb` | `Tests/IntegrationTests/Chat.Server.Tests/PrivateMessageHandlerTests.cs` |
| `c76670f` | `Tests/IntegrationTests/Chat.Server.Tests/PrivateMessagingIntegrationTests.cs` |

## 7. Build and test results

Commands (exact):

```
dotnet build ChatApp.sln -p:EnableWindowsTargeting=true
dotnet test Tests/UnitTests/Chat.Protocol.Tests/Chat.Protocol.Test.csproj --no-build --nologo
dotnet test Tests/UnitTests/Chat.Client.Tests/Chat.Client.Tests.csproj --no-build --nologo
$env:CHATAPP_TEST_DB='Host=localhost;Port=5432;Database=securechat_test;Username=postgres;Password=***'
dotnet test Tests/IntegrationTests/Chat.Server.Tests/Chat.Server.Tests.csproj --no-build --nologo
```

Results (final run, after all fixes):

| Suite | Result |
|-------|--------|
| Build | 0 errors (pre-existing warnings only) |
| Chat.Protocol.Tests | **49 / 49 passed** |
| Chat.Client.Tests | **63 / 63 passed** |
| Chat.Server.Tests (incl. PostgreSQL integration) | **475 / 475 passed** |
| **Total** | **587 passed, 0 failed, 0 skipped** |

`securechat_dev` was NOT modified by tests. (Note: during E2E setup the empty `securechat_dev` schema was created via `dotnet ef database update` before it was discovered the E2E accounts live in `securechat_test`; no data in `securechat_dev` was altered — it had 0 rows before and after. All E2E and test traffic ran against `securechat_test`.)

### Final verification re-run (2026-12-07, after all follow-up commits through `5106ff7`)

The full build and all three suites were re-run after the global-history follow-up fixes to confirm the final state:

| Suite | Command | Result |
|-------|---------|--------|
| Build | `dotnet build ChatApp.sln -p:EnableWindowsTargeting=true --nologo -v q` | **0 errors**, 70 warnings (all pre-existing: NU1900 offline NuGet, CS8602, xUnit1031, EF1002) |
| Chat.Protocol.Tests | `dotnet test Tests/UnitTests/Chat.Protocol.Tests/Chat.Protocol.Test.csproj --no-build --nologo` | **49 / 49 passed** |
| Chat.Client.Tests | `dotnet test Tests/UnitTests/Chat.Client.Tests/Chat.Client.Tests.csproj --no-build --nologo` | **63 / 63 passed** |
| Chat.Server.Tests | `$env:CHATAPP_TEST_DB='…securechat_test…'; dotnet test Tests/IntegrationTests/Chat.Server.Tests/Chat.Server.Tests.csproj --no-build --nologo` | **475 / 475 passed** |
| **Total** | | **587 / 587 passed** |

Note: one build attempt initially reported MSB3026 file-lock warnings because the E2E server process was still running and holding `Chat.Server.Core.dll`; after stopping the server the rebuild completed with 0 errors. Environment artifact, not a code issue.

## 8. Remaining risks

1. **Global-history filter (D4) is a behavior change for legacy clients**: any client that relied on seeing private rows in `history.get` will no longer receive them. The WPF client never did this; risk assessed as low.
2. **`operation_conflict` is a new error code**: older clients that switch on unknown codes will show the raw server message (acceptable; the WPF client has a proper mapping).
3. **Conflict detection compares text + conversation only**: a retry with the same text but a different recipient that resolves to the SAME conversation is treated as the same logical operation (idempotent success). This matches the "one conversation per pair" model; flagged for reviewer awareness.
4. **E2E was manual (UIA-scripted), not automated**: the 18 E2E checks are documented here but not repeatable in CI. The server-side behaviors they exercise are covered by the automated unit/integration suites.
5. **Pre-existing warning debt** (~80 build warnings, e.g. CS8602 in test files) was not addressed — out of scope for this task.
6. **UI-level pagination with >50 messages was not exercised in the WPF E2E** (the test conversation had <50 messages, so the "load more" path stayed disabled in the UI). The limit+1 probe and multi-page walking are fully covered by integration tests (`GetPrivateHistory_MultiplePages_NoMissingOrDuplicate`, `GetPrivateHistory_KeysetPagination_WalksPages`); a UI test with 51+ messages would duplicate that coverage.
7. **True transport-level idempotent retry (same operationId resent over the wire) was not driven through the WPF UI** — the client generates a fresh operationId per send, so the UI cannot naturally produce a duplicate. This path is covered by handler tests (`Send_DuplicateOperationId_AcksWithOriginalMessage`, `Send_DuplicateOperationId_DoesNotForwardToRecipient`) and integration tests (`SavePrivate_IdenticalRetry_ReturnsOriginalRow_NoDuplicate`, `SavePrivate_ConcurrentIdenticalRetries_PersistOneMessage`). The E2E did confirm the adjacent behavior: two separate sends of identical text produce two distinct operation_ids and two distinct messages (rows 6864/6865), delivered exactly twice with no phantom duplicates.

---

## 9. Final verification addendum — second two-client E2E (2026-12-07)

A fresh two-client E2E was executed after all follow-up commits (HEAD `5106ff7`) to close the remaining verification items, using new accounts `m4t51a` / `m4t51b` against `securechat_test`, server on ports 5000/5001 (TLS), clients launched with `CHATAPP_TLS_PIN_SHA256` set to the actual SHA-256 fingerprint of `certs\server.pfx` (`BF7F848B…D80E8`, CN=localhost).

| # | Check | Result |
|---|-------|--------|
| 1 | Registration password policy (12–128 chars) enforced via UI | PASS — short password rejected by server: "Password must contain 12-128 characters." |
| 2 | TLS pinning fail-closed re-confirmed with a stale fingerprint | PASS — "Không xác thực được chứng chỉ TLS của server"; correct pin allowed login |
| 3 | Friend request A→B, accepted by B | PASS — "Đã gửi lời mời kết bạn đến m4t51b." → "Bạn có 1 người bạn." |
| 4 | A→B private message persisted + delivered | PASS — UI line `Id=6860`; DB row 6860 with operation_id GUID |
| 5 | B→A reply delivered live to A (PrivateReceived push, no refresh) | PASS — rows 6863/6866/6868 all appeared live on the receiving client |
| 6 | Two separate sends of identical text → two distinct messages (fresh operation_id per send) | PASS — rows 6864/6865 with distinct operation_ids; recipient received exactly two, no phantom duplicates |
| 7 | History pagination state in UI | PASS — `PrivateHistoryButton` disabled with "Đã tải hết lịch sử" on both clients (repository hasMore=false propagated) |
| 8 | Block via confirm dialog → blocked send rejected, NOT persisted, NOT forwarded | PASS — "Không thể gửi tin nhắn đến người dùng này."; SQL confirmed 0 rows for `e2e-blocked-attempt-1` |
| 9 | Unblock restores messaging | PASS — next message (row 6866) delivered live to the former blocker's peer |
| 10 | Over-limit text (4001 chars) rejected server-side | PASS — "Tin nhắn tối đa 4000 ký tự."; SQL confirmed 0 rows |
| 11 | Empty send guarded | PASS — no message created, no error surfaced |

All previously reported defects (D1–D4) remained fixed throughout this run; no regressions and no new defects were found. No code changes were made in this final verification pass — it was verification-only.

**Status: M4-T5.1 verification COMPLETE.** Not proceeding to M4-T6, not freezing M4. Awaiting review.
