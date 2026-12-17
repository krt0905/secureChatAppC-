# DIAG: Added members cannot see a new group

**Branch:** `debug` @ `3dfc427` · **Mode:** Reproduce & inspect only — **no fix implemented**

## Environment
- Server: `.\run-dev.ps1 -SkipBuild` (earlier full run failed on a locked DLL), console captured to `server_console.log` (repo root).
- DB: PostgreSQL `securechat_dev` @ localhost:5432 (read-only SQL inspection).
- Test accounts (user-approved): `ima`/`ima123456789`, `imc`/`imc123456789`; controls: `imb`, `alice123`.
- Test group: `diag-imc-vis` — **ConversationId 34**, created 2026-12-17 11:52:52+07, members: ima (ADMIN), alice123/imb/imc (MEMBER). Verified via SQL: imc is a member with `left_at NULL`, no hide rows.

## Reproduction results

| Step | ima (creator) | imc (added member) | imb / alice123 (controls) |
|---|---|---|---|
| Baseline groups list | OK | 0 groups | — |
| Immediately after create | Group visible (via create-ACK merge, Task-3 fix) | **Never appeared** | — |
| After manual refresh | Visible | **Still missing** | — |
| After fresh relogin | **Fails** with `"Không tải được danh sách nhóm."` | **Fails** with same error | Fail identically |
| Friends list | Loads | Loads | Loads |

## First failing stage — PROVEN

**The client's receive whitelist in `TlsChatConnection.ReceiveLoopAsync` (`src/Chat.Client.Infrastructure/TlsChatConnection.cs`, ~lines 1131–1170) does not include `MessageTypes.GroupsListResult`.**

Proof:
- Server log at 13:02:51: `info: Chat.Server.Handlers.GroupsListHandler[0] User imc listed 9 group(s).` — the server handled `groups.list` successfully and sent the result.
- Client harness (protocol-level, same code path as the WPF client) threw:
  `System.TimeoutException: The operation has timed out. at ...SendProfileRequestAsync(...Line 1010) at ...ListGroupsAsync(...Line 493)` — the pending waiter never resolves because the response type falls through the whitelist to `MessageReceived`.
- Whitelist enumeration confirms `GroupsListResult` count = **0**; contrast: `FriendsListResult` (line 1136) and `ConversationsListResult` (line 1140) **are** whitelisted — which is exactly why the friends list loads but groups error out.
- In-repo precedent: the `DEL-fix` comment at ~line 1160 documents the identical bug class previously fixed for `ConversationsHideResult`.

Also missing from the whitelist (same bug class): `GroupsMembersResult`, `GroupsAddMemberResult`, `PrivateUnreadCountResult`.

## The 1–2 minute delay — PROVEN by code, exact count hypothesis

`RefreshSidebarAsync` (`ChatWindow.xaml.cs` 571–575) sequentially awaits `LoadFriendsAsync` then `LoadGroupsAsync`. Each non-whitelisted call burns a 15 s timeout:
- `LoadFriendsAsync` → per-friend `GetUnreadCountAsync` (`PrivateUnreadCountResult` missing → 15 s each),
- `LoadGroupsAsync` → `ListGroupsAsync` (15 s) + per-group unread badges (15 s each).

Stacked sequential 15 s timeouts = the observed 1–2 minute delay before **both** the friends list appears **and** the groups error shows. This matches the user's timing observation exactly.

## Why the creator initially saw the group

The Task-3 fix (`OpenCreatedGroupAsync`) merges the create-ACK row into `_groups` immediately without calling `groups.list`. After relogin, the normal load path always calls `groups.list` → same timeout → same error (user-confirmed).

## Why imc never saw the group

**Not** a server-side problem: DB shows imc is an active member of group 34, and the server lists 9 groups for imc. The client simply never receives the result. The post-commit `groups.event` push (`GroupsCreateHandler` + `GroupEventPublisher`) does fire and triggers `RefreshSidebarAsync` — but that refresh also calls `groups.list`, which times out, so the push cannot help.

## Smallest candidate fix (NOT implemented, per task scope)

Add the four missing entries to the whitelist if-chain in `ReceiveLoopAsync` (~1131–1170 of `TlsChatConnection.cs`), mirroring the existing `ConversationsHideResult` DEL-fix:
`MessageTypes.GroupsListResult`, `GroupsMembersResult`, `GroupsAddMemberResult`, `PrivateUnreadCountResult`.
Risk: minimal — same pattern as the prior fix. Note: `groups.received`, `private.received`, `groups.event` must stay **out** of the whitelist (they are unsolicited pushes handled via `MessageReceived` at `ChatWindow.xaml.cs` 263/298).

## Artifacts
- Diagnostic harness: `Tests/ManualDiagnostics/` (untracked, diagnostic-only).
- Temp SQL: `temp_accounts.sql`, `temp_newgroup.sql`, `temp_imc.sql` (untracked).
- Server log: `server_console.log` (repo root).

**No fix was implemented. Stopping here per task scope.**
