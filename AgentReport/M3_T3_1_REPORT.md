# M3-T3.1 Report — Backfill Existing User Profiles

**Task:** M3-T3.1 — Backfill Existing User Profiles (closing condition for M3-T3)
**Branch:** `userGUIdev`
**Status:** COMPLETE

## 1. Requirement IDs and Existing-Code Touchpoints

- **M3-T3.1**: Ensure all existing accounts have a corresponding `UserProfile` and `UserSettings` record.
- Touchpoints: `src/Chat.Server.Infrastructure/Migrations/` (new additive migration), `ChatDbContext` model (unchanged), `securechat_test` database (migration applied).

## 2. Small Change Plan and Risks

Plan: hand-written additive EF Core migration with idempotent `INSERT ... WHERE NOT EXISTS` SQL for both `user_profiles` and `user_settings`; no-op `Down()`; no model changes; no modification of previously applied migrations.

Risks identified and mitigated:
- *Overwriting customized profiles* → `WHERE NOT EXISTS` guard only inserts missing rows.
- *Non-idempotent backfill* → guard makes re-runs insert 0 rows (verified).
- *Designer snapshot drift* → hand-written subset model with explanatory comment; full snapshot remains in `ChatDbContextModelSnapshot.cs`.

## 3. Implementation

### Migration: `20261206090000_BackfillUserProfilesAndSettings`

**Up()** executes two idempotent SQL statements:

1. Profiles — for every account without a profile, insert one with `display_name = username`, `avatar_path = NULL`, `bio = NULL`:
```sql
INSERT INTO public.user_profiles (user_id, display_name, avatar_path, bio, updated_at)
SELECT a."Id", a.username, NULL, NULL, NOW()
FROM public.accounts a
WHERE NOT EXISTS (SELECT 1 FROM public.user_profiles p WHERE p.user_id = a."Id")
```

2. Settings — for every account without settings, insert approved defaults (`notifications_enabled = TRUE`, `show_online_status = TRUE`, `show_read_receipts = TRUE`, `friend_request_visibility = 'EVERYONE'`):
```sql
INSERT INTO public.user_settings
    (user_id, notifications_enabled, show_online_status,
     show_read_receipts, friend_request_visibility, updated_at)
SELECT a."Id", TRUE, TRUE, TRUE, 'EVERYONE', NOW()
FROM public.accounts a
WHERE NOT EXISTS (SELECT 1 FROM public.user_settings s WHERE s.user_id = a."Id")
```

**Down()** is a documented no-op: backfilled rows are exactly what registration would have created, so removing them would re-create the original inconsistency.

### Backfill results (securechat_test)

- Before: 14 accounts, 10 profiles, 10 settings — 4 accounts missing both.
- Backfilled accounts: `m2t2_seed_a` (id 303), `m2t2_seed_b` (id 304), `smoke_m2_final` (id 1581), `m3t1_user` (id 2338).
- After: **14 accounts / 14 profiles / 14 settings; missing_profile = 0, missing_settings = 0.**
- Existing customized profiles (e.g. `itest_*` accounts) preserved unchanged.
- Usernames and password hashes untouched.
- `securechat_dev` not touched (per instruction).
- Previously applied migration `20261205162712_AddUserProfilesAndSettings` not modified.

### Idempotency evidence

Manual re-run of both backfill statements via psql produced `INSERT 0 0` twice; counts remained 14/14/14.

## 4. Tests

New file `Tests/IntegrationTests/Chat.Server.Tests/ProfileBackfillIntegrationTests.cs` — 8 integration tests (skipped when `CHATAPP_TEST_DB` is unset; synthetic `bf_`-prefixed data with FK-safe cleanup; backfill SQL executed scoped to the test's own account so concurrent test classes sharing the DB are unaffected):

1. `AccountWithoutProfile_GetsOne_FromBackfill` — bare account gets profile with `display_name = username`, NULL avatar/bio.
2. `AccountWithoutSettings_GetsDefaults_FromBackfill` — bare account gets approved default settings.
3. `Backfill_IsIdempotent_NoDuplicateRows` — double run yields exactly one row per table.
4. `Backfill_PreservesCustomizedDisplayName` — pre-existing profile (custom display name, avatar, bio) unchanged.
5. `Backfill_PreservesExistingSettings` — pre-existing customized settings unchanged.
6. `Backfill_DoesNotModifyUsernamesOrPasswordHashes` — username, normalized username, hash, salt, iterations identical; credentials still verify.
7. `Migration_IsRecordedInHistory_ExactlyOnce` — migration id appears exactly once in `GetAppliedMigrationsAsync()`.
8. `Backfill_CoversAccountMissingBothProfileAndSettings` — account missing both gets both.

(Registration-creates-all-three-records remains covered by the existing `Registration_CreatesAccountProfileAndSettings` test from M3-T3.)

**Test-stability fix during development:** the first test version ran the *global* backfill SQL, which raced with concurrently executing test classes that create bare accounts (FK RESTRICT violations on their cleanup). Fixed by scoping the executed SQL to the test's own account id — same `INSERT ... WHERE NOT EXISTS` semantics, no cross-test side effects.

## 5. Build / Test Evidence

| Command | Result |
|---|---|
| `dotnet build ChatApp.sln -p:EnableWindowsTargeting=true` | Build succeeded, 0 errors (12 warnings: NU1900 NuGet network noise) |
| `dotnet test Tests/IntegrationTests/Chat.Server.Tests/Chat.Server.Tests.csproj` (CHATAPP_TEST_DB set) | **Passed: 210/210** (run twice for stability) |
| `dotnet test Tests/UnitTests/Chat.Protocol.Tests/Chat.Protocol.Test.csproj` | **Passed: 30/30** |
| `dotnet test Tests/UnitTests/Chat.Client.Tests/Chat.Client.Tests.csproj` | **Passed: 34/34** |
| **Total** | **274/274 passing** |

## 6. Files Changed and Commits

| Commit | File |
|---|---|
| `66494df` | `src/Chat.Server.Infrastructure/Migrations/20261206090000_BackfillUserProfilesAndSettings.cs` |
| `3f9843f` | `src/Chat.Server.Infrastructure/Migrations/20261206090000_BackfillUserProfilesAndSettings.Designer.cs` |
| `09a75a0` | `Tests/IntegrationTests/Chat.Server.Tests/ProfileBackfillIntegrationTests.cs` |
| *(this commit)* | `AgentReport/M3_T3_1_REPORT.md` |

Each commit contains exactly one file; staged diff verified before each commit; nothing pushed.

## 7. Remaining Risks

- `Designer.cs` contains a hand-written subset model (Account/UserProfile/UserSettings entities) rather than a full `dotnet ef migrations add` snapshot; a future scaffolded migration will regenerate the full model. Comment in the file documents this.
- The backfill only runs where the migration is applied; any other database with legacy accounts must have this migration applied (standard `dotnet ef database update`).
- `securechat_dev` was intentionally not migrated (per task instruction); it will receive the backfill when its migration history is updated.
- Untracked temporary diagnostic files (`build-log.txt`, `check-orphans.sql`, etc.) remain uncommitted and can be deleted.

## 8. Scope Confirmation

- M3-T4 **not** started; M3 **not** frozen (per instruction).
