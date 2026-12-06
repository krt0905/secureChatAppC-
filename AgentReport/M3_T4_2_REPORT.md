# M3-T4.2 Report — Avatar Token Correlation Regression

**Task:** Add a regression test for the `users.avatar_token_result` request/response
correlation bug fixed during M3-T4 final verification (commit `c75d4a4`).
**Branch:** `userGUIdev` · **Date:** 2026-12-06 · **Scope:** tests only. No M3-T5 work, no milestone freeze.

---

## 1. Inspection of the correlation mechanism (Requirement 1)

`TlsChatConnection` (`src/Chat.Client.Infrastructure/TlsChatConnection.cs`) keeps two
pending-request maps:

- `_pendingAuth` — `auth.result` responses (login/register/logout).
- `_pendingProfile` — correlated request/response for the `users.*` family
  (`users.profile_result` and, since `c75d4a4`, `users.avatar_token_result`).

The single receive loop resolves each incoming envelope by `message.RequestId` against the
matching map. The defect fixed in M3-T4 final verification was that
`users.avatar_token_result` was not routed into `_pendingProfile`, so avatar token requests
timed out after 15 s even though the server had replied.

## 2. Tests added (Requirements 2–3)

**File:** `Tests/UnitTests/Chat.Client.Tests/TlsChatConnectionAvatarTokenCorrelationTests.cs`
(7 tests, commit `0b73cfd`)

All tests use the **real `TlsChatConnection`** over a bounded TLS loopback: an in-memory
self-signed certificate (Server Authentication EKU, SAN `localhost` + `127.0.0.1`, PFX
round-trip for SChannel key persistence), ephemeral `127.0.0.1` port, and every read/write
bounded by a hard 10 s timeout with guaranteed disposal — per the permanent testing rules.

| # | Test | Verifies |
|---|---|---|
| 1 | `RequestAvatarUploadTokenAsync_MatchingRequestId_Completes` | `users.avatar_token_result` with the matching RequestId completes the pending upload-token request and carries the transfer token. |
| 2 | `RequestAvatarDownloadTokenAsync_MatchingRequestId_Completes` | Same for the download-token request type. |
| 3 | `RequestAvatarUploadTokenAsync_MismatchedRequestId_TimesOut` | A response with a **different** RequestId does NOT complete the pending request (times out). |
| 4 | `RequestAvatarUploadTokenAsync_LateResponseAfterTimeout_DoesNotCompleteUnrelatedRequest` | A late response for an abandoned (timed-out) request does not complete a subsequent unrelated request; the correct response still completes it. |
| 5 | `Disconnect_ClearsPendingAvatarTokenRequest` | Server disconnect clears pending requests — the waiter fails fast with `IOException` instead of hanging to the 15 s timeout. |
| 6 | `GetProfileAsync_MatchingRequestId_StillCompletes` | Profile correlation (`users.profile_result`) continues working. |
| 7 | `AuthenticateAsync_MatchingRequestId_StillCompletes` | Authentication correlation (`auth.result`) continues working. |

The loopback payload shape mirrors the server handlers (camelCase: `success`, `errorCode`,
`transferToken`, …), so the tests exercise the real JSON deserialization path.

## 3. Production code changes (Requirement 4)

**None.** No new defect was discovered; the tests pass against the code as fixed in `c75d4a4`.
File-transfer framing and storage were not touched (Requirement 5).

## 4. Build and test results (Requirement 6)

| Command | Result |
|---|---|
| `dotnet build ChatApp.sln -p:EnableWindowsTargeting=true` | ✅ 0 errors |
| `dotnet test Tests/UnitTests/Chat.Client.Tests --filter FullyQualifiedName~AvatarTokenCorrelation` | ✅ 7/7 passed |
| `dotnet test Tests/UnitTests/Chat.Client.Tests --no-build` (full suite) | ✅ 56/56 passed (49 existing + 7 new) |
| `dotnet test Tests/UnitTests/Chat.Protocol.Tests --no-build` | ✅ 49/49 passed |
| `dotnet test Tests/IntegrationTests/Chat.Server.Tests --no-build` (`CHATAPP_TEST_DB` set) | ✅ 276/276 passed |

Note: the running `Chat.Server` process (PID 29648) had to be stopped before building
(MSB3027/MSB3021 file locks), same as in the M3-T4 final verification.

## 5. Commits (Requirement 7)

One file per commit, explicit staging, `git diff --cached` verified to contain exactly one
file before each commit, no push:

| Commit | File |
|---|---|
| `0b73cfd` | `Tests/UnitTests/Chat.Client.Tests/TlsChatConnectionAvatarTokenCorrelationTests.cs` |
| *(this report)* | `AgentReport/M3_T4_2_REPORT.md` |

## 6. Remaining risks

1. **Loopback-only coverage:** the tests validate client-side correlation over a synthetic
   TLS loopback, not against the live server handlers; the live path was verified manually in
   the M3-T4 final verification smoke test.
2. **Timeout-based negative tests** (tests 3 and 4) rely on 3 s `WaitAsync` windows; on a
   heavily loaded CI machine they could in principle be flaky, though the 10 s hard bounds and
   fast local loopback make this unlikely.
3. **No equivalent regression test for the server side** of avatar token issuance (the server
   already echoes RequestId by construction via `MessageHandlerBase`); server-side coverage
   remains in the integration suite at the handler level.

Per instruction: **M3-T5 was not started and M3 was not frozen.**
