# Legacy-to-target migration guide

## Important
The coding agent has the actual repository. **Inspect it rather than trusting this snapshot**: the old text export `temp.txt` represented a prior codebase, not necessarily the latest commit. Paths and classes below are leads, not verified current state.

## Legacy snapshot
Projects observed (now under `src/` and `Tests/`): `Chat.Server`, `Chat.Client` console, `Chat.Client.Core`, `Chat.Client.Wpf`, `Chat.Protocol`, `Chat.Protocol.Tests`, `Chat.Server.Tests`, `PfxDiagnostic`. Existing functionality appeared to include TCP/TLS server, register/login with PBKDF2, global chat, online presence, PostgreSQL message history and WPF UI. No confirmed build/test run in this handoff.

| Legacy touchpoint | Target | Strategy / risk |
|---|---|---|
| `Chat.Protocol` JSON length-prefix framing | Typed, versioned shared contracts | Preserve framing; add DTOs and tests; avoid breaking old client/server simultaneously |
| `src/Chat.Server/server.cs` mixed dispatch/business logic | Chat.Server hosting + Core handlers/services | Extract one handler at a time; keep old routes working until replaced |
| `ChatHub` global broadcast | Unified MessagingService + conversation routing | Preserve old global chat during transition; decide data migration separately |
| `ClientSession` | Server-side in-memory SessionManager | Reuse identity/connection semantics; enforce single session and replacement |
| `AuthenticationService`, `PasswordHasher` | Core auth + infrastructure password/account implementation | Reuse PBKDF2 format and hashes; test compatibility before changing |
| `AccountRepository`, `MessageRepository` with Npgsql | EF Core repositories + migrations | Inspect existing schema/data; baseline migrations, no destructive reset |
| `Chat.Client.Wpf/ChatConnection.cs` | `Chat.Client.Infrastructure` | Move TLS networking behind interface; preserve WPF login/chat |
| `Chat.Client.Core/ChatClient.cs` | Application services + interfaces | Inspect legacy NetworkStream/non-TLS behavior; avoid shipping insecure client |
| `Chat.Client` console | Optional diagnostic harness | Keep until replacement tests prove redundant |
| `PfxDiagnostic` | Development certificate utility only | Never bypass certificate validation in deployed client |
| Existing tests | Expanded unit/integration suite | Run before changes; preserve existing framework if different |

## Audit checklist (first agent task, no edits)
1. `git status`, branch, solution tree, project references and target frameworks; list files and csproj packages.
2. Run `dotnet --info`, `dotnet restore`, `dotnet build`, `dotnet test` where environment supports; record exact failures and environment limitations.
3. Map TCP/TLS endpoints, framing, WPF networking, auth, session, global chat, persistence, schema and tests to real file paths.
4. Inspect database schema/migrations and whether test database can be isolated. Never run destructive migrations on real data.
5. Compare P0 requirements with existing behavior; label each `implemented`, `partial`, `missing`, or `unverified` with evidence.
6. Produce minimal migration sequence and first safe vertical slice; **stop for user approval before editing**.

## Safe migration sequence
A. Baseline and regression tests. B. Versioned typed protocol with compatibility tests. C. Extract server Core/Infrastructure and DI gradually. D. Extract client networking to Infrastructure. E. EF Core baseline and new schema without data loss. F. Auth/profile. G. Friends/blocking and direct private chat. H. Groups/invites/history. I. Media/presence/offline sync. J. Windows deployment/load/security tests.

## Avoid
Do not simultaneously replace transport, persistence and UI. Do not remove global chat until replacement works and migration policy approved. Do not claim proposed classes are already present. Do not mix P1 feature work into P0 stabilization.
