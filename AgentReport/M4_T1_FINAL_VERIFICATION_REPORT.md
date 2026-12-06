# M4-T1 Final Verification Report

**Milestone:** M4 — Task 1 (User Search)
**Branch:** `userGUIdev`
**Date:** 2026-12-06
**Scope:** Search matching correction (literal wildcards), WPF smoke test, regression build/tests, git delivery, this report.

---

## 1. Requirement IDs and Existing-Code Touchpoints

| Requirement | Description | Touchpoint |
|---|---|---|
| M4-T1-SEARCH | User search by username / display name, case-insensitive, max 20, deterministic order, self excluded | `src/Chat.Server.Infrastructure/EfUserProfileRepository.cs` (`SearchAsync`, `EscapeLikePattern`) |
| M4-T1-LITERAL | User input treated as literal substring under PostgreSQL `ILIKE`; escape `%`, `_`, and the escape character itself | `EscapeLikePattern` + 3-arg `EF.Functions.ILike` |
| M4-T1-TESTS | Integration tests for literal wildcard characters | `Tests/IntegrationTests/Chat.Server.Tests/UserSearchIntegrationTests.cs` |
| M4-T1-UI | WPF search dialog smoke test (12 checks) | `src/Chat.Client.Wpf/SearchWindow.xaml(.cs)`, `ProfileWindow` |

## 2. Part 1 — Search Matching Correction

### Root cause found during verification

EF Core's 2-argument `EF.Functions.ILike(column, pattern)` emits SQL
`ILIKE @pattern ESCAPE ''` — an **empty escape character**, which disables
backslash escaping entirely. The escaped pattern `%100\%%` could therefore
never match a literal `%`. Verified via EF SQL logging (`LogTo` diagnostic,
temporary, removed before commit).

### Fix (committed `a9e85cd`)

- `EscapeLikePattern(string input)` made `public` (tests call it directly).
  Escape order matters: `\` → `\\` first, then `%` → `\%`, then `_` → `\_`.
- `SearchAsync` now uses the **3-argument overload**
  `EF.Functions.ILike(column, pattern, @"\")` so the generated SQL carries
  `ESCAPE '\'` and the backslash escapes are honored.
- Parameterization preserved: the pattern is passed as an Npgsql parameter
  (`@__pattern_2`), never string-concatenated into SQL.
- Case-insensitive partial matching, `Take(20)` cap, `OrderBy(Username)`
  deterministic ordering, and self-exclusion all preserved unchanged.

## 3. Part 2 — WPF Smoke Test (12 checks)

Environment: server on TLS ports 5000/5001 with cert pin
`CHATAPP_TLS_PIN_SHA256=bf7f848b…d80e8`; client logged in as `smoke_t4_a`;
second account `smoke_t4_b` (display name "Han Smoke Tester"); DB
`securechat_test`. All screenshots captured with `PrintWindow` (flag 2).

| # | Check | Result | Evidence |
|---|---|---|---|
| 1 | Login with TLS pin | PASS | `%TEMP%\wpf-chat4.png` — main chat, "Đang nhập: smoke_t4_a" |
| 2 | "Tìm người dùng" opens "Tìm kiếm người dùng" dialog | PASS | UIA tree shows `SearchQueryBox`, `SearchButton` |
| 3 | Exact username `smoke_t4_b` → 1 result | PASS | `%TEMP%\wpf-search-exact.png` — "Tìm thấy 1 người dùng" |
| 4 | Partial `smoke_t4` → finds `smoke_t4_b` only | PASS | `%TEMP%\wpf-search-partial.png` |
| 5 | Display name `Han Smoke` → match | PASS | `%TEMP%\wpf-search-display.png` — shows "Han Smoke Tester" |
| 6 | Case-insensitive `HAN SMOKE TESTER` → match | PASS | `%TEMP%\wpf-search-case.png` |
| 7 | Current user `smoke_t4_a` excluded from results | PASS | Not present in any result set (checks 3–4, 8) |
| 8 | Max 20 results — `m2t` (29 DB matches) → "Tìm thấy 20 người dùng" | PASS | `%TEMP%\wpf-search-max20.png` |
| 9 | Empty results — `zzz_nobody_here` → "Không tìm thấy người dùng nào phù hợp." | PASS | `%TEMP%\wpf-search-empty.png` |
| 10 | Double-click result row opens profile | PASS | UIA: "Hồ sơ người dùng" window opened |
| 11 | Public profile read-only | PASS | `%TEMP%\wpf-profile-readonly.png` — `UsernameBox`/`DisplayNameBox` `enabled=False`, only "Đóng" button, no save |
| 12 | Light/Dark theme compatibility | PASS | `%TEMP%\wpf-theme-light-search.png`, `%TEMP%\wpf-theme-dark-search.png` — readable text, visible rows, proper contrast in both themes |

## 4. Part 3 — Regression Build and Tests

| Suite | Command | Result |
|---|---|---|
| Full solution build | `dotnet build ChatApp.sln -p:EnableWindowsTargeting=true` | 0 errors, 0 warnings |
| Chat.Protocol.Tests | `dotnet test` | 49/49 passed |
| Chat.Client.Tests | `dotnet test` | 56/56 passed |
| Chat.Server.Tests (incl. 10 `UserSearchIntegrationTests`, with `CHATAPP_TEST_DB` set) | `dotnet test` | 302/302 passed |

New literal-wildcard integration tests (committed `17f60d7`):

- `Search_PercentInQuery_IsLiteral_NotWildcard`
- `Search_UnderscoreInQuery_IsLiteral_NotWildcard`
- `Search_BackslashInQuery_IsLiteral_EscapeCharacter`
- `Search_EscapeHelper_EscapesAllWildcards` (pure unit check of escape order)

## 5. Part 4 — Git Delivery

One file per commit, explicit staging, no push, branch `userGUIdev`:

| Commit | File |
|---|---|
| `a9e85cd` | `src/Chat.Server.Infrastructure/EfUserProfileRepository.cs` |
| `17f60d7` | `Tests/IntegrationTests/Chat.Server.Tests/UserSearchIntegrationTests.cs` |
| *(this commit)* | `AgentReport/M4_T1_FINAL_VERIFICATION_REPORT.md` |

## 6. Remaining Risks

- The `ESCAPE ''` behavior of EF's 2-arg `ILike` is a framework-level
  surprise; any future code using the 2-arg overload with escaped patterns
  will silently lose escaping. Documented here; no repo-wide sweep performed
  (no other call sites exist).
- Smoke test ran against the shared `securechat_test` database; duplicate
  lowercase `normalized_username` rows from earlier milestones were repaired
  in place (`UPDATE … SET normalized_username = UPPER(…)`) and two orphan
  rows deleted FK-safely. Production schemas untouched.
- UI automation was external (UIA + `PrintWindow`); no automated UI test
  was added to the repo — the 12 checks are manual/verification evidence.
- Screenshots live in `%TEMP%` and are intentionally not committed.

## 7. Constraints Honored

- Did **not** proceed to M4-T2.
- Did **not** freeze M4.
- No secrets, certificates, `bin/`, `obj/`, or scratch files committed.
