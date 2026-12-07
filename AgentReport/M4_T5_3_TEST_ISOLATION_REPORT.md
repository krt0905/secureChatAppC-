# M4-T5.3 — Global History Regression Test Isolation Report

**Task:** M4-T5.3 — Global History Regression Test Isolation
**Branch:** `userGUIdev`
**Date:** 2026-12-07
**Status:** COMPLETED

---

## 1. Executive Summary

The global history regression tests (GH-T01..GH-T07) previously ran against the
shared `securechat_test` database and depended on pre-existing global rows:
GH-T02 required `ids.Count >= 4` and GH-T03 required `ids.Count >= 5`, failing
outright on a fresh database. This task replaced them with a fully isolated
test class that provisions a dedicated throwaway PostgreSQL database per test,
applies the complete EF Core migration history, seeds only its own data, and
drops the database afterwards — even on assertion failure.

Result: GH-T01..GH-T07 now pass on a guaranteed-empty schema, GH-T03 genuinely
proves the end-of-history condition (exactly 4 rows, limit 4, `hasMore=false`
via the limit+1 probe), and the shared database is no longer touched by any
global history test. All suites green: 49 protocol + 63 client + 475 server
tests. No production code changes were required (Investigation B verified the
EF Core query is correct).

## 2. Root Cause of Test Coupling

- `EfRepositoryIntegrationTests` shared one database (`securechat_test`) across
  all test classes, with xUnit running classes in parallel.
- The GH tests read the full ordered list of global ids (`GetGlobalIdsAsync`)
  and asserted against exact keyset windows of that list.
- GH-T02/GH-T03 contained hard guards (`Assert.True(ids.Count >= 4/5, ...)`)
  that made them fail on any database with fewer pre-existing global rows —
  i.e., they depended on previous test executions and could not run on a fresh
  database.
- GH-T07 additionally created a PRIVATE conversation in the shared database,
  which previously leaked orphaned rows (created_by NULL) and broke
  `MessagingSchemaIntegrationTests.ExistingAccountsAndConversations_Unchanged_AfterMigration`.

## 3. Test Isolation Strategy

New class `GlobalHistoryIsolationTests` (one file,
`Tests/IntegrationTests/Chat.Server.Tests/GlobalHistoryIsolationTests.cs`):

1. **Per-test database**: each test calls `CreateIsolatedDatabaseAsync()`,
   which derives a unique name `securechat_gh_<12 hex chars>` (26 chars, below
   PostgreSQL's 63-char identifier limit) and runs `CREATE DATABASE` on a
   maintenance connection to the `postgres` database.
2. **Production-identical schema**: `context.Database.MigrateAsync()` applies
   all 9 migrations (InitialCreate → BackfillUserProfilesAndSettings),
   including the raw-SQL trigger migration `RefineMessagingSchema`.
3. **Connection-string derivation**: `Npgsql.NpgsqlConnectionStringBuilder`
   (transitively available via Chat.Server.Infrastructure — no new
   PackageReference) clones `CHATAPP_TEST_DB` with `Database=` replaced.
4. **Guaranteed teardown**: each test drops its database in a `finally` block;
   `DisposeAsync` retries any remaining names as a safety net (e.g. if the
   runner aborts a test). `DROP DATABASE ... WITH (FORCE)` (PG13+, server is
   PG19) terminates lingering pool connections.
5. **Skip behavior**: tests skip cleanly via the existing `Skip.If` helper when
   `CHATAPP_TEST_DB` is unset, so the default unit-test run never requires a
   database.
6. **Old coupled tests removed**: the shared-DB GH section
   (`GetGlobalIdsAsync` + 7 tests + isolation cleanup fields) was deleted from
   `EfRepositoryIntegrationTests.cs`; all non-GH tests remain untouched.

Why not transaction rollback: the repositories create their own `DbContext`
per call, so an ambient transaction cannot cover repository operations
(Investigation A, A8). A dedicated database is the only safe isolation.

## 4. Changes Implemented

| File | Change |
|---|---|
| `Tests/IntegrationTests/Chat.Server.Tests/GlobalHistoryIsolationTests.cs` | NEW — isolated-database GH-T01..GH-T07 (463 lines) |
| `Tests/IntegrationTests/Chat.Server.Tests/EfRepositoryIntegrationTests.cs` | Removed shared-DB GH section (−254 lines) and isolation cleanup fields |

**No production code changes.** No schema/migration changes. No new
dependencies. `securechat_dev` untouched.

## 5. EF Core Query Verification (Investigation B)

Verified `EfMessageRepository.GetHistoryAsync` (commit `1f68322`) is correct —
**no changes needed**:

- `context.Messages.AsNoTracking().Join(Accounts, ...).Where(x => x.ConversationId == null && (beforeId == null || x.Id < beforeId.Value)).OrderByDescending(x => x.Id).Take(fetchLimit + 1).OrderBy(x => x.Id)`
- The chained `OrderBy` after `Take` re-orders only the limited set — EF Core
  translates this correctly (final ordering applied to the limited result).
- `hasMore = rows.Count > fetchLimit; if (hasMore) rows.RemoveAt(0);` — the
  limit+1 probe correctly detects older rows and drops the oldest from the
  returned page.
- `fetchLimit = Math.Clamp(limit, 1, 50)`.
- The passing GH-T04/GH-T05 page-ordering assertions (oldest → newest across
  three pages) empirically confirm the translation.

## 6. Regression Tests

Seven tests, each fully self-contained on its own database:

| ID | Test | Assertion |
|---|---|---|
| GH-T01 | `GH_T01_EmptyDatabase_ReturnsEmptyPage_HasMoreFalse` | Empty schema → 0 rows, `hasMore=false` |
| GH-T02 | `GH_T02_PartialFinalPage_HasMoreFalse` | Exactly 3 rows, limit 5 → exact page content, `hasMore=false` |
| GH-T03 | `GH_T03_ExactlyFullFinalPage_HasMoreFalse` | Exactly 4 rows, limit 4 → exact ids + content, `hasMore=false` (**genuine end-of-history**: nothing exists below the page, so only the limit+1 probe can decide) |
| GH-T04 | `GH_T04_NonFinalPage_HasMoreTrue` | 7 rows, limit 3 → 3 pages, exact content per page, hasMore true/true/false |
| GH-T05 | `GH_T05_FullWalk_NoMissingOrDuplicate` | Full pagination walk covers the ENTIRE table: exactly 7 rows, no duplicates, ascending ids, terminates with `hasMore=false` (guard against non-termination) |
| GH-T06 | `GH_T06_BeforeIdBoundary_OnlyOlderRows` | `beforeId` = 4th message id → exactly the first 3 messages, all ids < boundary, `hasMore=false` |
| GH-T07 | `GH_T07_ExcludesPrivateMessages_WithPagination` | PRIVATE conversation (canonical pair via shadow properties) with a message created LAST (highest id) → newest-4 page contains exactly the 4 global messages, private row invisible |

## 7. Fresh Database Results

Every test run creates a brand-new database (fresh = guaranteed by design):

```
Test summary: total: 7, failed: 0, succeeded: 7, skipped: 0, duration: 37.1s
```

## 8. Populated Database Results

The isolated tests do not read `securechat_test` at all (only its connection
parameters), so "populated" and "fresh" are identical for them. The remaining
`EfRepositoryIntegrationTests` tests continue to pass against the populated
shared database (see §10).

## 9. Cleanup Verification

After both runs, `pg_database` query for `securechat_gh_%` returned **0 rows**
— no leaked databases. Cleanup runs in `finally` (per test) and `DisposeAsync`
(safety net), so it executes even on assertion failure.

## 10. Build and Test Results

Build (full solution):
```
dotnet build ChatApp.sln -p:EnableWindowsTargeting=true --nologo -v q
→ Build succeeded. 0 errors (pre-existing warnings only, incl. NU1900 offline NuGet)
```

Tests:
| Suite | Command | Result |
|---|---|---|
| Isolated GH (new) | `dotnet test ...Chat.Server.Tests.csproj --no-build --filter FullyQualifiedName~GlobalHistoryIsolationTests` | 7/7 passed (run 1: 37.1s; run 2: 23.5s) |
| Server (full) | `$env:CHATAPP_TEST_DB=...; dotnet test ...Chat.Server.Tests.csproj --no-build` | **475/475 passed** (36s) |
| Protocol | `dotnet test Tests/UnitTests/Chat.Protocol.Tests/Chat.Protocol.Test.csproj --no-build` | **49/49 passed** |
| Client | `dotnet test Tests/UnitTests/Chat.Client.Tests/Chat.Client.Tests.csproj --no-build` | **63/63 passed** |

Total: **587 passed, 0 failed, 0 skipped.**

Note: one transient failure of
`MessagingSchemaIntegrationTests.ExistingAccountsAndConversations_Unchanged_AfterMigration`
occurred during an intermediate run, caused by a momentarily-orphaned
conversation row (id 5314) in the shared database — the same leak class this
task eliminates for GH tests. The row no longer exists; two consecutive full
runs after that passed 475/475. The new isolated GH tests cannot cause this
class of leak (they never write to `securechat_test`).

## 11. Changed Files

1. `Tests/IntegrationTests/Chat.Server.Tests/GlobalHistoryIsolationTests.cs` (new)
2. `Tests/IntegrationTests/Chat.Server.Tests/EfRepositoryIntegrationTests.cs` (modified)
3. `AgentReport/M4_T5_3_TEST_ISOLATION_REPORT.md` (new, this report)

## 12. Git Commits

| Commit | File |
|---|---|
| `9d0d87f` | `Tests/IntegrationTests/Chat.Server.Tests/GlobalHistoryIsolationTests.cs` |
| `af1c85d` | `Tests/IntegrationTests/Chat.Server.Tests/EfRepositoryIntegrationTests.cs` |
| (this commit) | `AgentReport/M4_T5_3_TEST_ISOLATION_REPORT.md` |

## 13. Remaining Risks

1. **CREATE/DROP DATABASE privileges**: the test runner's PostgreSQL role
   (`postgres`) must have `CREATEDB` privilege. This holds for the local dev
   setup; a hardened CI role would need explicit grants.
2. **Runtime cost**: each isolated test pays ~3–5s for CREATE DATABASE +
   9 migrations + DROP. Acceptable for 7 regression tests; not a pattern to
   copy for large suites.
3. **Shared-DB flake class persists for other suites**: other integration
   classes still share `securechat_test` (by design, with unique prefixes and
   FK-safe cleanup). The transient `MessagingSchemaIntegrationTests` failure in
   §10 shows residual cross-class sensitivity remains possible there; out of
   scope for M4-T5.3.
4. **Parallel runs of the same class**: xUnit runs tests in a class
   sequentially, so per-test databases never collide. If a future runner
   parallelizes within the class, the GUID-based names still prevent
   collisions.

## 14. Final Verdict

**PASS.** GH-T01..GH-T07 are now fully isolated: they run on a fresh,
production-identical schema, depend on zero pre-existing rows, genuinely prove
the end-of-history condition (GH-T03), clean up even on failure, and leave zero
database residue. EF Core query correctness re-verified with no production
changes. All 587 tests across the three suites pass.

Per task instructions: M4-T5 is **not** frozen; M4-T6 is **not** started.
Awaiting review and approval.
