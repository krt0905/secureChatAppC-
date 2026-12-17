# M-DBG REPORT: Group response routing fix (whitelist)

**Branch:** `debug` · **Initial HEAD:** `3dfc427` · **Final HEAD:** `e66291f`
**Mode:** Focused implementation (P0) — response-routing defect in `TlsChatConnection.ReceiveLoopAsync`.

## 1. Initial HEAD
`3dfc427fd3e1dc067ae0eee8cb383c784642f0d9` ("Show created group immediately with saved name"), branch `debug`.

## 2. Files changed
| File | Change | Commit |
|---|---|---|
| `src/Chat.Client.Infrastructure/TlsChatConnection.cs` | +22 / −1 — added 4 missing response types to the pending-response whitelist | `699b22b` |
| `Tests/UnitTests/Chat.Client.Tests/TlsChatConnectionGroupResponseRoutingTests.cs` | +680 — new targeted regression tests (R01–R10) | `48da29e` |
| `AgentReport/DIAG_GROUP_VISIBILITY_WHITELIST.md` | +61 — diagnostic report (from the previous reproduce-only task) | `e66291f` |

Each file committed separately (one file per commit, explicit `git add <path>`).

## 3. Exact response-routing fix
In `ReceiveLoopAsync` (`src/Chat.Client.Infrastructure/TlsChatConnection.cs`, pending-response whitelist if-chain, after the existing `ConversationsHideResult` DEL-fix entry), added:

- `MessageTypes.GroupsListResult` (`groups.list_result`)
- `MessageTypes.GroupsMembersResult` (`groups.members_result`)
- `MessageTypes.GroupsAddMemberResult` (`groups.add_member_result`)
- `MessageTypes.PrivateUnreadCountResult` (`private.unread_count_result` — shared response type for `private.mark_read` and `private.unread_count_get`)

These now route into `_pendingProfile` keyed by `message.RequestId` (`profileWaiter.TrySetResult(message)`), exactly like the existing whitelisted types. Nothing else changed: RequestId correlation, waiter lifecycle (`TryAdd`/`TryRemove` in `finally`), 15 s `WaitAsync` timeout, cancellation handling, deserialization (`GetPayload<T>` at each call site) and all existing response types are untouched.

**Push events preserved:** `groups.received`, `private.received`, `groups.event` remain NOT whitelisted and continue to reach `MessageReceived` (verified by test R06–R08). A comment block in the code documents both the fix and this exclusion.

## 4. Response-routing audit (request → result vs whitelist)
All 38 `SendProfileRequestAsync` call sites were enumerated and mapped to their response types:

| Request type(s) | Response type | Whitelisted before fix |
|---|---|---|
| `users.get_profile`, `users.update_profile` | `users.profile_result` | ✅ |
| `users.search` | `users.search_result` | ✅ |
| `users.avatar_upload_token` / `users.avatar_download_token` | `users.avatar_token_result` | ✅ |
| `friends.request`, `friends.list_incoming`, `friends.list_outgoing`, `friends.respond`, `friends.remove` | `friends.result` | ✅ |
| `friends.list` | `friends.list_result` | ✅ |
| `blocks.add`, `blocks.remove`, `blocks.list` | `blocks.result` | ✅ |
| `private.send` | `private.result` | ✅ |
| `private.history_get` | `private.history_result` | ✅ |
| `conversations.list` | `conversations.list_result` | ✅ |
| `conversations.hide` | `conversations.hide_result` | ✅ (prior DEL-fix) |
| `groups.create` | `groups.create_result` | ✅ |
| `groups.invite`, `groups.list_invitations`, `groups.respond_invitation` | `groups.invitation_result` | ✅ |
| `groups.list_approvals`, `groups.review_invitation` | `groups.approval_result` | ✅ |
| `groups.send` | `groups.send_result` | ✅ |
| `groups.history_get` | `groups.history_result` | ✅ |
| `groups.leave`, `groups.remove_member`, `groups.set_role`, `groups.delete` | `groups.management_result` | ✅ |
| `file.upload_token`, `file.download_token` | `file.token_result` | ✅ |
| **`groups.list`** | **`groups.list_result`** | ❌ → fixed |
| **`groups.members`** | **`groups.members_result`** | ❌ → fixed |
| **`groups.add_member`** | **`groups.add_member_result`** | ❌ → fixed |
| **`private.mark_read`, `private.unread_count_get`** | **`private.unread_count_result`** | ❌ → fixed |

`auth.login` / `auth.logout` use the separate `_pendingAuth` map (`auth.result`) — unaffected. No additional missing response types were found; the four above were the complete set. No message contracts were changed.

## 5. Targeted test results
Command:
`dotnet test Tests\UnitTests\Chat.Client.Tests\Chat.Client.Tests.csproj --no-build --nologo --filter "FullyQualifiedName~TlsChatConnectionGroupResponseRoutingTests"`

**Result: Passed! — Failed: 0, Passed: 9, Skipped: 0, Total: 9 (17 s)**

| Requirement | Test | Status |
|---|---|---|
| R01 | `ListGroupsAsync_ServerSuccessResult_IsCorrelated` | ✅ |
| R02 | `ListGroupMembersAsync_ServerSuccessResult_IsCorrelated` | ✅ |
| R03 | `AddGroupMemberAsync_ServerSuccessResult_IsCorrelated` | ✅ |
| R04 | `GetUnreadCountAsync_ServerSuccessResult_IsCorrelated` + `MarkConversationReadAsync_ServerAck_IsCorrelated` | ✅ |
| R05 | `ListGroupsAsync_ResponseWithForeignRequestId_DoesNotCompleteWaiter` | ✅ |
| R06 | `UnsolicitedPushes_StillReachMessageReceived` (`groups.event`) | ✅ |
| R07 | same test (`groups.received`) | ✅ |
| R08 | same test (`private.received`) | ✅ |
| R09 | `ListGroupsAsync_NoServerResponse_TimesOut` | ✅ |
| R10 | `ConcurrentRequests_EachWaiterGetsItsOwnResponse` | ✅ |

Tests use a real TLS loopback (in-memory self-signed cert, ephemeral 127.0.0.1 port, fingerprint-pinned client); every read/write is timeout-bounded and all resources disposed — no database, per testing rules.

## 6. Build result
- `dotnet build src\Chat.Client.Infrastructure\Chat.Client.Infrastructure.csproj` → **Build succeeded**, 0 errors (4 pre-existing CS8602/CS8603 nullable warnings, unchanged by this fix).
- `dotnet build Tests\UnitTests\Chat.Client.Tests\Chat.Client.Tests.csproj` → **Build succeeded**, 0 errors (pre-existing NU1900 offline-NuGet and CS9124 warnings only).

## 7. Remaining risks
- **GUI not verified** — per task policy the user performs manual GUI testing. Expected outcome: groups list loads immediately for all members (imc/imb/alice123/ima), unread badges resolve without 15 s stalls, and the 1–2 minute sidebar delay disappears.
- The 15 s per-call timeout is unchanged; a genuinely unresponsive server still surfaces as `TimeoutException` (covered by R09).
- Unrelated working-tree changes were preserved and NOT committed: `ChatApp.sln` (user/external edit), `src/Chat.Client.Wpf/SearchWindow.xaml`, `src/Chat.Server.Infrastructure/EfUserProfileRepository.cs` (Task 1), plus untracked diagnostic artifacts (`Tests/ManualDiagnostics/`, `server_console.log`, `temp_*.sql`, `CODEBASE_EXPORT.md`, `build_log.txt`, `export-codebase.ps1`, `server-storage/`, `AgentReport/DIAG_GROUP_CREATION_SIDEBAR_NAMING.md`).
- Committer identity was auto-derived (`EXTERNAL Tran Vu Hong Hanh (ADECCO)`); no push performed.

## 8. Final HEAD
`e66291f31d1800aebb398085cd91cd4c6d9296f0`

Commits (in order):
1. `699b22b` — `src/Chat.Client.Infrastructure/TlsChatConnection.cs`
2. `48da29e` — `Tests/UnitTests/Chat.Client.Tests/TlsChatConnectionGroupResponseRoutingTests.cs`
3. `e66291f` — `AgentReport/DIAG_GROUP_VISIBILITY_WHITELIST.md`

**Not claimed: GUI VERIFIED. No merge, no push. Stopping here.**
