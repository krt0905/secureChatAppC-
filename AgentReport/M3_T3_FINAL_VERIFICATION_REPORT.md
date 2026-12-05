# M3-T3 Final Verification Report — User Profile Management (WPF E2E)

**Task:** M3-T3 Final WPF Smoke Test + bug fix
**Branch:** `userGUIdev` (base: `d0c87e8`)
**Date:** 2026-12-06
**Scope:** End-to-end verification of User Profile Management using the WPF client, Chat.Server and PostgreSQL (database `securechat_test` — `securechat_dev` untouched).

---

## 1. Root cause

**Symptom:** In the WPF client, updating the display name timed out after ~15 s
("Không cập nhật được hồ sơ. Vui lòng thử lại."). Three update attempts were
never persisted; the server log showed `users.get_profile` SELECTs but zero DB
activity for updates.

**Root cause:** `MessageDispatcher` maps **exactly one** protocol message type
per handler (`_handlers.TryAdd(handler.MessageType, handler)`). The profile
handler `UserProfileMessageHandler` is registered under
`users.get_profile` only, and **no handler was registered for
`users.update_profile`** in `ServerServiceConfig`. `DispatchAsync` therefore
returned `false` and the envelope was **silently dropped** — no response was
sent, so the client's 15-second wait expired.

Two factors hid the bug until now:

1. `UserProfileHandlerTests` (15 tests) call `HandleAsync` **directly**,
   bypassing the dispatcher registry, so routing was never exercised.
2. The server's receive loop ignores `DispatchAsync`'s return value, so the
   drop produced no error or log above Debug level.

Registration of `auth.register` works because a **separate**
`RegisterMessageHandler` class exists — the same pattern was missing for
profile updates.

## 2. Fix implemented

Smallest architectural change, consistent with the existing
`RegisterMessageHandler` precedent; **no business logic duplicated**, no wire
protocol or authorization change:

| File | Change |
|---|---|
| `src/Chat.Server/Handlers/UserProfileUpdateMessageHandler.cs` | **New.** `MessageType => MessageTypes.UsersUpdateProfile`. Delegates `HandleAsync` to the existing `UserProfileMessageHandler`, which already branches on `users.update_profile` (auth check, validation, persistence — all covered by existing tests). |
| `src/Chat.Server/ServerServiceConfig.cs` | Registers `UserProfileUpdateMessageHandler` as concrete service and as `IMessageHandler`. |
| `src/Chat.Server/Handlers/MessageDispatcher.cs` | Unknown message types now send a clear `error` envelope (`Unknown message type '<type>'.`) instead of being silently dropped; still returns `false` to the caller. |

## 3. Regression tests

New `Tests/IntegrationTests/Chat.Server.Tests/MessageDispatcherRoutingTests.cs`
— 5 tests that go through **`MessageDispatcher.DispatchAsync`** (the real
routing path), not the handler directly:

1. `UsersGetProfile_RoutesToHandler_AndReplies` — `users.get_profile` routes and replies `users.profile_result`.
2. `UsersUpdateProfile_RoutesToHandler_AndReplies` — `users.update_profile` routes, persists via fake repo, replies success (fails pre-fix).
3. `UpdateProfile_Response_PreservesRequestId` — response carries the request's `RequestId` (client correlation).
4. `UnknownMessageType_SendsError_NotSilent` — unknown type yields an `error` envelope, not silence (fails pre-fix).
5. `Unauthenticated_UpdateProfile_IsRejected_ByDispatcher` — unauthenticated update → `unauthorized`.

All tests are pure in-memory (fake repository, fake `IMessageContext`); no
PostgreSQL, TCP or TLS required, per testing rules.

## 4. WPF smoke test results

Environment: Chat.Server rebuilt with the fix, TLS via dev certificate with
`CHATAPP_TLS_PIN_SHA256` pinning (no certificate store changes made by the
agent). UI automation via UIAutomation.

| # | Scenario | Result | Evidence |
|---|----------|--------|----------|
| 1 | Login existing account | **PASS** | `m3t3_smoke_a` logged in; header "Đăng nhập: m3t3_smoke_a", ĐANG TRỰC TUYẾN |
| 2 | Open My Profile | **PASS** | Dialog "Hồ sơ của tôi" opened via ProfileButton |
| 3 | Verify username + display name | **PASS** | UsernameBox (disabled) = `m3t3_smoke_a`; DisplayNameBox = `m3t3_smoke_a` |
| 4 | Update display name | **PASS** | Set to `Smoke A Fixed`, clicked "Lưu tên hiển thị" → StatusText = **"Đã cập nhật tên hiển thị."** (previously timed out) |
| 5 | Update succeeds | **PASS** | PostgreSQL: `display_name = 'Smoke A Fixed'`, `updated_at = 2026-12-06 01:06:42+07` |
| 6 | Logout and login again | **PASS** | LogoutButton → login screen; relogin succeeded (new chat window) |
| 7 | Display name persists | **PASS** | My Profile after relogin shows `Smoke A Fixed` |
| 8 | Open another user's profile | **PASS** | Double-click `m3t3_smoke_b` in online list → "Hồ sơ: m3t3_smoke_b" |
| 9 | Foreign profile read-only | **PASS** | UsernameBox `Enabled=False`, DisplayNameBox `Enabled=False`, no SaveButton (only "Đóng") |
| 10 | Unauthenticated update rejected | **PASS** (test-level) | `Unauthenticated_UpdateProfile_IsRejected_ByDispatcher` + existing `Unauthenticated_UpdateProfile_IsRejected` both pass. Live TLS probe intentionally **not repeated** per task instruction. |

## 5. Database verification

```
   username   | display_name  |          updated_at
--------------+---------------+-------------------------------
 m3t3_smoke_a | Smoke A Fixed | 2026-12-06 01:06:42.750287+07
```

Query: `user_profiles` joined to `accounts` on `securechat_test`. The value
matches the UI update and survived logout/relogin (Scenario 7).

## 6. Certificate inspection (Part 5)

- Development certificate file `certs/server.cer`: `CN=localhost`,
  **SHA-1 thumbprint `DB8007804784D1B614A64E7E2805C89A85E13339`**.
- **CurrentUser\Root:** the certificate with the expected thumbprint was
  **NOT found**; no `localhost`-subject certificate exists in that store.
- Also checked `CurrentUser\My`, `CurrentUser\TrustedPeople`,
  `CurrentUser\CA`, `LocalMachine\Root`: **not present** in any of them.

**Conclusion:** the dev certificate is *not* currently installed in any
inspected store. (A terminal history entry shows a Root-store install command
was run at some point, but the certificate is not present now — it may have
been removed externally. No certificates were added or removed by the agent.)
TLS validation was preserved throughout: the client used the existing
`CHATAPP_TLS_PIN_SHA256` fingerprint pinning mechanism.

## 7. Build and test results

- Build: `dotnet build ChatApp.sln -p:EnableWindowsTargeting=true` → **Build succeeded** (0 errors; NU1900 NuGet-index warnings only, network-related, pre-existing).
- `Chat.Server.Tests`: **Passed 215 / 215** (was 210; +5 new dispatcher tests)
- `Chat.Protocol.Tests`: **Passed 30 / 30**
- `Chat.Client.Tests`: **Passed 34 / 34**
- **Total: 279 / 279 passing.**

## 8. Commits (one file per commit)

| Commit | File | Message |
|---|---|---|
| `09b2498` | `src/Chat.Server/Handlers/UserProfileUpdateMessageHandler.cs` | Add users.update_profile handler registration |
| `e7e4130` | `src/Chat.Server/ServerServiceConfig.cs` | Register update handler in server services |
| `d885de5` | `src/Chat.Server/Handlers/MessageDispatcher.cs` | Send error for unknown message types |
| `7546f3d` | `Tests/IntegrationTests/Chat.Server.Tests/MessageDispatcherRoutingTests.cs` | Add dispatcher routing regression tests |

Report committed separately. Nothing pushed. Temporary files (SQL checks,
logs) left untracked and not committed.

## 9. Remaining risks

1. **One-type-per-handler registry** remains a structural trap: any future
   handler covering multiple message types must be split or the dispatcher
   extended. A duplicate-type registration still throws at startup (good),
   but a *missing* registration now surfaces as a client-visible `error`
   instead of a hang (improved).
2. **Scenario 10 live probe not repeated** per instruction; unauthenticated
   rejection is covered by dispatcher-level and handler-level tests only.
3. **Certificate store state**: the dev cert is absent from all inspected
   stores; if someone later installs it into Trusted Root, the pinning
   mechanism remains the enforced validation path. No action taken pending
   user approval.
4. **NU1900 warnings** persist (NuGet vulnerability data unreachable) —
   pre-existing, network-related, not introduced by this change.
5. The `users.update_profile` branch inside `UserProfileMessageHandler` is now
   reachable through two registrations; the `RegisterMessageHandler` /
   `AuthMessageHandler` overlap (dead register branch in AuthMessageHandler)
   was left untouched as out of scope.
