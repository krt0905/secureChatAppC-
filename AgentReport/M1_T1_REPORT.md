# M1-T1 Task Report — Remove Dead Code & Unnecessary Dependencies

**Date:** 2026-12-04
**Branch:** `userGUIdev`
**Task:** M1-T1 (approved M0 plan) — remove dead code and unnecessary dependencies without changing behavior
**Status:** ✅ Complete — awaiting user review. **M1-T2 NOT started.**

---

## 1. Pre-change Verification (evidence)

### 1.1 AuthMessageHandler reference check
`grep -r "AuthMessageHandler"` across the entire workspace returned matches **only** in:
- `Chat.Server/Auth/AuthMessageHandler.cs` (the class itself)
- `docs/M0_AUDIT_REPORT.md` (documentation)

**Conclusion:** zero code references → safe to delete. The class was never wired into `server.cs` dispatch; its `SendResultAsync` throws `NotImplementedException`.

### 1.2 WPF → Chat.Client.Core dependency check
- `Chat.Client.Wpf/Chat.Client.Wpf.csproj` line 4: `<ProjectReference Include="..\Chat.Client.Core\..." />`
- `Chat.Client.Wpf/MainWindow.xaml.cs` line 6: `using Chat.Client.Core;` — **located inside a `/* ... */` comment block (lines 1–44)** containing the old pre-TLS stub code. Not compiled.
- `ChatConnection.cs` uses `IAsyncDisposable` (BCL `System` namespace), not from Core.
- No other `ChatClient` / `Chat.Client.Core` symbol usage in WPF source.

**Conclusion:** no actual code dependency → reference removal is safe.

---

## 2. Files Changed

| File | Change | Reason |
|---|---|---|
| `Chat.Server/Auth/AuthMessageHandler.cs` | **DELETED** (via `git rm`) | Dead code: never referenced, `SendResultAsync` throws `NotImplementedException`. Eliminates risk of accidental wiring (risk R2 from M0 audit). |
| `Chat.Client.Wpf/Chat.Client.Wpf.csproj` | Removed `<ProjectReference>` to `Chat.Client.Core` | No code dependency exists (verified §1.2). Removes insecure legacy library from WPF dependency graph (risk R3). |

**Explicitly NOT changed (per instructions):**
- `Chat.Client.Core` project — **kept intact** (will become Application Layer)
- `MessageFraming.cs`, TCP/TLS code, `AuthenticationService`, `PasswordHasher`, `Database/schema.sql`, protocol contracts
- No new features, no new files

---

## 3. Build & Test Results (exact commands)

| Step | Command | Result |
|---|---|---|
| Restore | `dotnet restore ChatApp.sln -p:EnableWindowsTargeting=true` | ✅ 8/8 projects restored (WPF re-restored without Core reference) |
| Build | `dotnet build ChatApp.sln -p:EnableWindowsTargeting=true --no-restore` | ⚠️ **7/8 OK** — same as M0 baseline. `Chat.Client.Wpf` fails with `MSB4062 PresentationBuildTasks.dll incorrect format` — **pre-existing Linux limitation** (WPF XAML compile requires Windows), identical before and after this change. All other projects compile: Protocol, Server, Client (console), Client.Core, both test projects, PfxDiagnostic. |
| Tests | `dotnet test Chat.Protocol.Tests/Chat.Protocol.Test.csproj` | ✅ **6/6 passed** (47 ms) |
| Tests | `dotnet test Chat.Server.Tests/Chat.Server.Tests.csproj` | ✅ **3/3 passed** (1 s) |

**Regression check:** test counts identical to M0 baseline (6 + 3 = 9 passed, 0 failed). Server builds cleanly after `AuthMessageHandler` removal — confirming it was truly unreferenced.

---

## 4. WPF Compilation Verification

**UNVERIFIED on this environment.** `Chat.Client.Wpf` cannot compile on Linux/WSL (`MSB4062` — Windows-only WPF build tasks). This failure is **pre-existing and unrelated** to M1-T1 (it failed identically in the M0 baseline before any change).

**Required user action:** run on Windows:
```
dotnet build Chat.Client.Wpf/Chat.Client.Wpf.csproj
```
Expected: success. The only WPF change is a removed project reference; the removed assembly was never used by compiled WPF code.

---

## 5. Remaining Risks

| Risk | Severity | Note |
|---|---|---|
| WPF build unverified on Windows | Low | Change is reference-only; no compiled code touched. Verify with one Windows build command. |
| `Chat.Client.Core` still contains insecure plain-TCP `ChatClient` | Accepted | Per instruction #4, project kept for future Application Layer. Its insecure class remains but is now **unreferenced by any executable**. Cleanup/rewrite deferred to M1-T5. |
| `doc/*` deletions + untracked `docs/`, `AGENTS.md`, `.agents/` in git | Info | Pre-existing working-tree state from docs migration, untouched by this task. Commit strategy at user's discretion. |

---

## 6. Behavior Impact

**None.** No runtime code path changed:
- Deleted class was never invoked.
- Removed reference pointed to an assembly whose types were never used by compiled WPF code.
- Server, console client, protocol, tests: byte-identical behavior.

---

*End of M1-T1 report. Stopping here per instruction — awaiting review before M1-T2.*
