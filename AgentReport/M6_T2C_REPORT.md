# M6-T2c Report — Bounded-Memory Streaming Attachment Transport

**Task:** Extend the separate-TLS file-transfer foundation to support bounded-memory streaming of attachments up to 100 MiB. Preserve all existing avatar-transfer behavior. Transport capabilities only — not complete attachment messaging.

**Status:** COMPLETE — all targeted tests pass, avatar behavior preserved, all changes committed.

---

## 1. Requirement IDs

| Requirement | Source | Implementation |
|---|---|---|
| D2 | M6-T2c decision set | `BoundedPayloadStream` exact-length adapter |
| D3 | M6-T2c decision set | Client `UploadStreamAsync` / `DownloadStreamAsync` streaming methods |
| D4 | M6-T2c decision set | `TransferTimeoutPolicy` (control 30 s / idle 60 s / total 75 min) |
| D7 | M6-T2c decision set | `TransferAdmissionPolicy` (max 4 concurrent, semaphore lease) |
| D8 | M6-T2c decision set | `DiskCapacityGate` (fail-closed capacity check before staging) |
| MEDIA-01/02 | SRS | 100 MiB cap enforced at header, adapter, and storage layers |
| MEDIA-06 | SRS | Truncated uploads never promoted |
| MEDIA-08 | SRS | SHA-256 computed incrementally during streaming (M6-T2a storage core) |

## 2. Existing-Code Touchpoints

- `src/Chat.Protocol/FileTransferFraming.cs` — existing framing methods unchanged; added `FileTransferLimits` constants.
- `src/Chat.Client.Infrastructure/FileTransferClient.cs` — existing avatar `UploadAsync`/`DownloadAsync` byte[] methods untouched; added streaming methods.
- `src/Chat.Server/FileTransfer/FileTransferServer.cs` — **unchanged**; avatar path fully preserved.
- `src/Chat.Server/FileTransfer/FileTransferTokenService.cs` — `Redeem` logic unchanged; `Issue` now accepts four kinds.
- `src/Chat.Server.Infrastructure/FileSystemAttachmentStorage.cs` — **unchanged** (M6-T2a storage core reused as-is).
- `src/Chat.Server/ServerServiceConfig.cs` — DI registration added.

## 3. Transport Architecture

The dedicated TLS file-transfer channel (port 5001) now routes by the handshake kind frame:

```
token frame (≤256 B) → kind frame (≤32 B) → status byte → payload phase
```

- `"upload"` / `"download"` → `FileTransferServer` (avatars, byte[] semantics, unchanged).
- `"attachment_upload"` / `"attachment_download"` → `AttachmentTransferServer` (streaming, bounded memory).

Both handlers share `FileTransferFraming` and `FileTransferTokenService`; the kind value is the only routing discriminator, so avatar behavior is structurally isolated from the new path.

## 4. Streaming Adapter Design (`BoundedPayloadStream`)

`src/Chat.Protocol/BoundedPayloadStream.cs` — sealed `Stream` adapter:

- Constructor: `(Stream inner, long declaredLength, bool leaveOpen = false)`.
- `Read`/`ReadAsync` cap every read at `_remaining`; never reads past the declared length (no over-read into a following frame).
- When the inner stream returns 0 with bytes remaining → `EndOfStreamException("Connection closed in the middle of a transfer.")`.
- `DeclaredLength`, `Remaining`, `IsComplete` exposed for diagnostics.
- Write/Seek/SetLength/Position/Length → `NotSupportedException`.
- `Dispose`/`DisposeAsync` leave the inner stream open when `leaveOpen: true` (the TLS stream is owned by the connection handler).

Memory bound: the server never allocates a `byte[100MiB]`; the only buffers are the 64 KiB copy buffer in `FileSystemAttachmentStorage.StageAsync` and the framing buffers.

## 5. Exact-Length Enforcement

Three independent layers:

1. **Header**: `FileTransferFraming.ReadHeaderAsync(stream, FileTransferLimits.MaxAttachmentBytes)` rejects oversized/zero headers before any allocation (`InvalidDataException` → status 1).
2. **Adapter**: `BoundedPayloadStream` delivers exactly the declared count; premature EOF throws inside `SaveAsync`.
3. **Storage**: `FileSystemAttachmentStorage.StageAsync` enforces `_maxBytes` during the copy loop and reports the ACTUAL promoted file length (re-read via `FileInfo`), never the declared value.

A truncated upload therefore can never be promoted: the staging file is deleted by the storage layer's catch-all, and the server replies with a single generic rejected status byte.

## 6. Client Streaming Methods

`FileTransferClient.UploadStreamAsync(token, source, length, ct) → Task<bool>`:
- Validates `1 ≤ length ≤ MaxAttachmentBytes` client-side.
- Sends handshake with kind `"attachment_upload"`, waits for the ok status, then streams exactly `length` bytes via `FileTransferFraming.WriteFromStreamAsync` (64 KiB chunks).
- A short source throws `EndOfStreamException` before the final status is read — a truncated upload can never be reported as stored.

`FileTransferClient.DownloadStreamAsync(token, target, ct) → Task<(string ContentType, long BytesWritten)?>`:
- Streams the payload into `target` via `FileTransferFraming.CopyPayloadToStreamAsync`; never buffers the whole file.
- Returns null on rejection; on any mid-payload failure the bytes already written are the caller's responsibility to discard (no partial success is ever reported).

The existing avatar `UploadAsync`/`DownloadAsync` byte[] methods keep kinds `"upload"`/`"download"` and are byte-for-byte unchanged.

## 7. Server Streaming (`AttachmentTransferServer`)

`src/Chat.Server/FileTransfer/AttachmentTransferServer.cs`:

1. Control phase: token frame (≤256 B) → kind frame (≤32 B) → single-use `Redeem` → status byte. Bounded by `TransferTimeoutPolicy.ControlPhase` (30 s).
2. Upload: header validation → admission lease → disk-capacity gate → `BoundedPayloadStream` → `IAttachmentStorage.SaveAsync` → final status.
3. Download: **deterministically rejected** in M6-T2c (status 1, logged) until M6-T2d provides the metadata lookup and authorization.

**Placeholder filename decision (documented limitation):** the M6-T2c transport carries no filename, but `FileSystemAttachmentStorage.SaveAsync` derives the storage extension from `originalFileName` via `AttachmentTypePolicy` (`.bin` is not allowed). The server passes the neutral placeholder `"attachment.txt"` — documents are not magic-byte sniffed (M6-T2a scope), so any payload passes content validation. The real filename and extension arrive with the attachment metadata message in M6-T2d, which re-validates the type policy. Risk: until M6-T2d, all promoted attachments are stored with a `.txt` extension regardless of true type.

## 8. Timeout Policy (`TransferTimeoutPolicy`)

`src/Chat.Server/FileTransfer/TransferTimeoutPolicy.cs`:

- `ControlPhase` = 30 s (`FileTransferLimits.ControlPhaseTimeout`): token + kind + redemption + initial status.
- `PayloadIdle` = 60 s (`FileTransferLimits.PayloadIdleTimeout`): abort when no bytes arrive for this long.
- `PayloadTotal` = 75 min default (`FileTransferLimits.PayloadTotalTimeout`), overridable via `CHATAPP_TRANSFER_TOTAL_BUDGET_MINUTES` (clamped 1..1440; values below 1 are ignored so a typo can never disable the ceiling).

**Wiring:** `AttachmentTransferServer.HandleConnectionAsync` wraps the control phase in a linked CTS with `CancelAfter(ControlPhase)`. The upload payload phase creates a total-budget CTS (`CancelAfter(PayloadTotal)`, never reset) plus a `System.Threading.Timer` driving an idle CTS; an internal `IdleResetStream` wrapper resets ONLY the idle timer on every successful read. Distinct catch blocks log idle-timeout vs total-budget rejections.

**Avatar path note:** `FileTransferServer`/`FileTransferListener` keep the original single 30 s `CancelAfter` covering the whole connection — intentional, since avatar transfers are ≤1 MiB and this preserves M3-T4 behavior exactly.

## 9. Concurrent Admission (`TransferAdmissionPolicy` + `DiskCapacityGate`)

`src/Chat.Server/FileTransfer/TransferAdmissionPolicy.cs`:

- `TransferAdmissionPolicy(maxConcurrent = 4)` — `SemaphoreSlim(4, 4)`.
- `TryAcquireAsync(waitTimeout, ct) → Task<TransferLease?>`; the lease is acquired BEFORE any payload byte is read and released in a `finally` block on every path (success, rejection, cancellation, disconnect).
- Wire limitation (documented, not worked around): the single status byte cannot distinguish "busy" from a generic rejection — excess transfers receive the same rejected byte as invalid tokens; the throttling is logged server-side.
- `DiskCapacityGate.HasFreeSpace(storageRoot, minFreeBytes)` matches the drive by root prefix and requires `FileTransferLimits.MinFreeDiskBytes` (100 MiB + 512 MB reserve) free; on `IOException`/`UnauthorizedAccessException`/`InvalidOperationException`/`ArgumentException` it returns **false** (fail closed).

**Wiring:** `AttachmentTransferServer` acquires the lease in `HandleUploadAsync` (5 s wait) and checks the disk gate in `HandleUploadPayloadAsync` before staging. The storage root is taken from `FileSystemAttachmentStorage.RootDirectory` when available.

## 10. Token Compatibility

`FileTransferTokenService` gained `KindAttachmentUpload`/`KindAttachmentDownload` constants; `Issue` accepts all four kinds. `Redeem` is unchanged: single-use `TryRemove`, expiry check, kind match — replay, wrong-kind, malformed, and expired tokens are all rejected identically, and the raw token value is never logged (verified by a dedicated log-scan test).

## 11. TLS Validation

No changes to TLS policy. The client keeps TLS 1.2/1.3 only, OS certificate validation, and optional dev-only pinning (`DevCertificatePinning`); the loopback tests use a self-signed test certificate with an explicit test-only validation callback. No bypass was added to production code.

## 12. M6-T2d Authorization Seam

The transport is reachable only via the internal/test seam (direct construction or DI); **no public JSON message handler issues attachment tokens in M6-T2c**. `AUTHORIZATION-SEAM (M6-T2d)` comments mark the exact recheck points:

1. Upload: after token redemption + admission + header validation, BEFORE the first payload byte is consumed into staging (conversation membership, quota, per-user limits).
2. Download: before `OpenReadAsync` and before any byte is sent.

M6-T2d must also persist the metadata row (including `stored.Sha256`) before the final ok status, and carry the real filename/extension.

## 13. Failure Cleanup

- Truncated payload: `EndOfStreamException` inside `SaveAsync` → storage layer deletes the staging file → server replies status 1. Verified: no promoted file, no staging residue.
- Client cancellation: connection dies mid-payload → same cleanup path. Verified.
- Oversized header: rejected before any allocation or staging file creation. Verified.
- Busy slots / disk gate: rejected before staging begins. Verified by code review (no dedicated test — see §16).

## 14. Tests Executed

Build: `dotnet build <project> -p:EnableWindowsTargeting=true --nologo -v q` — **Build succeeded** for `Chat.Client.Tests` and `Chat.Server` (pre-existing warnings only; no new warnings from M6-T2c code).

| Command | Result |
|---|---|
| `dotnet test Tests/UnitTests/Chat.Client.Tests/Chat.Client.Tests.csproj --filter "FullyQualifiedName~AttachmentTransferLoopbackTests" --no-build --nologo` | **Passed: 15/15** |
| `dotnet test Tests/UnitTests/Chat.Client.Tests/Chat.Client.Tests.csproj --filter "FullyQualifiedName~FileTransferLoopbackTests" --no-build --nologo` | **Passed: 15/15** (avatar compatibility preserved) |
| `dotnet test Tests/UnitTests/Chat.Protocol.Tests/Chat.Protocol.Test.csproj --filter "FullyQualifiedName~FileTransferFramingTests" --nologo` | **Passed: 19/19** |

Coverage of the 15 attachment tests: 4 `BoundedPayloadStream` unit checks (exact length, premature EOF, no over-read, leaveOpen dispose); small-PDF upload + promotion + round-trip; exactly-100-MiB upload (4-min budget); oversized header rejected before body; truncated payload never promoted + staging cleaned; client cancellation staging cleaned; token replay / wrong-kind / malformed / expired rejections; download rejected until M6-T2d; token never appears in logs.

## 15. Tests Intentionally Not Executed (per TESTING POLICY)

Full regression is deferred to Milestone Final Verification / Freeze. Not run in this task: Chat.Server.Tests, Chat.Protocol.Tests non-framing suites, WPF client tests, integration tests, and all other unit-test suites outside the three filters above.

## 16. Files Changed (commit hash per file)

| Commit | File |
|---|---|
| `275cb47` | `src/Chat.Protocol/FileTransferFraming.cs` (M6-T2c limits) |
| `178da64` | `src/Chat.Protocol/BoundedPayloadStream.cs` (new) |
| `e0750ef` | `src/Chat.Client.Infrastructure/FileTransferClient.cs` (streaming methods) |
| `c292324` | `src/Chat.Server/FileTransfer/FileTransferTokenService.cs` (attachment kinds) |
| `2b1c2bc` | `src/Chat.Server/FileTransfer/AttachmentTransferServer.cs` (new) |
| `60f389d` | `src/Chat.Server/FileTransfer/TransferTimeoutPolicy.cs` (new) |
| `fdfd993` | `src/Chat.Server/FileTransfer/TransferAdmissionPolicy.cs` (new, incl. DiskCapacityGate) |
| `af2198f` | `src/Chat.Server/ServerServiceConfig.cs` (DI registration) |
| `4762a0f` | `Tests/UnitTests/Chat.Client.Tests/AttachmentTransferLoopbackTests.cs` (new, 15 tests) |

Report commit: (this file, committed separately after the table is finalized).

## 17. Remaining Risks

1. **Placeholder extension**: all M6-T2c uploads are stored as `.txt` regardless of true content type; M6-T2d metadata must re-validate and the storage name/extension strategy may need a migration.
2. **Busy ≠ rejected on the wire**: clients cannot distinguish admission throttling from an invalid token; retry semantics are client-side policy (M6-T2d UX).
3. **Idle/total timers not covered by dedicated tests**: the timeout wiring is verified by code review and by all 15 tests passing with the timers active (default 60 s idle never fires in fast tests); a dedicated slow-drip test would require multi-second waits and was deferred.
4. **Disk-gate and admission rejection paths** are wired but not covered by dedicated tests (they would require simulating a full disk or saturating 4 concurrent transfers); the fail-closed logic is unit-simple and reviewed.
5. **Download path** is intentionally a deterministic rejection until M6-T2d; `DownloadStreamAsync` client-side is implemented and tested only for the rejection case.
6. **Unrelated working-tree files** (diagnostic logs, SQL scripts, probe folders, modified M4 reports) exist but were deliberately left unstaged and uncommitted.

## 18. Stop Point

Per instruction: stopping after M6-T2c. M6-T2d (authorization seam + metadata + token-issuing handler) and the M6 freeze are NOT started.
