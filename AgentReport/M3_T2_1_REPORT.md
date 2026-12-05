# M3-T2.1 Report — Simplify Login Rate Limiting

**Task:** M3-T2.1 — Simplify Login Rate Limiting (correction to M3-T2 Part B before closing M3-T2)
**Branch:** `userGUIdev`
**Date:** 2026-12-05

## 1. Requirement

Approved policy (user instruction, verbatim):

- Maximum **5 failed login attempts**.
- Rolling window: **15 minutes**.
- Fixed lockout duration: **15 minutes**.
- **No escalation** to 24 hours. **No permanent account lockout.**

## 2. Existing-code touchpoints

- `src/Chat.Server/LoginRateLimiter.cs` — contained escalating lockout logic from M3-T2 (`LockoutsBeforeDayLock`, `ExtendedLockoutDuration`, `LockoutCount` on the internal `Entry` record).
- `Tests/IntegrationTests/Chat.Server.Tests/LoginRateLimiterTests.cs` — contained escalation tests (`ThirdLockout_EscalatesTo24Hours`, `FourthLockout_StillTemporary_24Hours`).

## 3. Change plan and implementation

### `src/Chat.Server/LoginRateLimiter.cs`

- Removed `LockoutsBeforeDayLock` constant, `ExtendedLockoutDuration` constant, and `LockoutCount` field from the internal `Entry` record.
- Policy constants now: `MaxFailedAttempts = 5`, `FailureWindow = 15 min`, `LockoutDuration = 15 min`.
- Policy doc comment updated to the M3-T2.1 simplified policy.
- Behavior preserved: thread safety (`ConcurrentDictionary` + `AddOrUpdate`), username normalization (trim + case-insensitive), server-side enforcement, no username enumeration, successful login resets failed attempts, failures during an active lockout do not extend it, injectable clock.
- Note: when a lockout triggers, the failure list is cleared (`Entry(Array.Empty, lockedUntil)`), so after lockout expiry the counter always starts fresh.

### `Tests/IntegrationTests/Chat.Server.Tests/LoginRateLimiterTests.cs`

- Removed the two escalation tests.
- Added 4 regression tests for the fixed-lockout policy:
  1. `RepeatedLockouts_AlwaysFixed15Minutes_NoEscalation` — 5 consecutive lockout cycles, remaining lock is always exactly `LockoutDuration`.
  2. `LockoutExpiration_CounterStartsFresh_SingleFailureDoesNotRelock` — after lockout expiry the counter is fresh: one new failure does not re-lock; a full new run of 5 is required.
  3. `LockoutExpiration_AfterWindowExpires_RequiresFullNewRun` — 4 failures after expiry do not lock; the 5th does.
  4. `NoEscalation_AfterManyLockouts_StillTemporary` — 10 consecutive lockout cycles, never permanent.
- Retained all 15 existing tests (threshold, window, success-reset, normalization, concurrency, independence).

## 4. Explicitly untouched

`PasswordHasher`, authentication protocol messages, `SessionManager`, database schema, TLS behavior — no changes.

## 5. Build and test evidence

| Command | Result |
|---|---|
| `dotnet build ChatApp.sln -p:EnableWindowsTargeting=true` | Build succeeded, 0 errors |
| `dotnet test Tests/UnitTests/Chat.Protocol.Tests/Chat.Protocol.Test.csproj` | Passed 30 / 30 |
| `dotnet test Tests/UnitTests/Chat.Client.Tests/Chat.Client.Tests.csproj` | Passed 34 / 34 |
| `dotnet test Tests/IntegrationTests/Chat.Server.Tests/Chat.Server.Tests.csproj` | Passed 179 / 179 |

**Total: 243 / 243 tests pass.**

## 6. Commits (one file per commit)

| Commit | File |
|---|---|
| `7692642` | `src/Chat.Server/LoginRateLimiter.cs` — "Simplify login rate limiting to fixed lockout" |
| `e67261f` | `Tests/IntegrationTests/Chat.Server.Tests/LoginRateLimiterTests.cs` — "Update rate limiter tests for fixed lockout" |

## 7. Remaining risks

- Rate-limit state is in-memory (per server process); a server restart clears lockouts. Acceptable for current scope (single-node, no persistence requirement stated).
- Keying is by normalized username only; an attacker rotating usernames is not limited (same as before M3-T2.1; IP-based limiting out of scope).
- Because lock duration == window duration and the failure list is cleared at lockout trigger, the counter is always fresh after expiry — this is intentional and covered by regression tests 2 and 3.
- No live end-to-end demo over TLS was run for this change; coverage is via unit tests of the limiter plus the M3-T2 handler tests (`AuthRateLimitAndSessionTests.cs`), which were not modified and still pass.

## 8. Scope confirmation

- M3-T3 **not** started. M3 **not** frozen.
- Untracked temp files (`build-log.txt`, `compile-items.json`, `diag-output.txt`, `infra-log.txt`, `server-preprocessed.txt`, `snap2.txt`, `snap3.txt`, `test-output.txt`) remain uncommitted.
