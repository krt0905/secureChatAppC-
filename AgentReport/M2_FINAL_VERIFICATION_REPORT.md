# M2 Final Verification Report — End-to-End Smoke Test

**Milestone:** M2 — Final Smoke Test
**Date:** 2026-12-04
**Branch:** `userGUIdev`
**Result:** ✅ **PASSED** (after fixing one client-side bug found during the test)

---

## 1. Environment

| Component | Value |
|---|---|
| Runtime | .NET 8.0 |
| Database | PostgreSQL 19, `securechat_test` (`Host=localhost;Port=5432`) |
| Server | `Chat.Server`, port 5000, TLS required, PFX `certs/server.pfx` |
| Client | `Chat.Client.Wpf` (WPF, .NET 8.0-windows) |
| TLS mode | Development-only certificate pinning via `CHATAPP_TLS_PIN_SHA256` (no OS trust-store change) |
| Pinned fingerprint | `bf7f848bbe89ea66cc5d286109a6b76c719203a1084747fb1ced406bc11d80e8` (SHA-256 of `certs/server.pfx` cert, thumbprint `DB8007804784D1B614A64E7E2805C89A85E13339`) |

Server environment variables: `CHATAPP_DB`, `CHATAPP_PFX_PATH`, `CHATAPP_PFX_PASSWORD`.
Client environment variable: `CHATAPP_TLS_PIN_SHA256`.

---

## 2. Commands executed

```text
dotnet build ChatApp.sln -p:EnableWindowsTargeting=true
dotnet test Tests/UnitTests/Chat.Client.Tests/Chat.Client.Tests.csproj
dotnet test Tests/UnitTests/Chat.Protocol.Tests/Chat.Protocol.Test.csproj
dotnet test Tests/IntegrationTests/Chat.Server.Tests/Chat.Server.Tests.csproj   (CHATAPP_TEST_DB set)
dotnet run --project src/Chat.Server
src\Chat.Client.Wpf\bin\Debug\net8.0-windows\Chat.Client.Wpf.exe
psql (securechat_test): accounts / messages verification queries
```

---

## 3. Smoke test results

| # | Step | Result | Evidence |
|---|---|---|---|
| 1 | Server start with TLS + PostgreSQL | ✅ | `[SERVER] Listening on port 5000 (TLS required)` |
| 2 | TLS handshake with pinned client | ✅ | `[CONNECT] 127.0.0.1:...` — pin validator accepted cert (host, validity, EKU, fingerprint) |
| 3 | Register `smoke_m2_final` | ✅ | `INSERT INTO public.accounts ... RETURNING "Id"`; DB row `Id=1581` |
| 4 | Login `smoke_m2_final` | ✅ | Server log `User smoke_m2_final authenticated.`; WPF window title → `ChatApp - Chat` |
| 5 | History auto-load on chat open | ✅ | `MessagesList` showed 2 seeded legacy messages (Id 66, 67); HistoryButton disabled: `Đã tải hết lịch sử` |
| 6 | Send global message `smoke-msg-172426` | ✅ | Echo appeared in `MessagesList` as `ChatLine { Id = 473 ... }` |
| 7 | Message persisted in DB | ✅ | `messages` row: `Id=473, sender_account_id=1581, content=smoke-msg-172426, message_type=TEXT`; server log `Saved message 473 from smoke_m2_final.` |
| 8 | History button state | ✅ | All history loaded (button disabled, no pagination cursor) |
| 9 | Server restart | ✅ | Server process stopped (port 5000 closed), restarted with same env vars, listening again |
| 10 | Re-login + persistence after restart | ✅ | Fresh client login succeeded; `MessagesList` showed all 3 messages including `smoke_m2_final: smoke-msg-172426` with timestamp |

---

## 4. Bug found and fixed during the smoke test

### 4.1 Auth response correlation bug (blocking, fixed)

**Symptom:** Register and login both timed out on the client (`Server không phản hồi kịp thời.`) even though the server authenticated the user successfully (DB INSERT / `User ... authenticated.` in server log).

**Root cause:** In `TlsChatConnection.SendAuthRequestAsync`, the client registered its pending waiter under a locally generated `requestId`, but `ChatPayload.Create(...)` stamped a **different** `RequestId` on the outgoing envelope. The server echoes the envelope's `RequestId` in `auth.result`, so the response could never be matched to the pending waiter → guaranteed 15-second timeout on every auth request. Existing unit tests did not catch this because `FakeChatTransport` answers auth requests without checking request ids.

**Fix:** Assign the waiter's `requestId` to the outgoing message before sending (`request.RequestId = requestId;`).

### 4.2 Pin host binding (fixed in same file)

The pin validator's expected host was hardcoded to `localhost` while the WPF client dials `127.0.0.1`, causing `HostnameMismatch` on every pinned connection. The pin is now bound to the actual `ConnectAsync` target host.

### 4.3 Regression tests added

`Tests/UnitTests/Chat.Client.Tests/TlsChatConnectionAuthCorrelationTests.cs` — 2 tests over a real TLS loopback (in-memory self-signed cert with DNS+IP SAN, ephemeral 127.0.0.1 port, hard timeouts, guaranteed disposal):

1. `AuthenticateAsync_ServerEchoesRequestId_ReturnsResponse` — server echoes the request id → client returns the auth response.
2. `AuthenticateAsync_MismatchedRequestId_TimesOut` — server replies with a foreign request id → client must NOT complete the waiter.

Note: Windows SChannel rejects ephemeral keys for the server side of a TLS handshake ("platform does not support ephemeral keys"); the test certificate is therefore round-tripped through PFX to obtain a persisted key handle.

---

## 5. Build and test evidence

| Suite | Command | Result |
|---|---|---|
| Client unit tests | `dotnet test Tests/UnitTests/Chat.Client.Tests/Chat.Client.Tests.csproj` | **Passed: 32/32** (30 existing + 2 new) |
| Protocol tests | `dotnet test Tests/UnitTests/Chat.Protocol.Tests/Chat.Protocol.Test.csproj` | **Passed: 30/30** |
| Server tests | `dotnet test Tests/IntegrationTests/Chat.Server.Tests/Chat.Server.Tests.csproj` (with `CHATAPP_TEST_DB`) | **Passed: 139/139** |
| WPF build | `dotnet build src/Chat.Client.Wpf/Chat.Client.Wpf.csproj -p:EnableWindowsTargeting=true` | 0 errors |

Total: **201/201 tests passing.**

---

## 6. Commits

| Commit | File |
|---|---|
| `96db3fb` | `src/Chat.Client.Infrastructure/TlsChatConnection.cs` — Fix auth response correlation and pin host binding |
| `1c96c5b` | `Tests/UnitTests/Chat.Client.Tests/TlsChatConnectionAuthCorrelationTests.cs` — Add TLS loopback auth correlation regression tests |
| *(this commit)* | `AgentReport/M2_FINAL_VERIFICATION_REPORT.md` — Add M2 final verification report |

---

## 7. Remaining risks

1. **Pin must be regenerated with the certificate.** If `certs/server.pfx` is regenerated, `CHATAPP_TLS_PIN_SHA256` must be updated, otherwise all pinned clients are rejected (fail-closed by design).
2. **Auth timeout is fixed at 15 s** in `TlsChatConnection`; a slow DB could still exceed it under load. Not exercised in this smoke test.
3. **`FakeChatTransport` still does not validate request-id correlation**; only the new TLS loopback tests cover it. Future transport implementations should reuse the loopback test pattern.
4. **Untracked temp files** (`build-log.txt`, `compile-items.json`, `diag-output.txt`, `infra-log.txt`, `server-preprocessed.txt`, `snap2.txt`, `snap3.txt`, `test-output.txt`) remain uncommitted and must not be committed.
5. **M3 scope not started** — per instruction, no work beyond M2 was performed.
