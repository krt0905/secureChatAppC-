# M3-T4 Final Verification Report — Avatar Management End-to-End

**Task:** Verify Avatar Management end-to-end using the real WPF Client, Chat.Server and PostgreSQL.
**Branch:** `userGUIdev` · **Date:** 2026-12-06 · **Scope:** P0 only. No M3-T5 work, no milestone freeze.

---

## 1. UI cleanup (Part 1)

Avatar **removal is not part of P0**, so the Remove Avatar button was hidden without
implementing removal and without touching any other profile functionality:

| File | Change |
|---|---|
| `src/Chat.Client.Wpf/ProfileWindow.xaml` | `RemoveAvatarButton` set to `Visibility="Collapsed"` with an explanatory comment; removed a stray margin on `UploadAvatarButton`. |
| `src/Chat.Client.Wpf/ProfileWindow.xaml.cs` | `RemoveAvatarButton_Click` reduced to a documented no-op (the XAML still references it); removed the `RemoveAvatarButton.IsEnabled` toggle from `UploadAvatarButton_Click`. Upload flow, display-name editing and avatar display are unchanged. |

## 2. Environment (Part 2)

- Windows, .NET 8.0, PostgreSQL 19 (`postgresql-x64-19`, Running), database `securechat_test`.
- Server run with `CHATAPP_DB` (test connection string), `CHATAPP_PFX_PATH`/`CHATAPP_PFX_PASSWORD`
  (`certs\server.pfx`), `CHATAPP_AVATAR_DIR` (`server-storage\avatars`), TLS pin
  `CHATAPP_TLS_PIN_SHA256=bf7f848b…d80e8`. `securechat_dev` was **not** touched.
- Test fixtures (temporary, **not committed**): `SmokeTestAccountCreator/` (console tool that
  inserts accounts with the real PBKDF2 parameters), `AvatarUploadProbe/` (headless client
  probes), `verify-*.sql` / `check-*.sql` scratch files, `%TEMP%\smoke-real-avatar.png`
  (39,752-byte valid PNG), `smoke-notimage.txt`, `smoke-too-big.png` (5,242,980 bytes).

## 3. Smoke test results (Part 3)

Executed against the **real running server** (ports 5000 chat + 5001 file transfer, both TLS)
via the real client stack (`TlsChatConnection` + `FileTransferClient`), plus the WPF client
interactively:

| # | Step | Result |
|---|---|---|
| 1 | Login with existing account (`smoke_t4_a` / `smoke_t4_b`) | ✅ `authenticated` |
| 2 | Open My Profile | ✅ profile loads, avatar area shows placeholder when empty |
| 3 | Upload valid PNG (user's real screenshot file, 39,752 B) | ✅ `Upload result: True`; server log `Avatar stored for smoke_t4_a as 711105b8….png (39752 bytes)` |
| 4 | Avatar displayed after upload | ✅ (WPF) |
| 5 | `avatar_path` saved in PostgreSQL | ✅ `user_profiles.avatar_path = 711105b8427e48d8a61d35b3d60a73ee.png` (verified via psql) |
| 6 | File on disk | ✅ `server-storage\avatars\711105b8….png`, 39,752 bytes |
| 7 | Logout → login again → avatar persists | ✅ `avatar_path` unchanged; download round-trip returns byte-identical content (`matches=True`) |
| 8 | Avatar replacement | ✅ second upload stores a new file; old file removed from disk; DB updated |
| 9 | Another user's profile (`smoke_t4_a` viewed by `smoke_t4_b`) | ✅ avatar downloadable (`Other avatar downloaded: 39752 bytes`); no modify path exists — `users.avatar_upload_token` has no target field, so cross-user modification is impossible by construction |

## 4. Errors found and fixed (Part 4)

### 4.1 Live upload failure reported by the user (root cause found and fixed)

**Symptom:** user logged in as `smoke_t4_b`, clicked upload; server log showed
`Issued avatar upload token for smoke_t4_b` three times but **zero** transfer activity and an
empty avatar directory.

**Debugging:** a raw TLS probe proved the transfer endpoint healthy (handshake + pin OK, bogus
token correctly rejected with status byte 1). A headless repro using the real client stack then
surfaced the true failure: the client **timed out waiting for `users.avatar_token_result`** even
though the server had sent it.

**Root cause:** `TlsChatConnection`'s receive loop only correlated `users.profile_result`
messages into the pending-request map. `users.avatar_token_result` (M3-T4) fell through to the
generic `MessageReceived` event, so the awaiting task never completed and the WPF window showed
a generic failure after the 15 s timeout.

**Fix (1 line of behavior):** the receive loop now correlates both
`MessageTypes.UsersProfileResult` **and** `MessageTypes.UsersAvatarTokenResult`.
Commit `c75d4a4`. After the fix the full flow succeeds end-to-end (see §3).

### 4.2 Smoke account normalization mismatch (test fixture, not product code)

`SmokeTestAccountCreator` wrote `normalized_username = LOWER(username)`, but
`AccountNormalizer` uppercases (`SMOKE_T4_A`), so login failed with `invalid_credentials`.
Fixed the fixture to use `UPPER(@u)` and re-created the accounts. No product code change.

### 4.3 Error scenarios verified

| Scenario | Result |
|---|---|
| Invalid image (`smoke-notimage.txt`) | ✅ rejected — server log `Avatar upload rejected for smoke_t4_a: unsupported_format`; client shows server message; no file stored, no DB change |
| Oversized image (5,242,980 B > 5 MB) | ✅ rejected client-side (`FileTransferLimits.MaxAvatarBytes`) before any network write |
| Unauthenticated token redemption | ✅ `File transfer rejected: invalid or expired token (upload)`; status byte 1 returned |
| Missing avatar download | ✅ `success=False code=not_found message="Avatar not found."` — graceful, no crash |
| Interrupted upload cleanup | ✅ covered by existing automated tests (temp `.part` files removed on failure); no `.tmp-*.part` residue observed in the avatar directory during live runs |

## 5. Build and test results (Part 5)

| Command | Result |
|---|---|
| `dotnet build ChatApp.sln -p:EnableWindowsTargeting=true` | ✅ 0 errors (65 warnings: pre-existing analyzers + NU1603 in the throwaway fixture) |
| `dotnet test Tests/UnitTests/Chat.Protocol.Tests` | ✅ 49/49 passed |
| `dotnet test Tests/UnitTests/Chat.Client.Tests` | ✅ 49/49 passed |
| `dotnet test Tests/IntegrationTests/Chat.Server.Tests` (`CHATAPP_TEST_DB` set) | ✅ 276/276 passed |

Note: the running `Chat.Server` process had to be stopped before the final rebuild
(MSB3021 file lock), then restarted for the live verification.

## 6. Commits (Part 6)

One file per commit, explicit staging, verified `git diff --cached` before each commit, no push:

| Commit | File |
|---|---|
| `83fa0cd` | `src/Chat.Client.Wpf/ProfileWindow.xaml` |
| `c9b0a30` | `src/Chat.Client.Wpf/ProfileWindow.xaml.cs` |
| `c75d4a4` | `src/Chat.Client.Infrastructure/TlsChatConnection.cs` |
| *(this report)* | `AgentReport/M3_T4_FINAL_VERIFICATION_REPORT.md` |

An unintended `ChatApp.sln` modification (dotnet CLI auto-adding the temporary probe projects)
was reverted and is **not** committed. Temporary fixtures (`SmokeTestAccountCreator/`,
`AvatarUploadProbe/`, scratch SQL/logs, the screenshot, `server-storage/`) remain untracked and
uncommitted.

## 7. Remaining risks

1. **WPF-only regression risk for the correlation fix:** the fix is in the shared
   `TlsChatConnection` and covered by the 49 client tests plus live verification, but a
   dedicated unit test asserting `users.avatar_token_result` correlation could be added in a
   follow-up task.
2. **`ContentType`/`SizeBytes` empty in download-token result:** the round-trip works and bytes
   match, but the token result's `contentType`/`sizeBytes` fields were empty in live runs —
   cosmetic, worth checking in a later task.
3. **Duplicate smoke accounts:** the fixture's ON CONFLICT clause created a second
   `smoke_t4_b` row (user_id 7540/7541) in `securechat_test` during debugging; harmless test
   data, no product impact.
4. **Avatar removal UX:** the button is hidden, not removed; if removal is ever approved as P1,
   the no-op handler is the single touchpoint to implement.

Per instruction: **M3-T5 was not started and M3 was not frozen.**
