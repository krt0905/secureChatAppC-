# M3-T1 Report — Logout Implementation

**Status:** COMPLETE
**Date:** 2026-12-05
**Branch:** `userGUIdev`

---

## 1. Requirement IDs and touchpoints

| Requirement | Source | Touchpoints |
|---|---|---|
| AUTH-03 Logout (P0) | `docs/SRS.md` | Protocol, server handler, client transport, WPF UI |
| AUTH-09 Session replacement | `docs/SRS.md` | `ChatHub.TryJoin` fix, logout stale-session guard |
| LogoutAsync | `docs/SDD.md` §AuthenticationService | `LogoutMessageHandler` |

## 2. Implementation

### 2.1 Protocol (`src/Chat.Protocol/MessageTypes.cs`)
- Added `AuthLogout = "auth.logout"` constant. Logout responses reuse the existing `auth.result` envelope (same shape as login/register results), so no new wire type is needed.

### 2.2 Server (`src/Chat.Server/Handlers/LogoutMessageHandler.cs` — new)
- Requires an authenticated session; unauthenticated requests get an `error` envelope ("Authentication required.") with the original RequestId echoed.
- Clears the bound identity **first** (fail-closed: the connection can no longer perform authenticated operations even if dictionary updates race).
- Removes the session from `ChatHub` and `SessionManager` — both removals are reference-equality guarded, so a **stale session can never revoke a newer replacement session**.
- Broadcasts `presence.changed {username, online=false}` only when the hub removal actually happened (presence stays consistent).
- Replies `auth.result {success=true, code="logged_out", username}` with the request's RequestId.
- The transport connection stays open after logout; the client may log in again on the same connection.
- `ResolveSession` made `protected virtual` (justified seam: the handler only needs an `IChatSession` reference for dictionary bookkeeping; testing rules require in-memory fakes).

### 2.3 Server DI (`src/Chat.Server/ServerServiceConfig.cs`)
- Registered `LogoutMessageHandler` as singleton + `IMessageHandler`.

### 2.4 Bug fix: `ChatHub.TryJoin` (`src/Chat.Server/ChatHub.cs`)
**Pre-existing bug found during this task:** `TryJoin` used `ConcurrentDictionary.AddOrUpdate`'s return value (the *new* session) as the "previous" session, so `ReferenceEquals(previous, session)` was always true and **session replacement revocation never fired** — a second login left the old connection fully authenticated. Fixed with the closure-capture pattern (same as `SessionManager.Replace`), which is atomic under the dictionary's internal lock.

### 2.5 Client transport (`src/Chat.Client.Core/IChatTransport.cs`, `src/Chat.Client.Infrastructure/TlsChatConnection.cs`)
- Added `Task<AuthResponse> LogoutAsync(CancellationToken)` to the interface.
- `TlsChatConnection.LogoutAsync` reuses `SendAuthRequestAsync` (the pending-waiter map): the waiter is registered under a locally generated `requestId` and the outgoing envelope carries the **same** id (server echoes envelope RequestId in `auth.result` — the correlation invariant from M2).

### 2.6 WPF (`src/Chat.Client.Wpf/`)
- `ChatWindow.xaml`: added "Đăng xuất" button (AutomationId `LogoutButton`) docked at the bottom of the sidebar.
- `ChatWindow.xaml.cs`: `LogoutButton_Click` sends `auth.logout`, awaits the correlated result (15 s), shows an error inline on failure; on success calls `ReturnToLoginAsync` which unsubscribes events, hands the still-open connection to a new `MainWindow` via `AdoptConnection`, and closes the chat window. Connection-loss during logout still returns to login (server cleans up on disconnect).
- `MainWindow.xaml.cs`: new `AdoptConnection(IChatTransport)` — accepts the returned connection so the user can log in again without a new TLS handshake; shows "Đã đăng xuất" status.

## 3. Preserved behavior (verified by full test suite)

- Register/Login: unchanged (30 protocol + existing auth handler tests green).
- TLS validation and dev pinning: unchanged (`TlsChatConnection` handshake path untouched; pinning tests green).
- Session replacement: now actually works (bug fix §2.4) — replacement tests green.
- Global Chat / Message History: handlers untouched; all existing tests green.

## 4. Files changed and commits (one file per commit)

| Commit | File |
|---|---|
| `0e4b25b` | `src/Chat.Protocol/MessageTypes.cs` |
| `9426bf1` | `src/Chat.Server/Handlers/LogoutMessageHandler.cs` (new) |
| `da2a554` | `src/Chat.Server/ServerServiceConfig.cs` |
| `bc8c1e8` | `src/Chat.Server/ChatHub.cs` |
| `bfcce3e` | `src/Chat.Client.Core/IChatTransport.cs` |
| `e481090` | `src/Chat.Client.Infrastructure/TlsChatConnection.cs` |
| `3794433` | `src/Chat.Client.Wpf/ChatWindow.xaml` |
| `98ac48a` | `src/Chat.Client.Wpf/ChatWindow.xaml.cs` |
| `32ce9b5` | `src/Chat.Client.Wpf/MainWindow.xaml.cs` |
| `5e92dcc` | `Tests/UnitTests/Chat.Client.Tests/FakeChatTransport.cs` |
| `858f09d` | `Tests/UnitTests/Chat.Client.Tests/TlsChatConnectionAuthCorrelationTests.cs` |
| `88ec9b7` | `Tests/IntegrationTests/Chat.Server.Tests/LogoutMessageHandlerTests.cs` (new) |

Note: `AGENTS.md` was modified by the user (replaced with Secure Boot Agent Rules) during this task; it was deliberately **not** committed with M3-T1 changes and left unstaged.

## 5. Build & test results

Build: `dotnet build ChatApp.sln -p:EnableWindowsTargeting=true` → **0 errors** (NU1900 warnings are NuGet network noise).

| Suite | Command | Result |
|---|---|---|
| Protocol | `dotnet test Tests/UnitTests/Chat.Protocol.Tests/Chat.Protocol.Test.csproj` | **30/30 passed** |
| Client | `dotnet test Tests/UnitTests/Chat.Client.Tests/Chat.Client.Tests.csproj` | **34/34 passed** (incl. 2 new TLS logout correlation tests) |
| Server | `dotnet test Tests/IntegrationTests/Chat.Server.Tests/Chat.Server.Tests.csproj` | **152/152 passed** (incl. 13 new logout tests) |
| **Total** | | **216/216** |

### New test coverage (15 tests)

Server (`LogoutMessageHandlerTests`, in-memory fakes — no sockets/DB per testing rules):
1. `Logout_AuthenticatedSession_SendsLoggedOutResult` — successful logout result shape.
2. `Logout_AuthenticatedSession_ClearsIdentity` — auth state cleared.
3. `Logout_Unauthenticated_SendsError` — unauthenticated logout rejected.
4. `Logout_RepeatedLogout_SecondIsRejected` — repeated logout rejected.
5. `Logout_SessionInvalidated_ProtectedRequestsRejected` — `chat.send` after logout gets `error`.
6. `Logout_RemovesSessionFromHub_AndBroadcastsOffline` — hub removal + presence.
7. `Logout_BroadcastsOfflineToOtherSessions` — other users receive `presence.changed {online=false}`.
8. `Logout_StaleSession_DoesNotRevokeNewerSession` — stale session cannot revoke replacement.
9. `Logout_StaleSession_PresenceStaysOnline` — no offline broadcast when replacement active.
10. `Logout_RemovesSessionFromSessionManager` — SessionManager cleanup.
11. `Logout_StaleSession_SessionManagerKeepsNewerSession` — replacement survives stale logout.
12. `Logout_EchoesRequestId` — RequestId correlation in success result.
13. `Logout_Unauthenticated_EchoesRequestIdInError` — RequestId correlation in error.

Client (`TlsChatConnectionAuthCorrelationTests`, real TLS loopback):
14. `LogoutAsync_ServerEchoesRequestId_ReturnsResponse` — end-to-end correlation over TLS.
15. `LogoutAsync_MismatchedRequestId_TimesOut` — mismatched id does not complete the waiter.

## 6. Remaining risks

1. **No end-to-end WPF manual smoke test yet** — logout was verified by handler tests and TLS loopback tests; a manual UI run (login → send → logout → re-login) is recommended before M3 freeze.
2. **Connection reuse after logout**: the client hands the still-open connection back to `MainWindow`. If the server later closes idle connections, `GetConnectionAsync` already handles reconnection, but this path is untested in the UI.
3. **`FakeChatTransport` logout is simulated** — it does not enforce server-side session semantics; noted as an existing gap (same as auth).
4. **Unknown-type fallthrough**: `server.cs` sends nothing for unknown message types; logout is now a registered type so this does not affect it, but the dispatcher fallback remains silent for genuinely unknown types (pre-existing).
5. **`AGENTS.md` was replaced by the user** with different content (Secure Boot rules) — the SecureChat-specific rules (one-file-per-commit, testing rules) now live only in `.agents/skills/*/SKILL.md`. Flagging in case this was unintentional.

## 7. Next step

Awaiting review. **M3-T2 not started** per instruction.
