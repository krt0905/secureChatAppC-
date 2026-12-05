# M3-T3 Report — User Profile Management

**Task:** M3-T3 — User Profile Management (P0: USER-01 view profile, USER-02 change display name; hybrid settings architecture)
**Branch:** `userGUIdev`
**Date:** 2026-12-05

## 1. Requirement IDs and scope

- **USER-01 (P0)** View own profile / view another user's public profile — implemented.
- **USER-02 (P0)** Change display name — implemented.
- **SDD §2.1** Register account + profile + settings in one transaction — implemented.
- **SDD §2** `user_profiles` and `user_settings` tables — implemented via additive EF migration.
- **DECISION_OVERRIDES (hybrid settings)** privacy settings server-side; theme/geometry/sound stay client-local — preserved (no theme columns added).
- **SRS §3.13** Username unique and immutable; only account owner edits profile — enforced.
- **Avatar reference support only** — `avatar_path` column + DTO field exist; no file upload (explicitly out of scope).
- **Not implemented (P1, per instruction):** bio editing (column reserved), privacy settings UI, advanced account settings.

## 2. Schema changes (additive migration `20261205162712_AddUserProfilesAndSettings`)

**`user_profiles`** (public schema):
| Column | Type | Constraints |
|---|---|---|
| user_id | bigint | PK, FK → accounts."Id" ON DELETE RESTRICT |
| display_name | varchar(100) | NOT NULL |
| avatar_path | text | NULL (reserved for avatar upload) |
| bio | text | NULL (reserved for P1 bio editing) |
| updated_at | timestamptz | NOT NULL DEFAULT NOW() |

**`user_settings`** (public schema):
| Column | Type | Constraints |
|---|---|---|
| user_id | bigint | PK, FK → accounts."Id" ON DELETE RESTRICT |
| notifications_enabled | boolean | NOT NULL, default true |
| show_online_status | boolean | NOT NULL, default true |
| show_read_receipts | boolean | NOT NULL, default true |
| friend_request_visibility | varchar(16) | NOT NULL, CHECK IN ('EVERYONE','FRIENDS','NOBODY') |
| updated_at | timestamptz | NOT NULL DEFAULT NOW() |

Both tables are strict 1:1 with accounts (PK = FK). The `accounts` table and all existing data are untouched. Migration verified applied to the test database; idempotency test asserts the migration appears exactly once in the history table and both tables exist with the expected columns.

## 3. Implementation details

### Server
- **`ChatDbContext.cs`** — `UserProfileEntity` + `UserSettingsEntity` with explicit snake_case column mappings following existing conventions.
- **`src/Chat.Server.Core/Profiles/IUserProfileRepository.cs`** — contract with `GetByUserIdAsync`, `GetByUsernameAsync`, `UpdateDisplayNameAsync`; records `UserProfileRecord` / `UserSettingsRecord`.
- **`EfUserProfileRepository.cs`** — EF implementation; joins profile→account for the immutable username; normalizes usernames via `AccountNormalizer` (case-insensitive lookups).
- **`EfAccountRepository.cs`** — registration now inserts Account + UserProfile + UserSettings through navigation properties in one `SaveChangesAsync` (single DB transaction). A duplicate-username unique violation aborts all three inserts — no orphan rows.
- **`UserProfileMessageHandler.cs`** — serves `users.get_profile` and `users.update_profile`:
  - Unauthenticated → `unauthorized` before any data access.
  - Own profile resolved from `context.AuthenticatedUsername`, never from a client-supplied name → cross-user edits impossible by construction.
  - Unknown username → identical `not_found` for missing account and missing profile (no account enumeration).
  - Display name validation: 1–100 chars after trim, no control characters → `invalid_display_name`.
  - DB failures → generic `unavailable` without leaking details.
- **`ServerServiceConfig.cs` / `InfrastructureServiceConfig.cs`** — DI registration.

### Protocol
- `MessageTypes`: `users.get_profile`, `users.update_profile`, `users.profile_result` (SDD §3.1 `users.*` family).
- `Contracts`: `UsersGetProfile`, `UsersUpdateProfile`, `UsersProfileResult` (strongly typed DTOs, camelCase wire format unchanged).

### Client (WPF, incremental — no UI rewrite)
- `IChatTransport` + `TlsChatConnection`: generalized RequestId/`TaskCompletionSource` correlation beyond auth — `GetProfileAsync` / `UpdateDisplayNameAsync` with 15 s timeout and disconnect-safe waiter cleanup.
- New `ProfileWindow` dialog: read-only username field (immutable), editable display name (disabled for other users' profiles), server-validated save.
- `ChatWindow`: "Hồ sơ của tôi" button opens own profile; double-clicking an online user opens their public profile (read-only).

## 4. Files changed with commit hashes

| Commit | File |
|---|---|
| `b878e0f` | `src/Chat.Server.Infrastructure/ChatDbContext.cs` |
| `4ebcf8c` | `src/Chat.Server.Infrastructure/Migrations/20261205162712_AddUserProfilesAndSettings.cs` |
| `c2a0109` | `src/Chat.Server.Infrastructure/Migrations/20261205162712_AddUserProfilesAndSettings.Designer.cs` |
| `5ca1e31` | `src/Chat.Server.Infrastructure/Migrations/ChatDbContextModelSnapshot.cs` |
| `a690baa` | `src/Chat.Server.Core/Profiles/IUserProfileRepository.cs` |
| `52c8c84` | `src/Chat.Server.Infrastructure/EfUserProfileRepository.cs` |
| `04f4d57` | `src/Chat.Server.Infrastructure/EfAccountRepository.cs` |
| `09fe22a` | `src/Chat.Server.Infrastructure/InfrastructureServiceConfig.cs` |
| `7eb1ea4` | `src/Chat.Protocol/MessageTypes.cs` |
| `6a18f1e` | `src/Chat.Protocol/Contracts.cs` |
| `2c048bf` | `src/Chat.Server/Handlers/UserProfileMessageHandler.cs` |
| `7b593a2` | `src/Chat.Server/ServerServiceConfig.cs` |
| `5a01fba` | `src/Chat.Client.Core/IChatTransport.cs` |
| `4861b7d` | `src/Chat.Client.Infrastructure/TlsChatConnection.cs` |
| `ae8990a` | `src/Chat.Client.Wpf/ProfileWindow.xaml` |
| `e1eedfe` | `src/Chat.Client.Wpf/ProfileWindow.xaml.cs` |
| `5a5b414` | `src/Chat.Client.Wpf/ChatWindow.xaml` |
| `b1188cc` | `src/Chat.Client.Wpf/ChatWindow.xaml.cs` |
| `3349901` | `Tests/IntegrationTests/Chat.Server.Tests/UserProfileHandlerTests.cs` |
| `23eddfa` | `Tests/IntegrationTests/Chat.Server.Tests/UserProfileSchemaIntegrationTests.cs` |
| `ce80ea9` | `Tests/IntegrationTests/Chat.Server.Tests/EfRepositoryIntegrationTests.cs` |
| `f75236b` | `Tests/UnitTests/Chat.Client.Tests/FakeChatTransport.cs` |

## 5. Build and test evidence

| Command | Result |
|---|---|
| `dotnet build ChatApp.sln -p:EnableWindowsTargeting=true` | Build succeeded, 0 errors (10 pre-existing NU1900 NuGet-network warnings) |
| `dotnet ef database update` (CHATAPP_DB → securechat_test) | Migration `20261205162712_AddUserProfilesAndSettings` applied |
| `dotnet test Chat.Protocol.Test.csproj` | Passed 30 / 30 |
| `dotnet test Chat.Client.Tests.csproj` | Passed 34 / 34 |
| `dotnet test Chat.Server.Tests.csproj` (CHATAPP_TEST_DB set) | Passed 202 / 202 |

**Total: 266 / 266 tests pass** (was 243 before M3-T3; +15 handler unit tests, +8 DB integration tests).

### Test coverage per required scenario
- Registration creates all three records — `Registration_CreatesAccountProfileAndSettings` ✔
- Registration transaction rollback — `Registration_DuplicateUsername_RollsBackCompletely` ✔
- View own profile — `GetOwnProfile_ReturnsProfile` ✔
- View another user's public profile — `GetOtherUsersProfile_ReturnsProfile` ✔
- Update display name — `UpdateDisplayName_Succeeds_ForOwnProfile`, `UpdateDisplayName_Persists` ✔
- Reject editing another user's profile — `UpdateDisplayName_AlwaysTargetsCaller_OtherUserUnaffected` (target resolved from authenticated identity; other user's row untouched) ✔
- Reject unauthenticated requests — `Unauthenticated_GetProfile_IsRejected`, `Unauthenticated_UpdateProfile_IsRejected` ✔
- Validate display name constraints — empty / 101 chars / control chars rejected; exactly 100 accepted ✔
- Preserve existing accounts and password hashes — `Registration_PreservesExistingAccountsAndPasswordHashes` ✔
- Migration idempotency — `Migration_IsIdempotent_TablesExistExactlyOnce` ✔

## 6. Issues found and fixed during the task

- EF could not save profile/settings with an explicitly set FK before the principal was saved — fixed by linking child rows through navigation properties (`User = account`).
- Handler read the raw JSON property `Username` (case-sensitive) while the wire format is camelCase — fixed by deserializing through the contract (case-insensitive).
- `EfRepositoryIntegrationTests.DisposeAsync` violated the new FK RESTRICT when deleting test accounts — cleanup made FK-safe (profile + settings removed first).
- Stale orphan rows from earlier failed runs in the shared test database were cleaned up manually (synthetic `ITEST_` data only); the keyset-pagination test failure was caused by that leftover data, not by the code.

## 7. Remaining risks

- **Avatar upload not implemented** (per instruction): `avatar_path` is always NULL; the DTO field is ready but no endpoint or file storage exists.
- **Bio editing not implemented** (P1): the column exists and is returned in profile results, but there is no update path.
- **Privacy settings are stored but not yet enforced or editable**: `user_settings` rows are created with defaults; presence/read-receipt behavior does not consult them yet (P1 SEC-14/15/16).
- **No live end-to-end demo over TLS** was run for the profile flow; coverage is unit tests (handler + fake repository) and DB integration tests. A manual two-client WPF smoke test is recommended before the milestone freeze.
- **`user_profiles`/`user_settings` rows for pre-existing accounts**: accounts created before this migration have no profile/settings rows; the handler returns `not_found` for them. No backfill was requested; if existing accounts must be viewable, a backfill migration or lazy row creation is needed.
- **Test-database hygiene**: DB integration tests share the `securechat_test` database; leftover rows from crashed runs can pollute history-query tests (observed once during this task and cleaned manually).

## 8. Scope confirmation

- M3-T4 **not** started. M3 **not** frozen. Nothing pushed.
- Untracked temp files (`build-log.txt`, `check-orphans.sql`, `cleanup-orphan-profiles.sql`, `compile-items.json`, `diag-output.txt`, `infra-log.txt`, `server-preprocessed.txt`, `snap2.txt`, `snap3.txt`, `test-output.txt`) remain uncommitted.
