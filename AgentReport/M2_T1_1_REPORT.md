# M2-T1_1 Report — EF Core Baseline and Existing Database Schema (BLOCKED)

## Requirement
- **M2-T1**: Introduce EF Core and database migrations without losing existing data or breaking the current authentication and messaging logic.
- 17 sub-requirements including: inspect existing schema/repositories/config; create `Chat.Server.Infrastructure`; EF Core + PostgreSQL provider; `ChatDbContext`; map existing `accounts` table accurately; preserve usernames/hashes/auth behavior/protocol contracts; add missing `messages` table; additive migrations only; no `EnsureDeleted`/destructive init; isolated PostgreSQL test DB (Docker Compose); build + tests; commit; report.

## Status: BLOCKED — build does not compile, nothing committed

Per the permanent rules ("If a task is incomplete or blocked, do not commit half-verified changes; report the blocker instead"), **no commit was made** and no report was committed for this task. This document is the blocker record.

## Work completed (uncommitted in working tree)

| File | Change |
|---|---|
| `Chat.Server.Infrastructure/Chat.Server.Infrastructure.csproj` | **New.** net8.0 class library; references `Chat.Protocol` + EF Core 8.0.11, `Npgsql.EntityFrameworkCore.PostgreSQL` 8.0.11, `Microsoft.EntityFrameworkCore.Design` (PrivateAssets=all). **No reference to Chat.Server** (removed to break circular dependency). |
| `Chat.Server.Infrastructure/ChatDbContext.cs` | **New.** `AccountEntity` + `MessageEntity`; explicit mappings: `accounts` table (public schema, `UseIdentityAlwaysColumn()`, varchar(32)/bytea/integer/timestamptz, unique index on `normalized_username`, `NOW()` default) matching `schema.sql` exactly; `messages` table (`UseIdentityByDefaultColumn()`, FK to accounts with `DeleteBehavior.Restrict`, composite index on `(Id, SenderAccountId)`). |
| `Chat.Server.Infrastructure/EfAccountRepository.cs` | **New.** `IAccountRepository` impl via `IDbContextFactory<ChatDbContext>`; duplicate registration catches `DbUpdateException` with inner PostgresException `23505` → returns false. |
| `Chat.Server.Infrastructure/EfMessageRepository.cs` | **New.** `IMessageRepository` impl via `IDbContextFactory`; keyset pagination (`id < beforeId`), sender resolved by normalized username, page ordered oldest→newest. |
| `Chat.Server.Infrastructure/InfrastructureServiceConfig.cs` | **New.** `AddEfInfrastructure(connectionString)`: pooled `DbContextFactory` + repository registrations. |
| `Chat.Server/Chat.Server.csproj` | **Modified.** Adds `ProjectReference` to `Chat.Server.Infrastructure`. |
| `Chat.Server/ServerServiceConfig.cs` | **Modified.** Replaces direct Npgsql repository registrations with `services.AddEfInfrastructure(dbConnectionString)`. |
| `ChatApp.sln` | **Modified.** Registers `Chat.Server.Infrastructure` (manual edit with GUID `{2E8D4C61-9A3B-4F7E-B5C8-6D1A0E4F2B93}` to avoid `dotnet sln add` config noise). |

## Blocker: circular project dependency

**Symptom:** `Chat.Server.Infrastructure` fails to compile with CS0234/CS0246 (`Chat.Server.Auth`, `Chat.Server` types not found).

**Root cause (diagnosed via verbose MSBuild log analysis):**
- The Infrastructure code implements `IAccountRepository`, `IMessageRepository` and uses `AccountRecord`, `SavedMessage`, `PasswordHasher` — all of which live in `Chat.Server`.
- Adding `Infrastructure → Chat.Server` reference creates a **circular dependency** (`Chat.Server → Infrastructure → Chat.Server`) → MSB4006.
- Removing that reference (current state) means the Infrastructure compile receives **only NuGet + framework pack references** — verified: the `ResolveAssemblyReference` input list (177 assemblies) contains zero workspace DLLs (`ws=0 proto=0 chat=0` in log analysis; `Chat.Protocol.dll` arrives via its own ProjectReference, `Chat.Server.dll` does not exist for this compile).

**Identified fix (not applied):** move the contract types into `Chat.Server.Infrastructure` (which `Chat.Server` already references, so callers keep working):
1. Move `IAccountRepository` + `AccountRecord` and `IMessageRepository` + `SavedMessage` into `Chat.Server.Infrastructure` (namespace `Chat.Server.Infrastructure`); delete originals from `Chat.Server`.
2. Handle the `PasswordHasher` dependency in `EfAccountRepository` — simplest: move `PasswordHasher.cs` to Infrastructure too (pure crypto, no dependencies), or define `IPasswordHasher` in Infrastructure.
3. Update `using` directives across `Chat.Server` (`AuthenticationService`, handlers, `ServerServiceConfig`, old Npgsql repositories) and `Chat.Server.Tests` (`Fakes.cs`, `PasswordHasherTests.cs`, `MessageHandlerTests.cs`).
4. Rebuild `Chat.Server` to confirm 0 errors before continuing.

## Not started (blocked behind the fix)
- EF migration `InitialCreate` (needs `IDesignTimeDbContextFactory<ChatDbContext>` in Infrastructure to avoid requiring the `Chat.Server` exe + env vars at design time).
- Docker Compose PostgreSQL + integration tests (fresh migration, existing-schema compatibility, account persistence, message persistence, history retrieval, migration failure handling).
- Full solution build + all test suites green (regression baseline: Server 50, Protocol 30, Client 14).
- Commit + `AgentReport/M2_T1_REPORT.md`.

## Build/test evidence
```
dotnet build Chat.Server/Chat.Server.csproj -p:EnableWindowsTargeting=true
→ FAILED: CS0234/CS0246 in Chat.Server.Infrastructure (Chat.Server.Auth / Chat.Server types unresolved)
```
No test run was possible (build broken). Regression suites were last green at M1-T5 (50/30/14).

## Uncommitted working-tree state (verified via `git status --short`)
```
 M Chat.Server/Chat.Server.csproj
 M Chat.Server/ServerServiceConfig.cs
 M ChatApp.sln
?? Chat.Server.Infrastructure/
?? build-log.txt, compile-items.json, diag-output.txt, infra-log.txt,
   server-preprocessed.txt, test-output.txt   (temp debug files — never commit)
```
Last commit remains `4b1d567` (M1-T5 report). HEAD is clean of M2-T1 changes.

## Remaining risks
- The type-relocation fix touches `using` directives in ~8 files across `Chat.Server` and `Chat.Server.Tests`; regression risk is low but the full 50-test server suite must be re-run after the fix.
- `dotnet ef` tooling availability not yet verified; migration generation may require `dotnet tool install dotnet-ef` or use of the referenced `Microsoft.EntityFrameworkCore.Design` package.
- Docker availability in this environment not yet verified; if unavailable, integration tests against real PostgreSQL cannot run and this must be reported honestly rather than faked.
- Pre-existing uncommitted changes (`Chat.Client.Wpf/Chat.Client.Wpf.csproj`, `diag-output.txt`, `test-output.txt`) are unrelated and were left untouched.

## Not done (per instruction)
- M2-T2 not started.
