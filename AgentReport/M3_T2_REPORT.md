# M3-T2 Report — Session Consistency Review and Login Rate Limiting

**Milestone:** M3 — Task 2
**Date:** 2026-12-05
**Branch:** `userGUIdev`
**Scope:** Part A (session consistency review + fixes) and Part B (server-side login rate limiting). M3-T3 not started; M3 not frozen.

---

## 1. Part A — Session Consistency Findings

### 1.1 Why logout logged `hub=True, sessions=False`

`AuthMessageHandler` (pre-M3-T2) registered a successful login **only** in the `ChatHub` (`_hub.TryJoin`) and never in the `SessionManager`. `LogoutMessageHandler` removes the session from both registries, so the hub removal succeeded while the SessionManager removal found nothing — producing `hub=True, sessions=False` on every logout.

### 1.2 Was SessionManager correctly updated during login? — **No (bug)**

This was a real defect, not just a log artifact. The disconnect cleanup in `server.cs` (finally block) publishes `presence.changed {online=false}` only when `sessions.IsActive(session, username)` is true. Since login never populated the SessionManager:

- An unexpected disconnect of an authenticated session **never** published offline presence.
- The stale session lingered in the SessionManager's view of the world (empty in practice), making `SessionManager` dead weight on the login path.

### 1.3 Fix

`AuthMessageHandler.HandleAsync` now calls `_sessions.Replace(session, canonicalUsername)` right after `_hub.TryJoin`, so both registries agree. `Replace` is reference-equality guarded (same closure-capture pattern as `ChatHub.TryJoin`), so a stale disconnect can never evict a newer replacement session.

### 1.4 Invariants verified (all now hold)

| Invariant | Status | Evidence |
|---|---|---|
| One active session per account | ✅ | `Login_Replacement_RevokesOldSession_AndKeepsNewInSessionManager` (`_sessions.Count == 1`) |
| New login replaces old session | ✅ | Old session identity cleared, disposed, notified; new session active in hub + SessionManager |
| Logout revokes the active session | ✅ | `Login_ThenLogout_SessionRemovedFromBothRegistries` — after the fix, logout removes from **both** registries (the old `hub=True, sessions=False` asymmetry is gone) |
| Stale disconnect cannot revoke a newer session | ✅ | `Login_Replacement_StaleDisconnect_CannotRevokeNewSession` + existing `Logout_StaleSession_*` tests |
| Presence remains consistent | ✅ | `Login_PresenceList_ContainsAllAuthenticatedUsers` (two accounts listed); replacement emits no offline broadcast; disconnect cleanup now works because SessionManager is populated |

### 1.5 Presence list with two different authenticated accounts

Verified at handler level: alice logs in through `AuthMessageHandler`, bob joins the hub as a second distinct account, then a third login receives `presence.list` containing **both** `alice` and `bob` (`Login_PresenceList_ContainsAllAuthenticatedUsers`). The M3-T1 final verification had already demonstrated presence end-to-end over live TLS with the WPF client; the earlier "0 users" reading there was a UI-automation timing artifact, not a server defect.

---

## 2. Part B — Login Rate Limiting Implementation

### 2.1 Policy (as specified)

- **Max 5 failed login attempts** per username inside a **rolling 15-minute window**.
- Reaching the threshold → **temporary lockout of 15 minutes**.
- **Third lockout escalates to 24 hours**; every subsequent lockout is also 24 hours.
- **No permanent lockout** — lockouts always expire.

### 2.2 Design

New `src/Chat.Server/LoginRateLimiter.cs` (singleton in DI):

- **Thread-safe**: state in a `ConcurrentDictionary<string, Entry>` with immutable `Entry` records replaced atomically via `AddOrUpdate` (closure-capture pattern, same as `SessionManager.Replace` / `ChatHub.TryJoin`). Idle entries are pruned with reference-equality-guarded removal so a flood of bogus usernames cannot grow the dictionary without bound.
- **No user enumeration**: keyed by trimmed username, case-insensitive; unknown usernames are limited exactly like existing ones (`Login_UnknownUsername_LimitedSameAsExisting`). The `rate_limited` response carries no username field.
- **Checked before any credential work**: `GetRemainingLock` is consulted before password hashing or any database access, so lockouts also blunt online password-guessing cost.
- **Success clears the counter**: `RecordSuccess` on successful login resets failed attempts (but does not lift an active lock — a locked account cannot reach a successful login through the normal flow anyway).
- **Failures while locked are ignored** so an attacker cannot extend an active lock.
- **Injectable clock** (`Func<DateTimeOffset>`) — window/lockout behavior is tested deterministically without real waiting.
- **In-memory only**: counters reset on server restart. Deliberate trade-off — no database schema change was authorized for M3-T2.

### 2.3 Handler integration (`AuthMessageHandler`)

- Locked username → `auth.result { success=false, code="rate_limited", message="Too many failed login attempts. Try again later." }` with the original `RequestId` echoed.
- Failed login → `RecordFailure(username)` before the (unchanged) `invalid_credentials` response.
- Successful login → `RecordSuccess(canonicalUsername)`.
- Password hashing, 2FA, account recovery: **untouched** (requirements 7–8).

### 2.4 Requirements compliance

| Requirement | Status |
|---|---|
| Rate limiting on the server | ✅ `LoginRateLimiter` + handler integration |
| No client-side counters | ✅ purely server-side |
| Do not expose whether a username exists | ✅ same limiting + identical response for unknown users; no username in rejection payload |
| Thread-safe implementation | ✅ concurrent tests (`ConcurrentFailures_LockExactlyAtThreshold`, `ConcurrentSuccessAndFailure_NeverThrows`) |
| Successful login clears counter | ✅ `Login_Success_ClearsFailedAttemptCounter` |
| Consistent `RATE_LIMITED` error | ✅ `code="rate_limited"` on every rejection |
| No password-hashing changes | ✅ `PasswordHasher` untouched |
| No 2FA / account recovery | ✅ not implemented |

---

## 3. Testing

### 3.1 New tests (25)

**`LoginRateLimiterTests` (16)** — threshold/window/lockout-expiration, escalation to 24 h on the third lockout, fourth lockout still temporary, success clears counter, success does not lift an active lock, unknown/trimmed/case-insensitive usernames, empty username ignored, independent accounts, two concurrency tests.

**`AuthRateLimitAndSessionTests` (9)** —
- Part B: below-threshold still validates credentials; threshold reached → `rate_limited` (RequestId echoed, no username in payload); unknown username limited same as existing; success clears counter.
- Part A: login registers session in SessionManager; replacement revokes old session and keeps exactly one active session in both registries; stale disconnect cannot revoke the newer session; login→logout removes from both registries; presence list contains two different authenticated accounts.

### 3.2 Required scenario coverage

| Scenario | Covered by |
|---|---|
| Successful login | `Login_Success_RegistersSessionInSessionManager`, `Login_Success_ClearsFailedAttemptCounter` |
| Failed login attempts | `Login_BelowThreshold_StillValidatesCredentials`, limiter unit tests |
| Threshold reached | `Login_ThresholdReached_ReturnsRateLimited`, `ReachingThreshold_LocksFor15Minutes` |
| Window expiration | `WindowExpiration_ClearsOldFailures`, `FailuresOutsideWindow_DoNotAccumulate`, `LockoutExpires_After15Minutes` |
| Concurrent attempts | `ConcurrentFailures_LockExactlyAtThreshold`, `ConcurrentSuccessAndFailure_NeverThrows`, `ConcurrentReplace_LeavesExactlyOneActiveSession` (existing) |
| Session replacement | `Login_Replacement_RevokesOldSession_AndKeepsNewInSessionManager`, `Login_Replacement_StaleDisconnect_CannotRevokeNewSession` |
| Logout | `Login_ThenLogout_SessionRemovedFromBothRegistries` + 13 existing `LogoutMessageHandlerTests` |
| Presence consistency | `Login_PresenceList_ContainsAllAuthenticatedUsers`, `Logout_BroadcastsOfflineToOtherSessions`, `Logout_StaleSession_PresenceStaysOnline` |

### 3.3 Build / test results

```
dotnet build ChatApp.sln -p:EnableWindowsTargeting=true
→ Build succeeded. 0 Error(s)   (NU1900 NuGet network warnings only, ignorable)

dotnet test Tests/UnitTests/Chat.Protocol.Tests/...      → Passed! 30,  Failed 0
dotnet test Tests/UnitTests/Chat.Client.Tests/...        → Passed! 34,  Failed 0
dotnet test Tests/IntegrationTests/Chat.Server.Tests/... → Passed! 177, Failed 0
Total: 241/241 passing (was 216 before M3-T2; +25 new tests)
```

---

## 4. Files Changed and Commits

| Commit | File |
|---|---|
| `242d121` | src/Chat.Server/LoginRateLimiter.cs (new) |
| `880f196` | src/Chat.Server/Handlers/AuthMessageHandler.cs |
| `1290393` | src/Chat.Server/ServerServiceConfig.cs |
| `e212cfe` | Tests/IntegrationTests/Chat.Server.Tests/MessageHandlerTests.cs |
| `818e66b` | Tests/IntegrationTests/Chat.Server.Tests/LoginRateLimiterTests.cs (new) |
| `b54d0aa` | Tests/IntegrationTests/Chat.Server.Tests/AuthRateLimitAndSessionTests.cs (new) |
| (this commit) | AgentReport/M3_T2_REPORT.md |

Each commit contains exactly one file; staged diff verified before every commit; nothing pushed.

---

## 5. Remaining Risks

1. **In-memory rate-limit state** — a server restart clears all counters and lockouts. Persistent (DB-backed) limiting would require a schema change, which was out of scope.
2. **Per-username keying only** — an attacker rotating across many usernames is not throttled (no per-IP dimension). Adding IP-based limiting would need proxy-aware client-IP plumbing.
3. **Lockout escalation counter never decays** — `LockoutCount` persists for the process lifetime, so an account that was brute-forced months ago still escalates straight to 24 h on its next threshold breach. A decay policy (e.g. reset after N days clean) could be added later.
4. **`ResolveSession` seam widened** — `AuthMessageHandler` is no longer `sealed` and `ResolveSession` is now `protected virtual` (mirrors the existing `LogoutMessageHandler` seam). No production behavior change; noted for reviewers.
5. **Live end-to-end rate-limit demo not run** — verification is at unit/handler level with an injectable clock; a manual WPF demo of the lockout message was not part of this task's test matrix.

---

## 6. Scope Compliance

- ✅ Only `securechat_test`-related code paths touched; no schema or connection-string changes.
- ✅ TLS certificate validation untouched.
- ✅ One file per commit; short English messages; no push.
- ⏸ M3-T3 **not** started; M3 **not** frozen.
