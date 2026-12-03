# M0 Baseline Audit Report — SecureChatApp Academic Edition

**Date:** 2026-12-04
**Branch:** `userGUIdev` (up to date with origin, HEAD `054866b`)
**Auditor:** Coding agent (read-only, no source modified)
**Status:** ✅ Audit complete — awaiting user approval of migration plan

---

## 1. Environment & Build Evidence

| Check | Command | Result |
|---|---|---|
| SDK | `dotnet --info` | .NET SDK 8.0.134, Linux ubuntu.22.04-x64 (WSL) |
| Git | `git status` | Clean tracked tree; untracked: `AGENTS.md`, `docs/`, `.agents/`; deleted: `doc/*` (old docs) |
| Restore | `dotnet restore ChatApp.sln -p:EnableWindowsTargeting=true` | ✅ All 8 projects restored |
| Build | `dotnet build ChatApp.sln -p:EnableWindowsTargeting=true --no-restore` | ⚠️ **7/8 projects build OK.** `Chat.Client.Wpf` FAILS on Linux: `MSB4062 PresentationBuildTasks.dll incorrect format` (WPF XAML compile requires Windows). Expected limitation, not a code defect. |
| Tests | `dotnet test Chat.Protocol.Tests` | ✅ **6/6 passed** (54 ms) |
| Tests | `dotnet test Chat.Server.Tests` | ✅ **3/3 passed** (1 s) |
| DB tools | `psql` not installed; Docker 29.10.0 available | PostgreSQL must run via Docker for integration work |

**Environment limitation (honest disclosure):** WPF project cannot be compiled or run in this Linux/WSL environment. WPF verification must happen on Windows (user's side) or via a Windows CI runner. All other projects verified on Linux.

---

## 2. Solution Structure (as-is)

```
ChatApp.sln
├── Chat.Protocol            (net8.0)      — shared framing + message DTO
├── Chat.Server              (net8.0, Exe) — TLS server + auth + persistence (Npgsql)
│   ├── Auth/                              — 6 files (auth domain)
│   └── Database/schema.sql                — 1 table only
├── Chat.Client              (net8.0, Exe) — console client (TLS)
├── Chat.Client.Core         (net8.0)      — legacy non-TLS client library
├── Chat.Client.Wpf          (net8.0-windows, WinExe) — WPF UI (TLS)
├── Chat.Protocol.Tests      (xUnit)       — 6 tests
├── Chat.Server.Tests        (xUnit)       — 3 tests
└── PfxDiagnostic            (net8.0, Exe) — self-signed cert generator
```

**Project reference graph:**
```
Chat.Protocol ← Chat.Client ← (nothing)
Chat.Protocol ← Chat.Client.Core ← Chat.Client.Wpf
Chat.Protocol ← Chat.Client.Wpf
Chat.Protocol ← Chat.Server ← Chat.Server.Tests
Chat.Protocol ← Chat.Protocol.Tests
```

**NuGet packages:** Npgsql 10.0.3 (Server only), xUnit 2.5.3 + Microsoft.NET.Test.Sdk 17.8.0 + coverlet 6.0.0 (test projects). No DI container, no logging framework, no EF Core, no mapping library.

---

## 3. Component Inventory (verified file-by-file)

### 3.1 Chat.Protocol (shared contract)
| File | Content | Notes |
|---|---|---|
| `chatMessage.cs` | `ChatMessage { Type, RequestId, Payload:JsonElement }` | Untyped payload — target requires strongly-typed DTOs |
| `MessageFraming.cs` | 4-byte BE length prefix + UTF-8 JSON; 1 MiB cap; `ReadExactlyAsync` handles fragmentation | ✅ Solid, tested, matches target framing baseline |

### 3.2 Chat.Server
| File | Content | Notes |
|---|---|---|
| `server.cs` (~640 lines, top-level program) | Env config (`CHATAPP_DB`, `CHATAPP_PFX_PATH`, `CHATAPP_PFX_PASSWORD`), TLS listener :5000, **monolithic message dispatch** (auth + history + chat.send inline), presence broadcast | ⚠️ Technical debt: switch-style dispatch, no handler registry, no DI, business logic in host layer |
| `ChatHub.cs` | `ConcurrentDictionary<string,ClientSession>` global broadcast; `TryJoin/Leave/GetOnlineUsers/Broadcast` | Global chat model — target needs conversation routing |
| `ClientSession.cs` | Bounded channel (100) outgoing queue, TLS-required constructor, thread-safe auth state (`Interlocked`) | ✅ Good foundation for SessionManager |
| `MessageRepository.cs` | Npgsql raw SQL: `SaveAsync` (INSERT…RETURNING), `GetHistoryAsync` (keyset pagination, `beforeId`, limit+1 hasMore) | ⚠️ References `public.messages` table **which does not exist in schema.sql** |
| `Auth/AccountRepository.cs` | Register (unique-violation → false), FindByUsername, `NormalizeUsername` (trim+upper) | Raw SQL, target = EF Core |
| `Auth/AuthenticationService.cs` | RegisterAsync/LoginAsync with validation + PBKDF2 verify | ✅ Logic reusable |
| `Auth/AuthMessageHandler.cs` | **`SendResultAsync` throws `NotImplementedException`** — dead code path | ❌ Broken/incomplete class (not wired into server.cs dispatch) |
| `Auth/AuthMessages.cs` | `RegisterRequest/LoginRequest/AuthResult` records | ✅ Reusable |
| `Auth/AuthValidation.cs` | Username 3–32 ASCII; password 12–128 | ✅ Reusable |
| `Auth/PasswordHasher.cs` | PBKDF2-HMAC-SHA256, 600k iterations, 16B salt, 32B hash, `FixedTimeEquals`, iteration bounds 100k–2M | ✅ Production-quality, tested |
| `Database/schema.sql` | **ONLY `accounts` table** (9 lines) | ❌ `messages` table missing — server history queries will fail at runtime |

### 3.3 Clients
| File | Content | Notes |
|---|---|---|
| `Chat.Client/client.cs` (~570 lines) | Console: TLS, register/login, global chat, `/history`, `/history more`, presence display | ✅ Works against current server; monolithic top-level program |
| `Chat.Client.Core/ChatClient.cs` | **Plain TCP, NO TLS**, `chat.join` protocol (server no longer supports) | ❌ **Dead + insecure legacy** — WPF references it but only uses namespace |
| `Chat.Client.Wpf/ChatConnection.cs` | TLS client, auth request/response correlation, single receive loop, write lock | ✅ Good — future `Chat.Client.Infrastructure` seed |
| `Chat.Client.Wpf/MainWindow.xaml(.cs)` | Login/register UI → opens ChatWindow on success | ✅ Functional (code-behind, not MVVM) |
| `Chat.Client.Wpf/ChatWindow.xaml(.cs)` | Chat UI, history paging, presence list, dedup by messageId | ✅ Functional (code-behind, not MVVM) |
| `PfxDiagnostic/Program.cs` | Self-signed cert CN=localhost + SAN loopback/IPv6 | ✅ Dev utility only |

### 3.4 Tests
| File | Coverage |
|---|---|
| `testChatprotocol.cs` | Framing: fragmented reads, multiple messages, invalid length, invalid JSON, truncated stream (6 tests) |
| `PasswordHasherTests.cs` | Hash+verify correct, wrong password fails, unique salts (3 tests) |

---

## 4. P0 Feature Matrix (evidence-based)

Legend: ✅ implemented · 🟡 partial · ❌ missing · ⬜ unverified (cannot test in this env)

| # | P0 Requirement (SRS ID) | Status | Evidence |
|---|---|---|---|
| 1 | Register (AUTH-01) | ✅ | `AuthenticationService.RegisterAsync` + `AccountRepository.RegisterAsync`; PBKDF2 600k iter |
| 2 | Login (AUTH-02) | ✅ | `AuthenticationService.LoginAsync`; canonical username from DB |
| 3 | Logout (AUTH-03) | ❌ | No logout message type anywhere in protocol/server |
| 4 | Password hashing (AUTH-04) | ✅ | `PasswordHasher.cs` + 3 passing tests |
| 5 | Single active session (AUTH-09) | 🟡 | `hub.TryJoin` rejects duplicate online account, but old session is NOT revoked/replaced — second login just fails |
| 6 | Login rate limiting (AUTH-10) | ❌ | No rate limiter exists |
| 7 | TLS transport (SEC-01/02) | ✅ | Server `AuthenticateAsServerAsync` TLS 1.2/1.3; clients validate certs; no bypass found |
| 8 | Server-side authorization (SEC-03) | 🟡 | Auth required for chat/history; but global-chat model has no per-conversation authorization |
| 9 | Block user (SEC-13) | ❌ | No block concept in schema or code |
| 10 | Profile: display name (USER-02) | ❌ | No profile table/endpoint |
| 11 | Avatar (USER-03) | ❌ | No file transfer at all |
| 12 | Theme (USER-06) | ❌ | Hard-coded colors in XAML |
| 13 | User search (FRIEND-01) | ❌ | No search endpoint |
| 14 | Friend requests (FRIEND-02..07) | ❌ | No friendship tables/endpoints |
| 15 | Private 1-1 chat (CHAT-01) | ❌ | Only GLOBAL broadcast chat exists (`ChatHub.Broadcast` to all) |
| 16 | Conversation list (CHAT-03) | ❌ | No conversations table |
| 17 | Group chat (GROUP-01..09) | ❌ | No group concept |
| 18 | Send images (MEDIA-01) | ❌ | No file channel |
| 19 | Send documents (MEDIA-02) | ❌ | No file channel |
| 20 | File download (MEDIA-06) | ❌ | No file channel |
| 21 | 100 MB limit (MEDIA-08) | ❌ | No file channel |
| 22 | Message persistence (HIST-01) | 🟡 | `MessageRepository.SaveAsync` exists BUT `messages` table missing from schema.sql → **runtime failure** |
| 23 | Load history (HIST-02/03) | 🟡 | Keyset pagination implemented; same missing-table blocker |
| 24 | Per-conversation history (HIST-04) | ❌ | No conversations |
| 25 | Online status (NOTI-01) | ✅ | presence.list / presence.changed working |
| 26 | In-app notification (NOTI-03) | 🟡 | Messages arrive live; no notification surface |
| 27 | Unread count (NOTI-04) | ❌ | No read cursor |
| 28 | Link detection (UTIL-02) | ❌ | Plain text rendering |
| 29 | Copy message (UTIL-04) | ⬜ | WPF ListBox default copy — needs Windows verification |
| 30 | Search conversations (UTIL-09) | ❌ | — |
| 31 | Auto-scroll (UTIL-10) | ✅ | `ScrollIntoView` on new message |
| 32 | Resizable UI (UTIL-11) | ✅ | MinWidth/MinHeight set |
| 33 | Internet connectivity (NET-01) | ⬜ | TLS + TCP implemented; Internet demo not performed |
| 34 | Trusted TLS cert (NET-04) | 🟡 | Self-signed only; no CA/trusted cert story |
| 35 | Connection timeout (NET-06) | ✅ | 15 s auth timeout; framing EOF handling |
| 36 | Offline delivery (NET-08) | 🟡 | History fetch on login exists (global room only) |
| 37 | Message sync (NET-09) | 🟡 | `/history more` paging; no per-conversation sync |
| 38 | Error handling (NET-11) | ✅ | Typed exceptions handled both sides |
| 39 | Server logging (ADMIN-01) | 🟡 | Console.WriteLine only; no structured logging |
| 40 | DB migration (ADMIN-03) | ❌ | Single raw schema.sql; no migration tooling |
| 41 | Config management (ADMIN-05) | 🟡 | 3 env vars; no config file |

**P0 scorecard: 9 ✅ · 10 🟡 · 20 ❌ · 2 ⬜** — roughly **25% of P0 surface implemented**, concentrated in auth + transport + global chat.

---

## 5. Gap vs Target Architecture

| Target (SAD/SDD) | Current | Gap |
|---|---|---|
| `Chat.Server.Core` + `Chat.Server.Infrastructure` layers | Single `Chat.Server` project, logic in `server.cs` | Project split + DI + handler registry |
| `Chat.Client.Infrastructure` | Networking inside WPF (`ChatConnection.cs`) | Extract to new project behind interfaces |
| Strongly-typed DTOs + versioned envelope | `Payload:JsonElement` free-form | Protocol v2 DTOs + compat tests |
| Handler registry dispatcher | Monolithic if/else in `server.cs` | Registry keyed by message type |
| EF Core + 13-table schema | Npgsql raw SQL + 1 table | EF Core baseline migration (additive) |
| Unified conversations (PRIVATE/GROUP) | Global broadcast room | New schema + MessagingService |
| SessionManager (replace-on-login) | ChatHub join-reject | Session semantics change |
| MVVM client | Code-behind | ViewModel extraction (incremental) |
| Separate TLS file channel | None | New connection type + streaming |
| Structured logging | Console.WriteLine | Microsoft.Extensions.Logging |

---

## 6. Technical Debt & Migration Risks

### Critical (blocks P0)
| ID | Risk | Impact | Mitigation |
|---|---|---|---|
| R1 | **`messages` table missing from schema.sql** while `MessageRepository` queries it | History/chat.send crash at runtime on fresh DB | Add table in first migration (M2) |
| R2 | `AuthMessageHandler.SendResultAsync` throws `NotImplementedException` | Dead code; confusing; may be wired by mistake | Delete or complete during M1 handler extraction |
| R3 | `Chat.Client.Core.ChatClient` uses plain TCP + obsolete `chat.join` | Insecure legacy referenced by WPF | Remove reference; keep assembly until M1-D |

### High
| ID | Risk | Impact | Mitigation |
|---|---|---|---|
| R4 | Monolithic `server.cs` (~640 lines) mixes host/TLS/dispatch/business | Every feature touches same file → merge conflicts, untestable | Extract one handler at a time (M1) |
| R5 | Untyped `JsonElement` payload | No compile-time contract; versioning impossible | Typed DTOs with compat layer (M1-B) |
| R6 | No DB migration tooling | Schema drift; destructive edits likely | EF Core migrations from M2 |
| R7 | WPF not buildable on Linux CI | Cannot verify UI changes in this env | Windows build step on user side / CI |
| R8 | Global chat data migration undefined | Existing messages may be lost | DECISION_OVERRIDES flags this as unresolved — needs user decision |

### Medium
- No DI container → manual wiring grows unmanageable (M1).
- Console `WriteLine` logging; no correlation IDs (M1).
- `ChatHub` uses `Client.Dispose()` on full queue — abrupt, no graceful backpressure (M1).
- No integration test DB; tests are unit-only (M2+).
- `X509KeyStorageFlags.UserKeySet` may fail on non-Windows server (works here, but target is Windows — fine).
- Self-signed cert only; trusted TLS for Internet demo unresolved (M7).

---

## 7. Proposed Incremental Refactoring Plan

**Sequencing principle:** stabilize → typed protocol → layer extraction → persistence → features. Each task = small PR, tests pass, rollback possible.

---

### M1-T1 — Remove dead/insecure legacy code
| Field | Detail |
|---|---|
| **Objective** | Eliminate broken `AuthMessageHandler` and insecure `Chat.Client.Core` reference from WPF |
| **Existing files** | `Chat.Server/Auth/AuthMessageHandler.cs` (delete), `Chat.Client.Wpf/Chat.Client.Wpf.csproj` (remove ProjectReference to Core) |
| **New files** | None |
| **Dependencies** | None — first task |
| **Risks** | Low. WPF only uses `Chat.Protocol` types; Core is unreferenced in code (verified by grep) |
| **Acceptance** | Solution builds; all 9 tests pass; WPF still compiles on Windows |
| **Tests** | Existing 9 tests must pass; no new tests needed |

### M1-T2 — Typed protocol DTOs + versioned envelope
| Field | Detail |
|---|---|
| **Objective** | Strongly-typed contracts per SDD §3 while keeping wire compatibility |
| **Existing files** | `Chat.Protocol/chatMessage.cs`, `MessageFraming.cs` (extend, don't break) |
| **New files** | `Chat.Protocol/Contracts/` (Envelope, AuthRequests/Results, ChatSend, HistoryGet/Result, Error), `Chat.Protocol/MessageFramingV2.cs` (optional) |
| **Dependencies** | None |
| **Risks** | Wire format must stay compatible with old client+server during transition; camelCase policy preserved |
| **Acceptance** | Old console client still talks to old server; new DTOs serialize to identical JSON |
| **Tests** | New protocol tests: DTO round-trip, JSON compat snapshot, version field handling |

### M1-T3 — Server handler registry + DI skeleton
| Field | Detail |
|---|---|
| **Objective** | Replace monolithic dispatch in `server.cs` with registry; introduce Microsoft.Extensions.DependencyInjection + Logging |
| **Existing files** | `Chat.Server/server.cs` (slim down), `ChatHub.cs`, `ClientSession.cs` (wire via DI) |
| **New files** | `Chat.Server/Hosting/ConnectionDispatcher.cs`, `Chat.Server/Handlers/IChatHandler.cs`, `Handlers/AuthHandler.cs`, `Handlers/HistoryHandler.cs`, `Handlers/ChatSendHandler.cs`, `Chat.Server/appsettings.json` |
| **Dependencies** | M1-T2 (typed DTOs) |
| **Risks** | Behavior regression in auth/history/chat flows; mitigated by extracting ONE handler per commit with manual smoke test |
| **Acceptance** | Old console client: register→login→send→history all still work end-to-end |
| **Tests** | Unit tests per handler (fake session); integration smoke script; existing tests pass |

### M1-T4 — SessionManager (replace-on-login semantics)
| Field | Detail |
|---|---|
| **Objective** | AUTH-09: new login revokes old session instead of rejecting second login |
| **Existing files** | `ChatHub.cs` (TryJoin logic), `server.cs` (login path), `ClientSession.cs` |
| **New files** | `Chat.Server/Core/SessionManager.cs` + unit tests |
| **Dependencies** | M1-T3 |
| **Risks** | Presence broadcast semantics change (old client sees offline→online transitions) |
| **Acceptance** | Second login succeeds; first connection receives push + is closed gracefully |
| **Tests** | Unit: replace, revoke-on-disconnect, thread-safety. Integration: two logins same account |

### M1-T5 — Client Infrastructure extraction
| Field | Detail |
|---|---|
| **Objective** | Move TLS networking out of WPF into `Chat.Client.Infrastructure` behind interfaces (SAD §3) |
| **Existing files** | `Chat.Client.Wpf/ChatConnection.cs` (move), `MainWindow.xaml.cs`, `ChatWindow.xaml.cs` (consume interface) |
| **New files** | `Chat.Client.Infrastructure/` project: `TlsChatConnection.cs`, `IChatTransport.cs`, `ChatClient.Core` replaced by app services |
| **Dependencies** | M1-T2 |
| **Risks** | WPF not buildable here — needs Windows verification step after each commit |
| **Acceptance** | WPF login/chat flows unchanged from user perspective |
| **Tests** | Transport unit tests with loopback TLS; manual WPF smoke on Windows |

### M2-T1 — EF Core baseline + missing `messages` table (fixes R1)
| Field | Detail |
|---|---|
| **Objective** | Introduce EF Core + migrations; add `messages` table that code already expects; keep `accounts` data |
| **Existing files** | `Chat.Server/Chat.Server.csproj` (add EF Core packages), `MessageRepository.cs`, `AccountRepository.cs` (gradual port) |
| **New files** | `Chat.Server.Infrastructure/` project, `Migrations/`, `ChatDbContext.cs`, docker-compose.yml for PostgreSQL |
| **Dependencies** | M1-T3 |
| **Risks** | **Data loss if done wrong** — additive-only migrations, never `EnsureDeleted`; baseline migration snapshots existing schema |
| **Acceptance** | Existing accounts survive; history queries stop crashing; rollback = drop new tables only |
| **Tests** | Migration test on scratch DB; repository integration tests against Docker PostgreSQL |

### M2-T2 — Unified conversation schema (PRIVATE/GROUP)
| Field | Detail |
|---|---|
| **Objective** | 13-table target schema subset needed for private chat: conversations, conversation_members, messages (rework), blocked_users |
| **Existing files** | `MessageRepository.cs` (rewrite onto new schema) |
| **New files** | EF entities + migrations; `MessagingService`, `ConversationService` in Server.Core |
| **Dependencies** | M2-T1 |
| **Risks** | Global chat compatibility — old global room kept readable during transition (needs user decision per DECISION_OVERRIDES unresolved item) |
| **Acceptance** | Two users exchange private messages over TLS; block prevents delivery |
| **Tests** | Integration: private pair uniqueness race, block direction, keyset pagination |

### M3+ — Feature slices (auth hardening → profile → friends → groups → files)
Follow IMPLEMENTATION_PLAN.md M3–M6. Each feature = vertical slice with SRS requirement IDs, acceptance tests, doc update. Detailed task breakdown will be produced per-milestone after M2 foundation is stable.

---

## 8. Recommended First Task

**M1-T1 (remove dead/insecure legacy)** — zero behavior change, unblocks clean M1 baseline, ~30 min work including test run.

Then **M1-T2 (typed DTOs)** as first substantive change.

---

## 9. Open Questions for User (blockers requiring decisions)

1. **Global chat migration policy** (R8): keep legacy global room alongside new private/group model, archive it, or migrate messages into a system conversation? *(DECISION_OVERRIDES explicitly defers this)*
2. **WPF build verification**: confirm you can run `dotnet build` on Windows after M1-T1/T5, or should I set up a Windows CI job?
3. **PostgreSQL for development**: OK to add `docker-compose.yml` (PostgreSQL 16) to the repo for integration tests?
4. **Approval**: May I proceed with M1-T1 + M1-T2 after your review?

---

*End of M0 audit. No source code was modified. Evidence: commands and outputs in §1.*
