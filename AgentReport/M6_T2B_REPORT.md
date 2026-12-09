# M6-T2b Report — SHA-256 Database Migration

**Task type:** IMPLEMENTATION · **Branch:** `userGUIdev` · **Date:** 2026-12-10
**Scope:** Add nullable `attachments.sha256` (char(64)) via EF Core migration. No transfer, handlers, UI, or notifications.

---

## 1. Schema changes

One column added to the existing `attachments` table — nothing else:

| Column | PostgreSQL type | Nullable | Notes |
|---|---|---|---|
| `sha256` | `char(64)` | **YES** | 64 lowercase hex chars; NULL for pre-existing rows |

- **No backfill** of synthetic hashes; **no hash computation** during migration (per task).
- **No CHECK constraint added.** Rationale (task §5): the existing schema convention places format validation in the application layer — the only CHECK on `attachments` is `CK_attachments_size_positive` (a value-range invariant, not a format check); no other column in the schema carries a format CHECK (e.g. `content_type`, `avatar_path`, `storage_name` are unvalidated at DB level). A `sha256 ~ '^[0-9a-f]{64}$'` CHECK would be a silent scope expansion; the application layer (M6-T2a `StoredAttachment.Sha256` producer) already guarantees the format. Reported here instead of implemented.
- Verified in `securechat_test` via `information_schema.columns`: `sha256 | character | 64 | YES`, appended as the last column (ordinal 8) — original 7 columns unchanged in order, type, and nullability.

## 2. EF model changes

`src/Chat.Server.Infrastructure/ChatDbContext.cs` (+17 lines, commit `82892b8`):

- `AttachmentEntity`: added `public string? Sha256 { get; set; }` with doc comment (integrity only, NOT authentication; nullable for pre-migration rows).
- `OnModelCreating` attachments block: explicit mapping preserving the file's conventions —
  ```csharp
  entity.Property(a => a.Sha256)
      .HasColumnName("sha256")
      .HasColumnType("char(64)")
      .IsRequired(false);
  ```
- No unrelated entities touched; all existing mappings, indexes, FK, and the CHECK constraint are byte-identical.

## 3. Migration details

Generated with `dotnet ef migrations add AddAttachmentSha256` (EF Core / Npgsql 8.0.11):

- **`20261209172315_AddAttachmentSha256.cs`** (commit `84007c0`): `Up()` = single `AddColumn<string>("sha256", table: "attachments", type: "char(64)", nullable: true)`; `Down()` = symmetric `DropColumn`. No table recreation, no data operations.
- **`20261209172315_AddAttachmentSha256.Designer.cs`** (commit `a9fc265`): full model snapshot attributed `[Migration("20261209172315_AddAttachmentSha256")]`.
- **`ChatDbContextModelSnapshot.cs`** (commit `da23681`): +4 lines — `b.Property<string>("Sha256").HasColumnType("char(64)").HasColumnName("sha256");` inserted alphabetically. No old migrations modified.
- Applied to **`securechat_test` only** via `dotnet ef database update` (`CHATAPP_DB` pointing at `securechat_test`): "Applying migration '20261209172315_AddAttachmentSha256'. Done." `securechat_dev` was never touched.
- **Rollback validity:** `Down()` is a symmetric `DropColumn` — verified structurally by test `Migration_Down_IsValidDropColumn` (inspects the migration's `DownOperations` without executing it against the DB).

## 4. Compatibility verification

| Requirement | Evidence |
|---|---|
| Existing rows preserved | Migration contains only `AddColumn`; no UPDATE/DELETE. Pre-existing attachment rows in `securechat_test` untouched (all have `sha256 = NULL`). |
| Indexes intact | `pg_indexes` shows `PK_attachments`, `UX_attachments_storage_name`, `IX_attachments_message_id` (test-asserted). |
| FK intact | `pg_constraint` shows `FK_attachments_messages_message_id` ('f') (test-asserted). |
| Constraints intact | `CK_attachments_size_positive` ('c'), `PK_attachments` ('p') + all NOT NULL constraints (test-asserted). |
| No unrelated schema changes | `Migration_DidNotChangeOtherAttachmentColumns` asserts the exact 8-column list (name/type/nullability) in original order. |
| Avatar behavior unchanged | No avatar code/schema touched; `FileSystemAvatarStorageTests` (13) and avatar token tests remain green in the Server suite. |
| Messaging tests green | `MessagingSchemaIntegrationTests` 36/36 within the full Server run. |

## 5. PostgreSQL verification (securechat_test)

- Column exists: `sha256 | character | 64 | YES` ✅
- Valid 64-hex value persists and reads back through EF Core (`Sha256_ValidValue_PersistsAndReadsBack`) ✅
- NULL remains supported (`Sha256_Null_RemainsSupported`) ✅
- 65-char value rejected by `char(64)` (`Sha256_Over64Characters_RejectedByColumnType` → `DbUpdateException`) ✅
- Migration recorded exactly once in `__EFMigrationsHistory` (`Migration_Applied_AndSha256ColumnExists`) ✅
- No destructive reset performed at any point ✅

## 6–7. Files changed and commits (one file per commit)

| Commit | File |
|---|---|
| `82892b8` | `src/Chat.Server.Infrastructure/ChatDbContext.cs` (+17) |
| `84007c0` | `src/Chat.Server.Infrastructure/Migrations/20261209172315_AddAttachmentSha256.cs` (new, +30) |
| `a9fc265` | `src/Chat.Server.Infrastructure/Migrations/20261209172315_AddAttachmentSha256.Designer.cs` (new, +845) |
| `da23681` | `src/Chat.Server.Infrastructure/Migrations/ChatDbContextModelSnapshot.cs` (+4) |
| `f6f2038` | `Tests/IntegrationTests/Chat.Server.Tests/AttachmentSha256SchemaIntegrationTests.cs` (new, +351) |
| *(this commit)* | `AgentReport/M6_T2B_REPORT.md` |

Each commit verified with `git diff --cached --stat` = exactly 1 file. No push performed. Pre-existing unstaged M4 report edits left untouched.

## 8. Build / test results

**Test selection (risk-based policy):** the change touches `ChatDbContext` — shared infrastructure consumed by every integration test — so a full Server-suite run was warranted (policy step 5). Protocol and Client suites do not consume the DbContext (no shared-contract change; no protocol change), but were run because they are cheap and part of the reported baseline.

| Suite | Result | Rationale |
|---|---|---|
| `dotnet build ChatApp.sln -p:EnableWindowsTargeting=true` | Build succeeded, 0 errors | — |
| Server integration (`securechat_test`) | **798/798 passed** (791 prior + 7 new) | DbContext is shared infra; full run per policy step 5 |
| Protocol | **49/49 passed** | Baseline confirmation; no protocol change |
| Client | **63/63 passed** | Baseline confirmation; no client-facing change |
| **Total** | **910/910** (baseline was 903) | 0 failed, 0 skipped |

New tests (7, all in `AttachmentSha256SchemaIntegrationTests`): migration applied + column shape; no other columns changed; indexes/constraints/FK preserved; valid hash round-trip; NULL support; >64-char rejection; Down() rollback validity.

**Intentionally not run:** WPF E2E (no UI change); TLS loopback tests beyond the Client suite's own run (no transfer code change); `dotnet ef migrations script` against `securechat_dev` (never touched).

## 9. Remaining risks

1. **No DB-level format enforcement:** a malformed `sha256` (wrong case/length beyond char(64) truncation guard) can be stored by raw SQL; application-layer validation (M6-T2a producer) is the guard. If a CHECK is later desired, it requires an approved decision (reported per task §5, not silently added).
2. **`char(64)` blank-padding semantics:** PostgreSQL `char(n)` blank-pads shorter values on write and strips trailing spaces on read; the application always writes exactly 64 chars, so this is inert — but raw-SQL writers must respect the 64-char contract.
3. **Migration not yet applied to `securechat_dev`:** per task scope only `securechat_test` was migrated; production/dev DBs get the column when M6-T2c/d deployment is approved.
4. **Server does not auto-migrate:** deployment must run `dotnet ef database update` (existing project convention).

## 10. Scope confirmation

No streaming transfer, no upload/download handlers, no attachment message persistence, no WPF UI, no notifications. M6-T2c not started; M6 not frozen. Stopping here and waiting for review.
