# M1-T4 Report — Server-side SessionManager

## Requirement
- **SRS AUTH-09 (P0)**: Server-side session management; one active session per account.
- **SDD §4**: SessionManager operations — Create, Validate, Revoke, Replace.
- **DECISION_OVERRIDES**: Server-side in-memory session; a new login **replaces** the old session instead of rejecting the second login.
- **M0 audit M1-T4 acceptance**: Second login succeeds; first connection is revoked and closed gracefully; unit tests cover replace, revoke-on-disconnect, thread-safety.

## Changed files
| File | Change |
|---|---|
| `Chat.Server/IChatSession.cs` | **New.** Transport-agnostic session abstraction (SAD §4: core depends on abstractions, not `TcpClient`/`SslStream`). |
| `Chat.Server/SessionManager.cs` | **New.** Thread-safe in-memory single-session registry (`ConcurrentDictionary`, OrdinalIgnoreCase). |
| `Chat.Server/ClientSession.cs` | Implements `IChatSession`; `Username` setter narrowed to `private set` + `BindUsername`. |
| `Chat.Server/ChatHub.cs` | Migrated to `IChatSession`; `TryJoin` now returns the replaced previous session instead of rejecting duplicates. |
| `Chat.Server/Handlers/AuthMessageHandler.cs` | Replace-on-login: revokes previous session (clear identity, notify, complete, dispose), removes `already_online` rejection. |
| `Chat.Server/ServerServiceConfig.cs` | Registers `SessionManager` as singleton. |
| `Chat.Server/server.cs` | Disconnect cleanup guarded by `SessionManager.IsActive` so a stale disconnect cannot evict a newer session. |
| `Chat.Server.Tests/FakeChatSession.cs` | **New.** In-memory `IChatSession` fake (no TLS, no PostgreSQL). |
| `Chat.Server.Tests/SessionManagerTests.cs` | **New.** 15 unit tests. |

## Implementation
1. **SessionManager** — `TryAdd` (new session), `Replace` (login; returns previous session; `AddOrUpdate` factory captures previous atomically), `Remove` (only when the session is still the registered one — stale-disconnect guard), `Get`, `IsActive`, `Count`. Case-insensitive usernames.
2. **Replace-on-login** — `ChatHub.TryJoin` registers the new session and returns the previous one. `AuthMessageHandler` revokes it: `ClearAuthenticated()` (old connection's `IsAuthenticated` → false, so `ChatMessageHandler`/`HistoryMessageHandler` reject with "Authentication required."), sends a system notification, `CompleteSending()`, `Dispose()`. Presence stays consistent: no offline broadcast on replace (account remains online under the new session); `presence.list` + `presence.changed online` sent as before.
3. **Disconnect** — `server.cs` finally block broadcasts offline only when `sessions.IsActive(session, username)` and `hub.Leave` succeeds, then removes from `SessionManager`.
4. **TLS unchanged** — handshake path and `ClientSession` TLS-required constructor invariant untouched.

## Build results
```
dotnet build ChatApp.sln -p:EnableWindowsTargeting=true --no-restore
→ Build succeeded. 0 Error(s)
```

## Tests
```
dotnet test Chat.Server.Tests/Chat.Server.Tests.csproj --no-build
→ Passed: 50, Failed: 0 (35 existing + 15 new)
dotnet test Chat.Protocol.Tests/Chat.Protocol.Test.csproj --no-build
→ Passed: 30, Failed: 0
```
New test coverage: TryAdd new/duplicate/invalid, Replace (no previous / with previous / same session / case-insensitive), Remove (active / stale-after-replace / unknown), IsActive, Get, concurrent Replace (16 contenders → exactly one active), concurrent Replace-vs-Remove race, revocation contract (cleared identity, still-authenticated replacement). All pure in-memory — no PostgreSQL, no TLS, no sockets.

## Commits
- `c34b47e` — Add server-side SessionManager with replace-on-login

## Remaining risks
- `ChatHub` and `SessionManager` are two registries kept consistent by call ordering in handlers/server; a future task could unify them behind `SessionManager` as the single source of truth.
- Replaced-session disposal is immediate; a client that had queued outbound frames loses them (acceptable for P0; graceful-close window could be added later).
- Loopback TLS handshake remains non-functional in this environment (pre-existing, diagnosed in M0); integration tests over real TLS are therefore not included — unit tests use fakes per testing rules.

## Not done (per instruction)
- M1-T5 not started.
