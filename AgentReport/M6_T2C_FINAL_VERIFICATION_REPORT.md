# M6-T2C FINAL VERIFICATION REPORT

**Task:** Verify attachment transport security boundaries, remove unsafe placeholder promotion behavior, and complete targeted timeout/admission tests.
**Branch:** `userGUIdev`
**Date:** 2026-02-27 (session date per workspace clock)
**Status:** COMPLETE — all verification objectives met; awaiting review before M6-T2c closure.

---

## 1. Reachability Findings (Authorization Audit)

Five questions were audited with source-level evidence. **Conclusion: no unauthorized production path exists.**

### 1.1 Is `AttachmentTransferServer` reachable from any production TLS listener?

**NO.** The production file-transfer listener is typed to the avatar handler only:

- `src/Chat.Server/server.cs` (wiring):
  ```csharp
  _ = FileTransferListener.RunAsync(fileListener, certificate, transferServer, shutdown.Token);
  ```
  `transferServer` here is a `FileTransferServer` (avatar transfers). `FileTransferListener.RunAsync` accepts a `FileTransferServer` parameter; an `AttachmentTransferServer` cannot be passed without a code change.
- `AttachmentTransferServer` is DI-registered (`ServerServiceConfig.cs`) but **no composition root, listener, or handler ever invokes `HandleConnectionAsync`** in production. It is reachable only via direct construction (tests) or DI resolution that nothing performs.

### 1.2 Does any production message handler issue attachment-kind tokens?

**NO.**

- `src/Chat.Server/Handlers/AvatarUploadTokenMessageHandler.cs` issues only `KindUpload` (`"upload"`).
- `src/Chat.Server/Handlers/AvatarDownloadTokenMessageHandler.cs` issues only `KindDownload` (`"download"`).
- No handler in the codebase issues `KindAttachmentUpload` (`"attachment_upload"`) or `KindAttachmentDownload` (`"attachment_download"`). Those constants are referenced only by `AttachmentTransferServer` itself and tests.

### 1.3 Can an avatar token be redeemed as an attachment kind (or vice versa)?

**NO.** `FileTransferTokenService.Redeem(token, kind)` performs an ordinal kind match:

```csharp
string.Equals(ticket.Kind, kind, StringComparison.Ordinal)
```

An avatar ticket (`Kind == "upload"`) redeemed against kind `"attachment_upload"` fails the comparison and returns `null` → rejected. This is additionally covered by the existing regression test `UploadStream_WrongKindToken_Rejected` (passing).

### 1.4 Is there any client-triggerable path that stores attachment bytes without conversation authorization?

**NO.** Because (a) the handler is unreachable from any production listener (1.1), and (b) no production token of the attachment kind can be issued (1.2), no client can reach the attachment storage path at all in M6-T2c. Conversation-level authorization for attachments remains an explicit M6-T2d seam, marked `AUTHORIZATION-SEAM` in `AttachmentTransferServer.cs` (upload: before first payload byte is consumed into staging; download: before `OpenReadAsync`).

### 1.5 Are transfer tokens single-use and kind-bound?

**YES.** `FileTransferTokenService.Redeem` uses `TryRemove` (single-use: a redeemed token is deleted before validation continues) and the ordinal kind match (1.3). Expiry is checked after removal, so a replayed or expired token is rejected identically.

**Audit verdict:** the M6-T2c transport is defense-in-depth only; it is not exposed to production clients. No unsafe production path required disabling beyond the placeholder fix in §2.

---

## 2. Placeholder-Path Correction

### Finding

`AttachmentTransferServer.HandleUploadPayloadAsync` promoted every admitted upload using the fabricated filename `"attachment.txt"`. The wire protocol carries no filename, so a promoted file's extension did not describe real content — an unsafe placeholder promotion path in production code.

### Correction

- Added an explicit **test-only seam**: `public bool AllowPromotingUploadsForTests { get; set; }` (default `false`), documented that production composition roots must never set it.
- Added an **upload availability gate** in `HandleUploadAsync` before admission control: when the seam is disabled (production default), the server writes the rejected status byte, logs `"uploads unavailable until M6-T2d"`, and returns — **no byte is read, no file is staged or promoted**.
- The promoting path now exists only behind the seam; the placeholder comment in the payload path states that production uploads never reach it.
- Removed a **duplicated disk-capacity gate** (was evaluated both before admission and again before staging; now only the pre-staging check remains — fail-closed semantics unchanged).
- No new wire protocol was introduced; the existing token/kind/status framing is unchanged.

### Regression tests (in `AttachmentTransferLoopbackTests`)

- `UploadStream_ProductionDefault_Rejected_NoPromotion` — a fresh server **without** the seam flag rejects a valid-token upload; nothing is promoted or staged.
- `UploadStream_ProductionDefault_NeverCreatesTxtFile` — no `*.txt` file ever appears in the storage root.

Both pass; the full loopback suite is 17/17.

### Real defects found and fixed by the verification tests

1. **Control-phase deadline leaked into the payload phase.** The 30 s control CTS token was passed into `HandleUploadAsync`/`HandleDownloadAsync`, so any transfer longer than 30 s would have been killed despite the 75 min total budget. Fixed: `HandleControlPhaseAsync` now receives both tokens; control reads/status writes use the control token, payload phases use the connection token.
2. **Idle/total budgets never reached storage.** `HandleUploadPayloadAsync` built `payloadCts` (idle + total linked) but passed the raw connection token to `_storage.SaveAsync`, so a stalled upload would never be reaped during staging. Fixed: `SaveAsync(..., payloadCts.Token)`.

---

## 3. Timeout Test Results

New suite `Tests/UnitTests/Chat.Client.Tests/AttachmentTimeoutAdmissionTests.cs` — all durations injected via `TransferTimeoutPolicy`; no test waits 60 s/75 min; every await is bounded.

| Test | Injected budgets | Result |
|---|---|---|
| `ControlTimeout_NeverSentToken_ConnectionReaped` | Control 500 ms | PASS — server logs "control phase timed out" (asserted via collecting logger; the loopback harness keeps the SslStream open, so the wire cannot show the reap) |
| `PayloadIdleTimeout_StalledUpload_RejectedAndCleaned` | Idle 500 ms | PASS — stalled upload rejected; no promoted/staging residue |
| `PayloadTotalTimeout_SlowDrip_RejectedDespiteProgress` | Idle 2 s, Total 1 s | PASS — progress keeps resetting idle, total budget still reaps |
| `SlowButActiveTransfer_Succeeds_WithTinyIdleBudget` | Idle 300 ms, Total 30 s | PASS — slow-but-active sender completes; exactly one promoted file |
| `CancellationDuringTransfer_ServerCleansUp` | Idle 10 s, Total 30 s; client cancels at 200 ms | PASS — client disposal forces server-side EOF; no promoted/staging residue |

Cleanup assertion after every timeout: nothing promoted, staging directory empty (`AssertNoPromotedOrStagedFilesAsync` with bounded polling).

---

## 4. Admission Test Results

| Test | Scenario | Result |
|---|---|---|
| `Admission_FourConcurrentAdmitted_FifthRejected` | 4 stalled uploads hold all 4 permits (bounded poll until `AvailableSlots == 0`); 5th upload rejected (`false`) after its 5 s admission wait | PASS |
| `Admission_PermitReleasedAfterSuccess` | maxConcurrent 1; first upload succeeds; permit released; second upload (fresh client + accept) admitted | PASS |
| `Admission_PermitReleasedAfterFailure` | Truncated payload (declared 10 000, sent 1 000) → client throws; client disposed → server observes EOF → permit released; second upload admitted | PASS |
| `Admission_PermitReleasedAfterCancellation` | Client cancels mid-payload; client disposed; permit released | PASS |
| `DiskGate_SufficientSpace_Allowed` | `minFreeBytes: 1` on temp volume | PASS |
| `DiskGate_InsufficientSpace_Rejected` | `minFreeBytes: long.MaxValue / 2` | PASS |
| `DiskGate_UndeterminableCapacity_FailsClosed` | Unresolvable path → rejected (fail-closed) | PASS |

**Suite total: 12/12 passing.**

Note on test determinism: the permit-release tests initially failed because the client, after its own exception, left the TCP connection open — the server then correctly waited out its (long) idle budget before releasing the lease. The tests now dispose the client to force EOF, making the server's failure path deterministic. This is test-harness behavior, not a server defect: the server's `finally { lease.Dispose(); }` releases the permit on every path.

---

## 5. Files Changed

| File | Change |
|---|---|
| `src/Chat.Server/FileTransfer/AttachmentTransferServer.cs` | Upload availability gate (`AllowPromotingUploadsForTests`, default reject); control-token/payload-token separation fix; `payloadCts.Token` passed to `SaveAsync`; duplicate disk gate removed; doc comments updated |
| `Tests/UnitTests/Chat.Client.Tests/AttachmentTransferLoopbackTests.cs` | Fixture sets the test-only seam; 2 new production-default rejection regression tests |
| `Tests/UnitTests/Chat.Client.Tests/AttachmentTimeoutAdmissionTests.cs` | NEW — 12 timeout/admission/disk-gate verification tests with injected budgets and loopback TLS harness |
| `AgentReport/M6_T2C_FINAL_VERIFICATION_REPORT.md` | NEW — this report |

---

## 6. Commit Hashes

| Commit | File | Message |
|---|---|---|
| `b55799b` | `src/Chat.Server/FileTransfer/AttachmentTransferServer.cs` | Gate attachment uploads behind test-only seam and fix payload timeout wiring |
| `eac7260` | `Tests/UnitTests/Chat.Client.Tests/AttachmentTransferLoopbackTests.cs` | Add production-default upload rejection regression tests |
| `ad0a702` | `Tests/UnitTests/Chat.Client.Tests/AttachmentTimeoutAdmissionTests.cs` | Add timeout and admission verification tests for attachment transport |
| *(this commit)* | `AgentReport/M6_T2C_FINAL_VERIFICATION_REPORT.md` | Add M6-T2c final verification report |

Each commit contains exactly one file (verified via `git diff --cached --stat` before each commit). Unrelated working-tree clutter (logs, SQL probes, probe folders, modified M4 reports) was left unstaged.

---

## 7. Remaining Risks

1. **Busy ≠ rejected on the wire.** Admission overflow and invalid tokens produce the same rejected status byte; a client cannot distinguish throttling from auth failure. Logged server-side only. Acceptable for M6-T2c; revisit if clients need backoff signaling.
2. **Downloads are deterministic rejections** until M6-T2d provides ticket payload (storage id), metadata lookup and download authorization.
3. **M6-T2d obligations (marked `AUTHORIZATION-SEAM` in code):** real filename + approved type from the issuing handler, conversation-membership authorization recheck before first payload byte / before `OpenReadAsync`, claim-bound tokens, metadata persistence (including `stored.Sha256`) before final ok.
4. **The test-only seam is a footgun:** `AllowPromotingUploadsForTests` is a public settable property. DI never sets it, but a future composition-root mistake would re-enable fabricated-extension promotion. Consider an internal setter or assembly-scoped visibility in M6-T2d.
5. **Control-timeout reap is observable only server-side** (log), because the connection close is not propagated through the loopback harness; production clients will observe the TCP close normally.
6. **Not executed in this task (per targeted-testing policy):** full solution test run, integration/security/performance suites, server build of dependent projects beyond what the test build pulled in. The four targeted suites below are the verification scope.

---

## 8. Recommendation for M6-T2c Closure

**Recommend APPROVAL of M6-T2c** (transport layer), conditional on review of this report:

- All verification objectives met: no unauthorized production path (§1), unsafe placeholder promotion removed and regression-proven (§2), timeout matrix green with injected budgets (§3), admission matrix green including fail-closed disk gate (§4).
- Two real defects (control-token leak, storage token bypass) were found and fixed by the verification tests — evidence the verification was substantive.
- Targeted regression evidence (exact commands, all green):
  - `dotnet test Tests/UnitTests/Chat.Client.Tests/Chat.Client.Tests.csproj --filter "FullyQualifiedName~AttachmentTransferLoopbackTests" --no-build` → **17/17 passed**
  - `dotnet test Tests/UnitTests/Chat.Client.Tests/Chat.Client.Tests.csproj --filter "FullyQualifiedName~AttachmentTimeoutAdmissionTests" --no-build` → **12/12 passed**
  - `dotnet test Tests/UnitTests/Chat.Client.Tests/Chat.Client.Tests.csproj --filter "FullyQualifiedName~FileTransferLoopbackTests" --no-build` → **15/15 passed**
  - `dotnet test Tests/UnitTests/Chat.Protocol.Tests/Chat.Protocol.Test.csproj --filter "FullyQualifiedName~FileTransferFramingTests"` → **19/19 passed**
- Closure should record the M6-T2d obligations in §7.3 as entry criteria for the next task.

**Next step:** STOP — awaiting review. Do not start M6-T2d; do not freeze M6.
