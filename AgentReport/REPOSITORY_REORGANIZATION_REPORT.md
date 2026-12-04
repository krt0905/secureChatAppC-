# Repository Reorganization Report

## Task
Repository Structure Reorganization (special one-commit exception per user directive).

Commit: `8c03d0b` — `Reorganize project structure` (exactly ONE commit containing all reorganization changes, as authorized by the user's special exception to the permanent one-file-per-commit rule).

## 1. What moved

### Production projects → `src/`
| Old path | New path |
|---|---|
| `Chat.Protocol/` | `src/Chat.Protocol/` |
| `Chat.Server.Core/` | `src/Chat.Server.Core/` |
| `Chat.Server.Infrastructure/` | `src/Chat.Server.Infrastructure/` |
| `Chat.Server/` | `src/Chat.Server/` |
| `Chat.Client.Core/` | `src/Chat.Client.Core/` |
| `Chat.Client.Infrastructure/` | `src/Chat.Client.Infrastructure/` |
| `Chat.Client.Wpf/` | `src/Chat.Client.Wpf/` |
| `Chat.Client/` | `src/Chat.Client/` |
| `PfxDiagnostic/` | `src/PfxDiagnostic/` |

### Test projects → `Tests/`
| Old path | New path |
|---|---|
| `Chat.Protocol.Tests/` | `Tests/UnitTests/Chat.Protocol.Tests/` |
| `Chat.Client.Tests/` | `Tests/UnitTests/Chat.Client.Tests/` |
| `Chat.Server.Tests/` | `Tests/IntegrationTests/Chat.Server.Tests/` |

`Chat.Server.Tests` was placed under `Tests/IntegrationTests/` because it contains the EF Core integration suites (`EfRepositoryIntegrationTests`, `ConversationSchemaIntegrationTests`, `FriendsBlockingSchemaIntegrationTests`, gated on `CHATAPP_TEST_DB`) alongside its unit tests. `Tests/SmokeTests/` and `Tests/TestDoubles/` were created as organizational folders but remain empty (git does not track empty directories; no `.gitkeep` was added to avoid noise — they can be populated by future tasks).

### Reports → `AgentReport/`
| Old path | New path |
|---|---|
| `docs/M0_AUDIT_REPORT.md` | `AgentReport/M0_AUDIT_REPORT.md` |
| `docs/M1_T1_REPORT.md` | `AgentReport/M1_T1_REPORT.md` |
| `docs/M1_T2_REPORT.md` | `AgentReport/M1_T2_REPORT.md` |

All 11 previously existing `AgentReport/M*_REPORT.md` files were already in place and untouched.

## 2. Reference updates

- **`ChatApp.sln`** — all 12 project path entries updated (`src\...` / `Tests\...`).
- **csproj `ProjectReference` paths** — src sibling references unchanged (`..\X\`); test projects now reference `..\..\..\src\X\`:
  - `Tests/IntegrationTests/Chat.Server.Tests/Chat.Server.Tests.csproj` (1 ref)
  - `Tests/UnitTests/Chat.Client.Tests/Chat.Client.Tests.csproj` (2 refs)
  - `Tests/UnitTests/Chat.Protocol.Tests/Chat.Protocol.Test.csproj` (1 ref)
- **`README.md`** — §6 source-file table paths updated to `src/...` (also corrected two stale paths that predated M2-T1: auth files now under `src/Chat.Server.Core/Auth/`, `AuthMessageHandler` under `src/Chat.Server/Handlers/`); §7 `Database/schema.sql` → `src/Chat.Server/Database/schema.sql`.
- **`AGENTS.md`** — `docs/M0_AUDIT_REPORT.md` → `AgentReport/M0_AUDIT_REPORT.md`.
- **`docs/MIGRATION_GUIDE.md`** — legacy project list annotated with new `src/`/`Tests/` layout; `Chat.Server/server.cs` → `src/Chat.Server/server.cs`.
- **`src/Chat.Server.Infrastructure/ChatDbContext.cs`** — doc comment only: `Chat.Server/Database/schema.sql` → `src/Chat.Server/Database/schema.sql` (no code change).

## 3. What was NOT changed (behavior preservation)

- **No business logic changes** — all `.cs` files moved with 0 content changes (git rename detection 100%).
- **No database schema changes** — `schema.sql`, all 4 EF Core migrations, model snapshot, and legacy SQL scripts moved unchanged.
- **No protocol behavior changes** — `Chat.Protocol` files moved unchanged.
- **No project names/GUIDs changed** — only paths in `.sln`/`.csproj`.
- **Historical `AgentReport/M1_*/M2_*` reports left as-is** — they document past repository states; rewriting them would falsify history. Noted here as a deliberate decision.
- **`docs/SDD.md` line 9** already described the target `src/`/`tests/` layout — no edit needed.

## 4. Build and test evidence

| Check | Command | Result |
|---|---|---|
| Build | `dotnet build ChatApp.sln -p:EnableWindowsTargeting=true` | ✅ **0 errors** (37 warnings — all pre-existing CS8602/xUnit1031, unchanged from baseline) |
| Server tests | `dotnet test Tests/IntegrationTests/Chat.Server.Tests/Chat.Server.Tests.csproj --no-build` (with `CHATAPP_TEST_DB` set) | ✅ **94/94 passed** (matches M2-T3.1 baseline) |
| Protocol tests | `dotnet test Tests/UnitTests/Chat.Protocol.Tests/Chat.Protocol.Test.csproj --no-build` | ✅ **30/30 passed** |
| Client tests | `dotnet test Tests/UnitTests/Chat.Client.Tests/Chat.Client.Tests.csproj --no-build` | ✅ **14/14 passed** |
| Test discovery | `dotnet test ChatApp.sln --no-build --list-tests` | ✅ **138 tests discovered** across all 3 test projects from the new paths |

## 5. Commit

| Hash | Message | Files |
|---|---|---|
| `8c03d0b` | `Reorganize project structure` | 90 files (86 renames + 4 modified: `AGENTS.md`, `ChatApp.sln`, `README.md`, `docs/MIGRATION_GUIDE.md`; 41 insertions / 41 deletions total) |

Staging was done explicitly by path (`git add <file>`); no `git add .` / `git add -A` was used. Untracked junk files (`build-log.txt`, `compile-items.json`, `diag-output.txt`, `infra-log.txt`, `server-preprocessed.txt`, `snap2.txt`, `snap3.txt`, `test-output.txt`) were deliberately NOT staged or committed.

## 6. Remaining risks / notes

1. **Empty `Tests/SmokeTests/` and `Tests/TestDoubles/` folders** are not tracked by git (empty dirs are invisible to git). They will materialize when first used.
2. **Historical report path references** (~94 occurrences across `AgentReport/M1_*/M2_*` reports) intentionally left unchanged — they are historical records.
3. **`docs/M0_AUDIT_REPORT.md`, `M1_T1_REPORT.md`, `M1_T2_REPORT.md`** internal tree diagrams and commands still show the old root-level layout; they were moved as-is (historical documents).
4. **`docs/SDD.md`** mentions a future `Chat.Integration.Tests` project and `tests/` (lowercase) folder that do not exist yet — SDD is a design document, not modified.
5. **Encoding care taken**: csproj files were rewritten via script; UTF-8 BOM state was verified against original git blobs and restored exactly, so diffs contain only the reference-path changes.
6. **Untracked junk files** remain in the working tree (never committed); consider deleting them manually.
7. The permanent one-file-per-commit Git rule was NOT modified; this single commit was a one-time user-authorized exception for this task only.
