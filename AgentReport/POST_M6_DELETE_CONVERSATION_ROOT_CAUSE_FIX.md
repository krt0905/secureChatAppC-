# Delete Conversation Root Cause Fix — Report

**Task:** Delete Conversation (conversations.hide) "still does not work" — server logs show the successful hide path reached ("User imb hid conversation 13."), yet the conversation remains visible/usable in the client.

**Branch:** `debug` · **Initial HEAD:** `02e5577` · **Final HEAD:** (see §16)

---

## 1. Initial HEAD
`02e5577` ("Add image gallery thumbnail fix report"), branch `debug`, clean tree (only permanent untracked `build_log.txt`, `server-storage/`).

## 2. Exact reproduction steps
1. Log in as user `imb`, open a PRIVATE conversation (id 13).
2. Sidebar → "TÙY CHỌN CUỘC TRÒ CHUYỆN" → "Xóa cuộc trò chuyện" → confirm "Yes".
3. Server log shows the SELECT/UPDATE on `conversation_hides` and `"User imb hid conversation 13."` — the hide IS committed.
4. **Observed:** the client shows "Không xóa được cuộc trò chuyện. Vui lòng thử lại." after ~15 s; the workspace stays open; the conversation remains in the sidebar.

## 3. First failing stage
**Client response correlation (stage 4 of the trace): the client receive loop never resolves the `conversations.hide_result` waiter.** The server side is fully correct; the failure is entirely client-side, between "server returns a success response" and "client receives the response".

## 4. Relevant source code excerpts

**Server — `src/Chat.Server/Handlers/ConversationsHideHandler.cs` (SendResult, lines 148–166):** correctly replies with `MessageTypes.ConversationsHideResult` echoing the envelope `RequestId`. ✅ PASS.

**Server — `src/Chat.Server.Infrastructure/EfConversationRepository.cs`:**
- `HideConversationAsync` (line 337): membership check → upsert into `conversation_hides` → `SaveChangesAsync` → `true`. Matches the logged SQL. ✅ PASS.
- `ListPrivateConversationsAsync` (line 201): Round 6 hide filter (`!context.ConversationHides.Any(h => ... msg.CreatedAt > h.HiddenAt)`) is present and correct — a hidden conversation with no newer message is excluded. ✅ PASS (verified by existing integration tests D05/D06).

**Server — `src/Chat.Server.Infrastructure/EfGroupRepository.cs` `ListActiveGroupsAsync` (line 1432):** Round 7 group-hide parity filter present (two-step, translatable form). ✅ PASS (DG01–DG03).

**Client — `src/Chat.Client.Infrastructure/TlsChatConnection.cs`:**
- `HideConversationAsync` (line 434): sends `conversations.hide` via `SendProfileRequestAsync` with the correct `ConversationId` and awaits the correlated response. ✅ PASS (send side).
- `SendProfileRequestAsync` (line 989): registers a `TaskCompletionSource` under a fresh GUID `RequestId`, 15 s timeout. ✅ PASS.
- **`ReceiveLoopAsync` correlation whitelist (lines 1113–1140): ❌ FAIL — `MessageTypes.ConversationsHideResult` was MISSING.** Every other profile response type was whitelisted (`ConversationsListResult`, `GroupsManagementResult`, `FileTokenResult`, …), so `conversations.hide_result` fell through to `MessageReceived?.Invoke(message)` and the pending waiter was never completed.

**Client UI — `ConversationView.DeleteConversationButton_Click` (line 782):** awaits `HideConversationAsync`; on success raises `ConversationHidden`. With the correlation bug, the await throws `TimeoutException` → catch shows "Không xóa được cuộc trò chuyện" → `ConversationHidden` never fires. ❌ FAIL (consequence of stage 3).

**Client UI — `ChatWindow.OnConversationHidden` (line 745):** `ShowEmptyState()` + `RefreshSidebarAsync()` — correct, but never reached. Subscription at line 114 is correct. ✅ PASS (unreachable due to upstream failure).

**Refresh race — `ChatWindow.RefreshSidebarAsync`/`LoadFriendsAsync`/`LoadGroupsAsync` (lines 513–640):** `_sidebarRefreshGeneration` guard correct; stale responses discarded. ✅ PASS. Note: the sidebar lists are rebuilt from `friends.list` + `groups.list` (NOT from `conversations.list`), and the server list APIs already filter hidden conversations — so once the hide succeeds client-side, no refresh can reinsert the row.

## 5. Server response evidence
Server log (user-provided): `UPDATE public.conversation_hides SET hidden_at = @p0 ...` followed by `ConversationsHideHandler: "User imb hid conversation 13."` — the handler reached its final `SendResult(..., success: true, ...)` path, which sends `conversations.hide_result` with the echoed `RequestId`. **PASS.**

## 6. Database evidence
The logged `UPDATE conversation_hides` proves the hide row was persisted (upsert path). **PASS** (log-level evidence; no direct DB query was run — the user's log is conclusive and the task forbids touching the user's conversation 13).

## 7. List API response evidence
`ListPrivateConversationsAsync` hide filter verified by source inspection + existing integration tests (`D05_HiddenConversation_OmittedFromCallerList`, `D06_NewMessageAfterHide_CausesReappearance`, `DG01/DG02` for groups). The list API correctly excludes a hidden conversation until a newer message arrives. **PASS** (NOT VERIFIED against live conversation 13 — isolated reproduction not run against a live DB in this session; see §15).

## 8. Client event evidence
Pre-fix: `HideConversationAsync` timed out (waiter never resolved) → `ConversationHidden` never raised. Post-fix: the loopback test proves the waiter resolves on `conversations.hide_result` with the matching `RequestId`. **FAIL → PASS after fix.**

## 9. UI collection evidence
`OnConversationHidden` → `ShowEmptyState()` clears `_activeConversationId` and shows the empty state; `RefreshSidebarAsync` rebuilds `_friends`/`_groups` from server lists that exclude hidden conversations. All on the UI thread (event raised from an awaited continuation on the dispatcher context). **PASS** (code-verified; GUI NOT VERIFIED — see §14).

## 10. Root cause
`TlsChatConnection.ReceiveLoopAsync` whitelists response types for the `_pendingProfile` correlation map, and **`conversations.hide_result` was omitted**. The server's success response was therefore dispatched to `MessageReceived` (no subscriber acts on it), the pending `TaskCompletionSource` never completed, and `HideConversationAsync` threw `TimeoutException` after 15 s. The client treated a committed, successful hide as a failure: no `ConversationHidden`, no workspace clear, no sidebar refresh — while the server-side hide was already persisted. On the next manual refresh the conversation disappeared (server filter), but the immediate post-hide flow was broken, matching "delete still does not work".

## 11. Exact fix
One-line whitelist addition in `src/Chat.Client.Infrastructure/TlsChatConnection.cs` (receive loop):

```csharp
message.Type == MessageTypes.FileTokenResult ||
// DEL-fix: conversations.hide_result joins the same map. ...
message.Type == MessageTypes.ConversationsHideResult)
```

No server change, no protocol change, no UI change needed — the entire downstream flow (`ConversationHidden` → `ShowEmptyState` → `RefreshSidebarAsync`) was already correct and simply never executed.

## 12. Files changed
| File | Change |
|---|---|
| `src/Chat.Client.Infrastructure/TlsChatConnection.cs` | Add `ConversationsHideResult` to the profile-response correlation whitelist (+8/−1) |
| `Tests/UnitTests/Chat.Client.Tests/TlsChatConnectionHideCorrelationTests.cs` | NEW — 2 TLS-loopback regression tests (DEL01) |

## 13. Targeted test results
New `TlsChatConnectionHideCorrelationTests` (real TLS loopback, hard timeouts, full disposal):
1. `HideConversationAsync_ServerSuccessResult_IsCorrelated` — server echoes `conversations.hide_result` (success) with the request id → `HideConversationAsync` returns `Success=true, ErrorCode="ok"` (pre-fix: `TimeoutException`).
2. `HideConversationAsync_ServerFailureResult_IsCorrelated` — failure result also correlates (`Success=false, ErrorCode="not_found"`).

Commands and results:
```
dotnet test ... --filter FullyQualifiedName~TlsChatConnectionHideCorrelationTests
  → Passed! Failed: 0, Passed: 2, Total: 2 (729 ms)
dotnet test Tests/UnitTests/Chat.Client.Tests/Chat.Client.Tests.csproj --no-build
  → Passed! Failed: 0, Passed: 109, Skipped: 0, Total: 109 (40 s)
dotnet build src/Chat.Client.Wpf/Chat.Client.Wpf.csproj -p:EnableWindowsTargeting=true
  → Build succeeded. 0 Warning(s), 0 Error(s)
```
(Targeted tests only, per the single-issue rule; no full regression run. Server suites untouched — no server code changed.)

## 14. GUI verification status
**GUI NOT VERIFIED.** The WPF UI was not exercised in this session. The fix is verified at the transport seam (real TLS loopback) + full client suite + clean build. Visual confirmation (delete → workspace clears → row gone → other participant unaffected → new message reappears) still requires a live GUI run.

## 15. Remaining risks
- GUI NOT VERIFIED (above); the §9 reproduction checklist (steps 1–14, PRIVATE and GROUP) should be executed in a live session.
- The §7 list-API evidence is source + existing integration tests, not a fresh live-DB run against an isolated conversation (the task's isolated-reproduction steps were not executed against `securechat_test` in this session).
- DEL02–DEL12 are covered indirectly: DEL01 directly (new tests); DEL05/DEL06/DEL09 by the server list filters + generation guard (source-verified, existing integration tests); DEL07/DEL08 by D02/D06/DG01/DG02; DEL11/DEL12 by the handler's membership check and per-user hide semantics (existing tests). DEL03/DEL04/DEL10 remain GUI-verification items.
- Pre-existing behavior preserved: hide is per-user, idempotent, never touches history/attachments/other participants.

## 16. Final HEAD
| Commit | File |
|---|---|
| `a24504a` | `src/Chat.Client.Infrastructure/TlsChatConnection.cs` |
| `ea089d7` | `Tests/UnitTests/Chat.Client.Tests/TlsChatConnectionHideCorrelationTests.cs` |
| (this report) | `AgentReport/POST_M6_DELETE_CONVERSATION_ROOT_CAUSE_FIX.md` |

Final HEAD after the report commit — see `git log` (branch `debug`, nothing pushed, no merges).
