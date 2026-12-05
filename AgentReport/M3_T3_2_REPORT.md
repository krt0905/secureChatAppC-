# M3-T3.2 Report — Verify Migration Metadata

**Task:** M3-T3.2 — Verify Migration Metadata (no behavior change)
**Branch:** `userGUIdev`
**Status:** COMPLETE — verification-only task; **no source files changed, no commits required** (report committed separately per rules).

## 1. Requirement IDs and Existing-Code Touchpoints

- **M3-T3.2**: Ensure EF Core migration metadata is consistent without changing the approved backfill behavior.
- Touchpoints inspected (read-only):
  - `src/Chat.Server.Infrastructure/Migrations/20261206090000_BackfillUserProfilesAndSettings.cs`
  - `src/Chat.Server.Infrastructure/Migrations/20261206090000_BackfillUserProfilesAndSettings.Designer.cs`
  - `src/Chat.Server.Infrastructure/Migrations/ChatDbContextModelSnapshot.cs`
  - `src/Chat.Server.Infrastructure/Migrations/20261205162712_AddUserProfilesAndSettings.Designer.cs` (previous migration metadata)

## 2. Metadata Findings

### Migration ID
- `[Migration("20261206090000_BackfillUserProfilesAndSettings")]` — matches the file name and the class name. Correctly sorts **after** `20261205162712_AddUserProfilesAndSettings` (timestamp ordering).

### DbContext association
- `[DbContext(typeof(ChatDbContext))]` present on the partial class — same association as all 8 prior migrations.

### Migration ordering (`dotnet ef migrations list`)
All 9 migrations listed in expected chronological order:
```
20261203194436_InitialCreate
20261204052819_AddConversations
20261204053527_AddFriendshipsAndBlocking
20261204060028_FixPendingFriendRequestUniqueness
20261204072045_AddGroupJoinRequests
20261204081422_AddMessagingAttachmentsReactions
20261204085535_RefineMessagingSchema
20261205162712_AddUserProfilesAndSettings
20261206090000_BackfillUserProfilesAndSettings   ← last
```

### Target model consistency
- The Designer's `BuildTargetModel` is a **subset model** (AccountEntity, UserProfileEntity, UserSettingsEntity only) with an explanatory comment; the full snapshot lives in `ChatDbContextModelSnapshot.cs`.
- Verified the subset is **consistent with the snapshot** for the three entities it covers: property names, column mappings (snake_case), types (`varchar(32)`, `timestamptz`, `bytea`, …), keys, unique indexes, `Restrict` delete behavior on both FKs, and the `CK_user_settings_friend_request_visibility` check constraint all match.
- `ProductVersion` annotation `8.0.11` matches the snapshot and prior Designer files.
- **`dotnet ef migrations has-pending-model-changes` → "No changes have been made to the model since the last migration."** — the authoritative check that the snapshot matches the current `ChatDbContext` model. This confirms the hand-written Designer does not affect EF's model diffing, which reads the *snapshot*, not per-migration Designer models.

### Compatibility with future migrations
- Per-migration Designer models are only used by tooling for display/diffing of historical migrations; future `dotnet ef migrations add` diffs against `ChatDbContextModelSnapshot.cs`, which is correct and unchanged. The subset Designer therefore cannot corrupt future scaffolding.
- `dotnet ef database update` → **"No migrations were applied. The database is already up to date."** (no-op, as required).

### Approved behavior untouched
- `Up()` backfill SQL: byte-identical to the approved M3-T3.1 version (two idempotent `INSERT ... WHERE NOT EXISTS` statements).
- `Down()`: unchanged documented no-op.
- No previously applied migration modified. No schema or data changes.

## 3. Database State Verification (securechat_test)

| Check | Result |
|---|---|
| accounts / profiles / settings | 98 / 98 / 98 |
| missing_profile / missing_settings | 0 / 0 |
| `__EFMigrationsHistory` rows for backfill migration | exactly 1 |
| Manual re-run of backfill SQL (idempotency) | `INSERT 0 0` twice, counts unchanged |

(Note: account count grew from 14 to 98 due to other test activity against the shared test DB between tasks; the invariant — every account has profile + settings — holds for all 98.)

## 4. Build / Test Evidence

| Command | Result |
|---|---|
| `dotnet ef migrations list` | 9 migrations, correct order |
| `dotnet ef migrations has-pending-model-changes` | No pending model changes |
| `dotnet ef database update` | No-op ("already up to date") |
| `dotnet build ChatApp.sln -p:EnableWindowsTargeting=true` | Build succeeded, 0 errors (69 warnings: NU1900 NuGet network noise + WPF nullable warnings, pre-existing) |
| `dotnet test ... --filter ProfileBackfillIntegrationTests` | **8/8 passed** |
| `dotnet test Tests/IntegrationTests/Chat.Server.Tests` | **210/210 passed** |
| `dotnet test Tests/UnitTests/Chat.Protocol.Tests` | **30/30 passed** |
| `dotnet test Tests/UnitTests/Chat.Client.Tests` | **34/34 passed** |
| **Total** | **274/274 passing** |

## 5. Files Changed and Commits

**None.** The verification found the metadata consistent; requirement 3 ("prefer standard EF Core-generated metadata") was evaluated but regenerating the Designer via `dotnet ef migrations add` would create a *new* migration entry and cannot replace an already-applied migration's Designer without rewriting migration history — unnecessary and riskier than the status quo, since the subset Designer provably does not affect tooling (see findings above). Requirement 7's "narrowly scoped metadata correction" bar was not met because no correction is necessary.

| Commit | File |
|---|---|
| *(this commit)* | `AgentReport/M3_T3_2_REPORT.md` |

## 6. Remaining Risks

- The Designer remains a hand-written subset model. This is cosmetic-only (verified above) but a reviewer diffing historical migrations via tooling will see a reduced model for this one migration. If this is ever deemed unacceptable, the only clean fix is a new squashed migration history — out of scope and not justified.
- Shared test DB (`securechat_test`) accumulates rows from other test activity (98 accounts now); harmless — the backfill invariant holds — but counts in this report differ from M3-T3.1's snapshot for that reason.
- Untracked temporary files (`verify-m3t32.sql`, earlier diagnostics) remain uncommitted and can be deleted.

## 7. Scope Confirmation

- Approved `Up()`/`Down()` behavior: unchanged.
- Database schema/data: unchanged (verification queries only).
- Previously applied migrations: not modified.
- M3-T4 **not** started; M3 **not** frozen (per instruction).
