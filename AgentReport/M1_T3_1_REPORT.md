# M1-T3.1 Interim Report — Server Handler Registry & DI (test harness blocked)

**Date:** 2026-12-04
**Branch:** `userGUIdev`
**Task:** M1-T3 (approved M1 plan) — server handler registry, DI, incremental handler extraction
**Status:** ⚠️ **Implementation complete and building; server test suite hangs — NOT committed, NOT accepted.** This is an interim report (M1-T3.1), not the final M1-T3 report.

---

## 1. Requirement IDs & Existing-Code Touchpoints

- **SDD/SAD M1:** "Server handler extraction", "DI", "single receive loop".
- **Existing touchpoints:** `Chat.Server/server.cs` (inline dispatch — the entire auth/chat/history message handling was inline in the connection loop), `AuthenticationService`, `AccountRepository`, `MessageRepository`, `ChatHub`, `ClientSession`.
- **User constraint added mid-task:** handler/dispatcher unit tests must run **without PostgreSQL**; use fakes; no dummy connection strings; no production config changes; no test-only abstractions beyond what's justified.

## 2. Implementation Summary

### 2.1 DI and logging
- `Chat.Server.csproj`: added `Microsoft.Extensions.DependencyInjection` 8.0.1, `Microsoft.Extensions.Logging` 8.0.1, `Microsoft.Extensions.Logging.Console` 8.0.1.
- `ServerServiceConfig.cs` (NEW): composition root. Registers repositories (as interfaces), `PasswordHasher`, `AuthenticationService`, `ChatHub`, all handlers, and `MessageDispatcher`. Console logging with single-line format.

### 2.2 Handler registry
- `Handlers/MessageHandlerBase.cs` (NEW): `IMessageHandler` interface, `MessageContext` (session + connection cancellation token), abstract base with typed payload access and **required-field validation** (`TryGetPayload<T>(msg, out payload, params string[] required)`) — necessary because .NET 8 `System.Text.Json` binds missing JSON properties to defaults without throwing.
- `Handlers/MessageDispatcher.cs` (NEW): maps message type → handler; throws on duplicate registration; **rejects unsupported protocol versions** with an `error` envelope before any handler runs; returns `false` for unknown types (caller falls through to the legacy auth-required response, preserving behavior).

### 2.3 Handlers extracted (behavior-preserving)
| Handler | Message type | Behavior preserved |
|---|---|---|
| `Handlers/AuthMessageHandler.cs` | `auth.login` (+ `auth.register` via delegation) | already-authenticated rejection, credential validation, register/login flows, hub join, `already_online` handling, presence.list + presence.changed broadcast |
| `Handlers/RegisterMessageHandler.cs` | `auth.register` | delegates to `AuthMessageHandler` (shared logic, two wire types) |
| `Handlers/ChatMessageHandler.cs` | `chat.send` | auth required, text required, 1–4000 chars, save-then-broadcast, generic DB error (no detail leak) |
| `Handlers/HistoryMessageHandler.cs` | `history.get` | auth required, default limit 50 / clamp 50, beforeId validation, keyset pagination (fetch limit+1, drop oldest), generic DB error |

All handlers emit **byte-identical wire JSON** to the previous inline code (same anonymous-object shapes / same DTO field names).

### 2.4 server.cs rewiring
- Top-level: builds `ServiceCollection` → `ServiceProvider`; resolves `IAccountRepository`, `ChatHub`, `MessageDispatcher`.
- Connection loop: TLS handshake and session creation unchanged; message loop now calls `dispatcher.DispatchAsync(context, message)`.
- `finally` block: hub leave + presence broadcast preserved (now via `ChatMessageExtensions.Create`).
- Removed dead helpers (`TryReadCredentials`, `SendAuthResult`, `SendError`, `CreateMessage`) — logic moved into handlers.

### 2.5 DB-free test seam (per user constraint)
- `Auth/IAccountRepository.cs` (NEW), `IMessageRepository.cs` (NEW): narrow persistence interfaces. **Justification:** these are the natural M2 EF Core migration seams (per DECISION_OVERRIDES "Data access: EF Core target"), not test-only abstractions.
- `AccountRepository` / `MessageRepository` now implement the interfaces; `AuthenticationService` and handlers depend on interfaces only.
- `server.cs` disposes via cast to concrete `AccountRepository` (interface intentionally excludes lifetime concerns).

## 3. Files Changed

| File | Change |
|---|---|
| `Chat.Server/Chat.Server.csproj` | MODIFIED — DI + Logging packages |
| `Chat.Server/ServerServiceConfig.cs` | NEW — composition root |
| `Chat.Server/Handlers/MessageHandlerBase.cs` | NEW — `IMessageHandler`, `MessageContext`, base class |
| `Chat.Server/Handlers/MessageDispatcher.cs` | NEW — registry + version gate |
| `Chat.Server/Handlers/AuthMessageHandler.cs` | NEW — auth.login/auth.register handler |
| `Chat.Server/Handlers/RegisterMessageHandler.cs` | NEW — auth.register delegation |
| `Chat.Server/Handlers/ChatMessageHandler.cs` | NEW — chat.send handler |
| `Chat.Server/Handlers/HistoryMessageHandler.cs` | NEW — history.get handler |
| `Chat.Server/Auth/IAccountRepository.cs` | NEW — account persistence interface |
| `Chat.Server/IMessageRepository.cs` | NEW — message persistence interface |
| `Chat.Server/Auth/AccountRepository.cs` | MODIFIED — implements `IAccountRepository` |
| `Chat.Server/MessageRepository.cs` | MODIFIED — implements `IMessageRepository` |
| `Chat.Server/Auth/AuthenticationService.cs` | MODIFIED — depends on `IAccountRepository` |
| `Chat.Server/server.cs` | MODIFIED — DI wiring, dispatcher loop, dead helpers removed |
| `Chat.Server.Tests/Fakes.cs` | NEW — in-memory `FakeAccountRepository`, `FakeMessageRepository` (no DB) |
| `Chat.Server.Tests/MessageDispatcherTests.cs` | NEW — 8 dispatcher tests |
| `Chat.Server.Tests/MessageHandlerTests.cs` | NEW — 18 handler tests (fakes only) |
| `Chat.Server.Tests/TestSessionFactory.cs` | NEW — real-TLS session harness (**suspected hang source**) |
| `AGENTS.md`, `.agents/skills/*/SKILL.md` | MODIFIED — permanent Git/Report rules (per user instruction) |

**Not changed:** `MessageFraming.cs`, `Chat.Protocol/*` (M1-T2 files untouched), `Chat.Client*`, `Database/schema.sql`, TLS/certificate code.

## 4. Build Results

| Command | Result |
|---|---|
| `dotnet build ChatApp.sln -p:EnableWindowsTargeting=true --no-restore` | ✅ **8/8 projects, 0 warnings, 0 errors** (incl. WPF on Windows) |

## 5. Test Results

| Suite | Result |
|---|---|
| `dotnet test Chat.Protocol.Tests/Chat.Protocol.Test.csproj --no-build` | ✅ **30/30 passed** (M1-T2 suite, unaffected) |
| `dotnet test Chat.Server.Tests/Chat.Server.Tests.csproj --no-build` | ❌ **HANGS** — no test results produced (see §6) |

## 6. Current Blocker — test harness hang

**Symptom:** `dotnet test Chat.Server.Tests` produces only "A total of 1 test files matched" and never completes — reproducible with `xUnit.MaxParallelThreads=1` and with output redirected to a file. Exit code 1 after manual kill.

**Diagnosis (probable):** `TestSessionFactory` creates a **real TCP socket pair + real TLS handshake + real `ClientSession` send loop** per test. `ClientSession` requires an authenticated `SslStream` by design (good security invariant), so the harness cannot be trivially faked. Tests whose handler path sends no response (or where the send loop races disposal) block on `MessageFraming.ReadAsync` until the 10 s timeout — and the harness appears to deadlock beyond that (likely socket/stream disposal ordering in `TestSession.Dispose` or the send loop holding the stream).

**Not the cause:** handler logic and DI — the earlier run (before fakes) failed fast with clean DI resolution errors, proving container wiring works; the hang appeared only after the harness rewrite.

**Planned fix (next step, pending approval):** replace the real-TLS harness with a non-blocking approach — either hard-timeout + fail-fast reads with guaranteed stream disposal, or (preferred, smaller surface) extract a minimal `ISessionSink`-style capture only if `ClientSession`'s TLS requirement can be relaxed for tests without weakening production invariants. No production code changes for test convenience (per user constraint #4).

## 7. Git Status

**Nothing committed for M1-T3 yet** — per the permanent Git rules, commits wait until tests pass. Working tree contains all files listed in §3 plus pre-existing unrelated changes (M1-T2 protocol files, doc/ deletions, README) which will be **excluded** from M1-T3 commits.

## 8. Remaining Risks

| Risk | Severity | Note |
|---|---|---|
| Server test suite hangs | **High** | Blocks task completion; harness redesign needed (§6). |
| Runtime behavior unverified end-to-end | Medium | Build passes and handler logic is line-by-line ported, but no integration run against a live PostgreSQL + TLS client has been done in this task. |
| `IAccountRepository`/`IMessageRepository` interfaces | Low | Justified as M2 seams; slight API surface growth. |
| `server.cs` dispose cast to `AccountRepository` | Low | Works but slightly inelegant; revisit when DI lifetime ownership is revisited. |
| DTO required-field validation is reflection-based | Low | Per-call reflection in `TryGetPayload`; negligible at chat message rates but could be cached later. |

## 9. Next Steps (awaiting approval)

1. Fix `TestSessionFactory` hang (§6 plan).
2. Rerun full server suite to green.
3. Commit M1-T3 changes in small staged commits (no `git add .`).
4. Write final `AgentReport/M1_T3_REPORT.md` with commit hashes.

---

*End of M1-T3.1 interim report. No commits made; awaiting approval to fix the test harness.*
