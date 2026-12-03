# M1-T3.2 Interim Report — Handler Registry & DI (test harness hang persists)

**Date:** 2026-12-04
**Branch:** `userGUIdev`
**Task:** M1-T3 (approved M1 plan) — server handler registry, DI, incremental handler extraction
**Status:** ⚠️ **Implementation complete and building; server test suite still hangs after first fix attempt — NOT committed, NOT accepted.** Supersedes `M1_T3_1_REPORT.md`.

---

## 1. What changed since M1-T3.1

### 1.1 AGENTS.md updated (per user instruction)
- **Milestone status:** M0 Audit marked COMPLETED and APPROVED; audit-only approval gate removed.
- **Testing rules (permanent) added:** no PostgreSQL in unit tests; no production config changes for tests; no test-only abstractions without architectural justification; hard timeouts + guaranteed disposal for any real resource in test harnesses; full suites run before reporting; a task is not complete until its tests pass.
- **Git rules strengthened:** verify staged content (`git status --short`, `git diff --cached --stat`) before committing; one logical change per commit; imperative-mood messages; never commit secrets/`bin/`/`obj/`/test output; do not commit half-verified changes — report the blocker instead.
- All existing architecture and development rules preserved.

### 1.2 Test harness fix attempt #1 (applied, unverified)
`TestSession.ReadOutgoingAsync` rewritten to use `Task.WhenAny(readTask, Task.Delay(5s))` instead of `CancellationTokenSource.CancelAfter` — because `SslStream.ReadAsync` frequently does not honor cancellation tokens on socket-backed streams, the previous 10 s timeout never fired and the await blocked forever. The new approach returns/fails after 5 s regardless of SslStream behavior.

**Result: unverified.** The verification test run was cancelled by the user before completion. The hang may also originate *before* any read (see §2).

## 2. Hang analysis (current best diagnosis)

**Symptom:** `dotnet test Chat.Server.Tests` prints only "A total of 1 test files matched" and never completes. Reproducible with `xUnit.MaxParallelThreads=1` and with file-redirected output. Zero test results — not even failures.

**Ruled out:**
| Suspect | Evidence against |
|---|---|
| Handler/DI logic | Pre-fake run failed fast with clean `Unable to resolve service` errors — container wiring works |
| PostgreSQL | Fakes only; no connection strings in test project |
| Build | 8/8 projects, 0 warnings; protocol suite 30/30 unaffected |
| xUnit parallelism | Hang persists with `MaxParallelThreads=1` |

**Prime suspect — `TestSessionFactory` (real TLS per test):**
1. **TLS handshake stall (strongest candidate):** `Task.WaitAll(handshakeClient, handshakeServer)` on a socket-backed `SslStream` pair with an in-memory self-signed cert can block indefinitely. Because the output shows *zero* completed tests (not "some passed, then hang"), the block likely occurs during the **first session creation**, before any test assertion runs.
2. **`SslStream.ReadAsync` ignoring cancellation** — fixed in §1.2 but unverified.
3. **Send-loop/disposal race** — `CompleteSending()` + `SendLoop.Wait(2s)` ordering can stall if a queued message is never drained.

## 3. Current state of deliverables

| Item | State |
|---|---|
| DI + Logging packages | ✅ Done |
| `MessageDispatcher` + version gate | ✅ Done |
| 4 handlers extracted (auth/register/chat/history) | ✅ Done, behavior-preserving |
| `IAccountRepository` / `IMessageRepository` seams | ✅ Done (M2 EF Core justification) |
| Fake-based tests (no PostgreSQL) | ✅ Written (8 dispatcher + 18 handler tests) |
| Build | ✅ 8/8, 0 warnings, 0 errors |
| Protocol tests | ✅ 30/30 |
| Server tests | ❌ HANG — harness issue, not logic |
| Git commits | ⏸ Blocked (rules: no commits until tests pass) |
| Final `M1_T3_REPORT.md` | ⏸ Blocked |

## 4. Proposed resolution (awaiting approval)

**Replace the real-TLS harness with an in-memory stream pair.** The cleanest option that does not weaken production security:

- Move the "session requires authenticated TLS" invariant out of `ClientSession`'s constructor and into `server.cs`'s connection path (where TLS is actually established and already verified via `SslStream.IsAuthenticated`/`IsEncrypted` checks).
- `ClientSession` then accepts any `Stream`; tests use connected in-memory stream pairs — no sockets, no handshake, no possible hang; each test runs in microseconds.
- Production behavior is unchanged: the server still only ever constructs sessions over verified `SslStream`s.

This satisfies the new Testing rule "hard timeout and guaranteed disposal" by eliminating the unbounded resource entirely rather than papering over it.

## 5. Remaining Risks

| Risk | Severity | Note |
|---|---|---|
| Server suite hang unresolved | **High** | Blocks completion; fix proposed in §4. |
| Runtime behavior unverified end-to-end | Medium | No live PostgreSQL + TLS client integration run in this task. |
| `ClientSession` constructor change | Low | Invariant relocation, not removal — server path still enforces TLS. Needs careful review. |

---

*End of M1-T3.2 interim report. No commits made; awaiting approval for the §4 harness replacement.*
