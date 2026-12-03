# M2-T1 Report — EF Core Baseline and Existing Database Schema

**Status:** COMPLETED (with one environment limitation, see Risks)
**Commits:** `0bac787` (Core refactor + Infrastructure), `24add50` (migration + factory + compose), `6ef834b` (earlier blocker report)

## 1. Requirement IDs / Touchpoints

- M2-T1: Introduce EF Core + migrations without losing data or breaking auth/messaging.
- SAD v1.0 layering: `Chat.Server.Core` (domain + interfaces) ← `Chat.Server.Infrastructure` (PostgreSQL/EF) ← `Chat.Server` (composition root).

## 2. Blocker and Resolution

The initial attempt hit an MSB4006 circular dependency: `Chat.Server.Infrastructure` implements `IAccountRepository`/`IMessageRepository` and uses `AccountRecord`/`SavedMessage`/`PasswordHasher`, which lived in `Chat.Server` — while `Chat.Server` references Infrastructure. Blocker report committed as `6ef834b`.

Per user directive, resolved by introducing **Chat.Server.Core** (SAD v1.0 compliant) — NOT by moving contracts into Infrastructure.

## 3. Implementation

### New project: `Chat.Server.Core` (net8.0, zero package/project references)

Moved from `Chat.Server` (namespace `Chat.Server.Auth` / `Chat.Server` → `Chat.Server.Core` / `Chat.Server.Core.Auth`):

| Type | New file |
|---|---|
| `IAccountRepository` | `Chat.Server.Core/Auth/IAccountRepository.cs` |
| `IMessageRepository` | `Chat.Server.Core/IMessageRepository.cs` |
| `AccountRecord` | `Chat.Server.Core/Auth/AccountRecord.cs` |
| `SavedMessage` | `Chat.Server.Core/SavedMessage.cs` |
| `PasswordHasher` (PBKDF2-SHA256, 600k iter) | `Chat.Server.Core/Auth/PasswordHasher.cs` |
| `AuthValidation` | `Chat.Server.Core/Auth/AuthValidation.cs` |
| `RegisterRequest`/`LoginRequest`/`AuthResult` | `Chat.Server.Core/Auth/AuthMessages.cs` |
| `AuthenticationService` | `Chat.Server.Core/Auth/AuthenticationService.cs` |
| `AccountNormalizer.NormalizeUsername` | `Chat.Server.Core/Auth/AccountNormalizer.cs` (new shared helper) |

Deleted from `Chat.Server`: `Auth/` folder (5 files), `IMessageRepository.cs`, `MessageRepository.cs` (the legacy Npgsql `AccountRepository`/`MessageRepository` classes were removed — they were already unregistered from DI in favor of the EF implementations; `server.cs` disposal switched to `IAsyncDisposable`).

### `Chat.Server.Infrastructure` (new, committed in `0bac787`)

- References: `Chat.Protocol`, `Chat.Server.Core`, EF Core 8.0.11, Npgsql.EntityFrameworkCore.PostgreSQL 8.0.11, Design 8.0.11 (PrivateAssets).
- `ChatDbContext`: `accounts` mapped byte-for-byte to existing schema (`GENERATED ALWAYS AS IDENTITY`, varchar(32), bytea, timestamptz, unique `normalized_username`); `messages` added additively (FK Restrict, composite index for keyset pagination).
- `EfAccountRepository` / `EfMessageRepository`: behavior-identical to the Npgsql originals (unique-violation → `false`, keyset pagination, clamp 1–50).
- `InfrastructureServiceConfig.AddEfInfrastructure`: pooled context factory + repository registrations.
- `ChatDbContextFactory` (`IDesignTimeDbContextFactory`): lets `dotnet ef` run without the server or `CHATAPP_DB`.

### Bug fixes made during the move

- `EfAccountRepository` referenced a nonexistent `PasswordHasher.PasswordData` type → fixed to deconstruct the tuple `var (hash, salt, iterations) = hasher.HashPassword(password)`.
- `server.cs` hard-cast to `AccountRepository` for disposal → replaced with `IAsyncDisposable` check.

### Wiring

- `Chat.Server.csproj`: references `Chat.Server.Core` + `Chat.Server.Infrastructure`.
- `ServerServiceConfig`: `AddEfInfrastructure(dbConnectionString)` + Core usings.
- `ChatApp.sln`: `Chat.Server.Core` added manually (GUID `C7A1F3E2-5B4D-4A8C-9E6F-1D2C3B4A5F6E`); a duplicate entry created by `dotnet sln add` was removed.

## 4. Migration

`dotnet ef migrations add InitialCreate` (dotnet-ef 8.0.11) → `Chat.Server.Infrastructure/Migrations/`:
- `20261203194436_InitialCreate.cs` (+ Designer) and `ChatDbContextModelSnapshot.cs`.
- Up: creates `accounts` + `messages` in schema `public`, unique index, FK Restrict, keyset index. Down: drops both tables.
- **No `EnsureDeleted`, no destructive operations.**

**Baseline note for existing databases:** a database that already has the `accounts` table must NOT apply `InitialCreate` as-is (it would fail on the existing table). Baseline it by inserting the migration row into `__EFMigrationsHistory` first, or apply on a fresh database only. Documented in Risks.

## 5. Build / Test Evidence

| Command | Result |
|---|---|
| `dotnet build ChatApp.sln -p:EnableWindowsTargeting=true` | **0 errors** (2 pre-existing warnings: CS8600 in AuthMessageHandler, xUnit1031 in SessionManagerTests) |
| `dotnet test Chat.Server.Tests` | **Passed 50/50** |
| `dotnet test Chat.Protocol.Tests` | **Passed 30/30** |
| `dotnet test Chat.Client.Tests` | **Passed 14/14** |

## 6. Changed Files

- Added: `Chat.Server.Core/*` (9 files), `Chat.Server.Infrastructure/*` (5 + 3 migration files + factory), `docker-compose.yml`
- Deleted: `Chat.Server/Auth/*` (5), `Chat.Server/IMessageRepository.cs`, `Chat.Server/MessageRepository.cs`
- Modified: `Chat.Server.csproj`, `ServerServiceConfig.cs`, `server.cs`, 4 handlers, 3 test files, `ChatApp.sln`

## 7. Remaining Risks

1. **Docker unavailable on this machine** — `docker` is not installed, so the Docker Compose PostgreSQL integration tests (fresh migration, existing-schema compat, account/message persistence, history retrieval) could NOT be executed. `docker-compose.yml` is provided; integration tests are deferred until Docker (or a reachable PostgreSQL) is available. No integration results are claimed.
2. **Existing-database baseline** — applying `InitialCreate` to a database that already has `accounts` will fail; must be baselined via `__EFMigrationsHistory` (documented above).
3. `messages` table does not yet exist in the current database; it will be created by the migration on first deployment.
4. Legacy Npgsql repository classes were removed (they were already unregistered); if a rollback path is ever needed, they exist in git history.
