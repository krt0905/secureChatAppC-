# M3 Final Verification Report

**Task:** Verify all M3 P0 features work together before freezing milestone3.
**Branch:** `userGUIdev` (HEAD at start of task: `967123c` — "Add M3-T5 theme implementation report")
**Date:** 2026-12-06
**Result:** ✅ ALL M3 P0 SCENARIOS PASS — no product defects found. Recommendation: **freeze milestone3** (branch NOT created; awaiting review per instruction).

---

## 1. Environment

| Component | Value |
|---|---|
| OS | Windows |
| .NET SDK | 8.0 |
| Database | PostgreSQL 19, `securechat_test` @ localhost:5432 |
| Server | Chat.Server, TLS ports 5000 (chat) + 5001 (file transfer) |
| TLS pin | `CHATAPP_TLS_PIN_SHA256=bf7f848b…d80e8` (SHA-256 certificate pinning) |
| Avatar storage | `server-storage\avatars` (via `CHATAPP_AVATAR_DIR`) |
| Verification harness | `M3FinalVerification/` headless probe (scratch project, **not committed**) driving the real server over real TLS connections |

The probe exercises the system end-to-end: real TLS handshake with pin validation, real wire protocol envelopes with RequestId correlation, real PostgreSQL persistence, and real file-transfer TLS for avatars.

## 2. Scenario Results (headless probe: 35 passed, 0 failed)

### 2.1 Authentication (12/12 PASS)

| Check | Result |
|---|---|
| 1.0 Register second account (userB) | PASS |
| 1.1 Register new account (userA) | PASS |
| 1.2 Login after register | PASS |
| 1.3 Logout | PASS |
| 1.4 Re-login | PASS |
| 1.5a First client login | PASS |
| 1.5b Second client login (session replacement) | PASS |
| 1.6 Old session rejected for protected request | PASS |
| 1.7a Register rate-limit target | PASS |
| 1.7b 5th failed attempt fails | PASS |
| 1.7c 6th attempt also fails (lockout active) | PASS |
| 1.7d Correct password rejected during lockout | PASS |

Rate limiting verified against `LoginRateLimiter` policy: 5 failed attempts in a 15-minute rolling window → fixed 15-minute lockout, no escalation (server log: `Login rate limit hit for m3final_rate_…; 899s remaining` on both the 6th attempt and the correct-password attempt during lockout).

### 2.2 User Profile (8/8 PASS)

| Check | Result |
|---|---|
| 2.0 Login for profile tests | PASS |
| 2.1 View own profile | PASS |
| 2.2 View another user's public profile | PASS |
| 2.3 Update display name | PASS |
| 2.4 Display name persists after re-login | PASS |
| 2.5 Username immutable in result | PASS |
| 2.6a B updates only own display name | PASS |
| 2.6b A's display name unaffected by B | PASS |

Note: the protocol has no "update another user's profile" path — `UsersUpdateProfile` carries no target field and the handler always targets the caller's own row, so 2.6 verifies the only possible attack surface (B's update cannot affect A).

### 2.3 Avatar (10/10 PASS)

| Check | Result |
|---|---|
| 3.0 Login for avatar tests | PASS |
| 3.1a Upload token issued | PASS |
| 3.1b Valid PNG upload accepted | PASS |
| 3.2 Invalid image rejected (`unsupported_format`) | PASS |
| 3.3 Oversized avatar (>5 MB) rejected | PASS |
| 3.4 Download own avatar, bytes match | PASS |
| 3.5 Avatar persists after re-login | PASS |
| 3.6a Other user's avatar downloadable (read-only) | PASS |
| 3.6b B's upload did not modify A's avatar | PASS |
| 3.7 No partial files after failed uploads | PASS |

Server log confirms: `Avatar stored for m3final_a_… as ….png (2048 bytes)` and `Avatar upload rejected …: unsupported_format`. No `*.part` or `.tmp-*` files remained in the avatar directory.

### 2.4 Theme (verified in M3-T5, evidence reused)

Theme scenarios were verified interactively during M3-T5 with screenshot evidence (committed in the M3-T5 report, `967123c`):

| Check | Result | Evidence |
|---|---|---|
| 4.1 Light theme renders correctly | PASS | M3-T5 screenshot (light) |
| 4.2 Dark theme renders correctly | PASS | M3-T5 screenshot (dark) |
| 4.3 Runtime switching without restart | PASS | M3-T5 toggle click |
| 4.4 Theme persists after restart (`%APPDATA%\ChatApp\theme.json`) | PASS | M3-T5 `{"theme":"Dark"}` |
| 4.5 Consistency across Login/Chat/Profile windows | PASS | M3-T5 screenshots, DynamicResource brushes |

### 2.5 Regression (5/5 PASS)

| Check | Result |
|---|---|
| 5.0 Login for regression | PASS |
| 5.1 Global chat send + broadcast echo | PASS |
| 5.2 Message history contains sent message | PASS |
| 5.3 Presence update for second user | PASS |
| 5.4 Wrong TLS pin rejected | PASS |

Server log confirms PostgreSQL persistence: `Saved message 2882/2883 from m3final_a_…` and history SELECT returning the stored rows.

## 3. Bugs Found and Fixes

### 3.1 Product bugs

**None.** All M3 P0 features work together. Server handlers were additionally verified by code reading (`AuthMessageHandler`, `UserProfileMessageHandler`, `AvatarDownloadTokenMessageHandler`, `HistoryMessageHandler`, `LoginRateLimiter`, `SessionManager`, `ChatHub`) and all behave per spec.

### 3.2 Verification-harness bugs (NOT product bugs)

Two bugs in the scratch probe `M3FinalVerification/Program.cs` were found and fixed during verification. The probe is a throwaway harness and is **not committed**; these are documented for transparency:

1. **Missing userB registration** — the probe logged userB in but never registered the account, causing 4 false failures (2.2, 2.6a, 3.6a, 5.3). Fixed by registering userB before first use (check 1.0).
2. **Presence listener attached too late / wrong message type** — the probe attached its presence handler after userA's login (initial `presence.list` already consumed) and only listened for `presence.list`, never for the `presence.changed` broadcast the server sends when B comes online. Fixed by also handling `presence.changed` with `online=true`.

A third cosmetic issue (history request used `beforeMessageId` instead of the server's `beforeId`) was corrected; it was harmless because the server ignores unknown fields and `limit` was correct.

## 4. Build and Test Results

| Suite | Command | Result |
|---|---|---|
| Full solution | `dotnet build ChatApp.sln -p:EnableWindowsTargeting=true` | **0 errors**, 67 warnings (all pre-existing: CS8602 nullability in tests, xUnit1031) |
| Client unit tests | `dotnet test Tests/UnitTests/Chat.Client.Tests/Chat.Client.Tests.csproj --no-build` | **56 passed, 0 failed** |
| Protocol unit tests | `dotnet test Tests/UnitTests/Chat.Protocol.Tests/Chat.Protocol.Test.csproj --no-build` | **49 passed, 0 failed** |
| Server integration tests | `$env:CHATAPP_TEST_DB=…; dotnet test Tests/IntegrationTests/Chat.Server.Tests/Chat.Server.Tests.csproj --no-build` | **276 passed, 0 failed** |
| **Total** | | **381 passed, 0 failed** |

## 5. Files Changed

**Product code: none.** This task made zero changes to product source; verification only.

| File | Change | Commit |
|---|---|---|
| `AgentReport/M3_FINAL_VERIFICATION_REPORT.md` | Added (this report) | *(this commit)* |

Working-tree hygiene: the scratch probe project had auto-registered itself in `ChatApp.sln`; that unrelated modification was reverted (`git checkout -- ChatApp.sln`) so the tracked tree is clean. All scratch files (`M3FinalVerification/`, `AvatarUploadProbe/`, `SmokeTestAccountCreator/`, `*.sql`, `*.log`, `server-storage/`, screenshots) remain untracked and are not committed.

## 6. Remaining Risks

1. **Login rate limiter is in-memory** — a server restart clears lockouts and the limiter does not scale across multiple server processes. Acceptable for M3 single-process scope; revisit if horizontal scaling is ever approved.
2. **Session replacement revocation is connection-scoped** — there are no persistent tokens, so "old session rejected" only holds while the old TCP/TLS connection lives (verified: server clears identity, notifies, and disposes it).
3. **Theme persistence verified on one machine** — `%APPDATA%\ChatApp\theme.json` behavior confirmed on this workstation only.
4. **Probe coverage is scenario-level** — the headless probe validates observable wire behavior; it does not exhaustively fuzz malformed payloads (covered partially by the 381 unit/integration tests).
5. **Pre-existing build warnings (67)** — cosmetic nullability/xUnit analyzer warnings in test projects; no action taken per "no unrelated refactoring".

## 7. Freeze Recommendation

**Recommend freezing milestone3.** All M3 P0 features (authentication with rate limiting and session replacement, user profiles, avatars, theming) work together end-to-end with zero product defects; the full solution builds clean and all 381 tests pass.

Per instruction, the `milestone3` branch has **not** been created. Awaiting review before freeze.
