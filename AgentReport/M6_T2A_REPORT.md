# M6-T2a Report — Attachment Storage Core

**Task type:** IMPLEMENTATION · **Branch:** `userGUIdev` · **Date:** 2026-12-09
**Scope:** Reusable attachment filesystem storage foundation only. No migrations, no protocol changes, no handlers, no WPF UI, no notifications.

---

## 1. Requirement coverage

| Task requirement | Where implemented | Status |
|---|---|---|
| Storage abstraction | `src/Chat.Server.Core/Files/IAttachmentStorage.cs` | ✅ |
| Filesystem attachment storage | `src/Chat.Server.Infrastructure/FileSystemAttachmentStorage.cs` | ✅ |
| Streaming writes (bounded 64 KiB) | `StageAsync` copy loop | ✅ |
| Streaming reads (no full buffering) | `OpenReadAsync` → `FileStream` in `AttachmentReadStream.Content` | ✅ |
| Temporary staging | `staging/stage-{guid}.part`, `FileMode.CreateNew` | ✅ |
| Atomic promotion | `File.Move(staging → final)` after validation | ✅ |
| SHA-256 incremental | `IncrementalHash` in the same copy loop | ✅ |
| File-size validation | 100 MiB enforced during streaming; zero-byte rejected; actual size re-read from promoted file | ✅ |
| File-type validation | `AttachmentTypePolicy` allowlist + image magic bytes | ✅ |
| Secure storage paths | Strict storage-id shape check before any `Path.Combine` | ✅ |
| Failure cleanup | `TryDelete` staging + final on every failure path | ✅ |
| Startup orphan-cleanup support | `CleanupStaleStagingAsync` (staging only) | ✅ |
| Unit tests | 52 tests, all green | ✅ |

**Not implemented (per scope):** migrations, metadata persistence, protocol changes, upload/download handlers, WPF UI, notifications, M6-T2b+.

## 2. Architecture changes

Layering preserved — Core has no filesystem code and no Infrastructure dependency:

- **Core** (`Chat.Server.Core/Files/`): `IAttachmentStorage` (5 methods), result records `StoredAttachment` / `AttachmentReadStream`, error codes `AttachmentErrorCodes` (`invalid_file_name`, `unsupported_file_type`, `file_too_large`, `empty_file`, `invalid_content`, `truncated_stream`, `storage_unavailable`, `file_not_found`), and `AttachmentTypePolicy` (pure rules, no I/O).
- **Infrastructure** (`Chat.Server.Infrastructure/`): `FileSystemAttachmentStorage` — the only new I/O component. `FileSystemAvatarStorage` was **not modified** (no shared defect found).
- Authorization is explicitly **not** part of storage (interface doc states it belongs to the Server layer, M6-T2d).

## 3. Storage API design

```csharp
Task<StoredAttachment> SaveAsync(Stream content, string originalFileName, CancellationToken ct = default);
Task<AttachmentReadStream?> OpenReadAsync(string storageName, CancellationToken ct = default);
Task<bool> DeleteAsync(string storageName, CancellationToken ct = default);
Task<bool> DeleteIfExistsAsync(string storageName, CancellationToken ct = default);   // M6-T2d compensation hook
Task<int> CleanupStaleStagingAsync(TimeSpan staleAfter, Action<string, Exception>? onError = null, CancellationToken ct = default);

sealed record StoredAttachment(string StorageName, string ContentType, long SizeBytes, string Sha256);
sealed record AttachmentReadStream(string StorageName, string ContentType, long SizeBytes, Stream Content);
```

- `SaveAsync` takes a caller `Stream` (never `byte[]`) so the future transfer server can stream straight from the TLS connection.
- `OpenReadAsync` returns `null` for a missing file (deterministic, no exception) and throws `ArgumentException` for an invalid storage id.
- Physical paths are never exposed through the public API (only `RootDirectory`/`StagingDirectory` for diagnostics/tests).

## 4. Validation policy

- **Size:** `MaxAttachmentBytes = 104857600` (100 MiB). Zero-byte rejected (`empty_file`); limit enforced **during** the copy loop (`totalWritten + read > _maxBytes` ⇒ `file_too_large`), so a lying declared size cannot bypass it; the returned `SizeBytes` is re-read from the promoted file (actual bytes).
- **Type:** case-insensitive allowlist `.jpg .jpeg .png .webp .pdf .txt .docx .xlsx .pptx`; `.jpeg` normalizes to `.jpg` in storage ids. Unsupported ⇒ `unsupported_file_type` before any I/O.
- **Content:** image extensions are magic-byte verified via the existing `ImageFormatValidator.DetectContentType` on the first 16 bytes **before** staging I/O (mismatch ⇒ `invalid_content`); documents are never parsed/executed/rendered (M6-T2a scope).
- **Content-Type:** always derived server-side (magic bytes for images, extension map for documents); client-supplied Content-Type is never trusted.
- **Filename:** `originalFileName` is metadata only — used solely for the extension decision, never a path component. The allowlist is documented as NOT malware detection.

## 5. Streaming implementation

- Bounded 64 KiB buffer (`FileTransferFraming.StreamCopyBufferSize`) — no allocation ever scales with file size.
- First read (16 bytes) sniffs magic bytes before anything is written.
- Copy loop: read ≤ 64 KiB → size check → `WriteAsync` to staging → `AppendData` to the hasher. Truncated sources simply end the loop (actual size = bytes received); a stream that ends before any byte is `empty_file`.
- Reads use `ReadAsync(buffer, ct)` so cancellation propagates into the source stream.

## 6. SHA-256 implementation

- `IncrementalHash.CreateHash(HashAlgorithmName.SHA256)` fed inside the same copy loop — **no second read pass**, no full-file buffering.
- Digest returned as 64-character lowercase hex in `StoredAttachment.Sha256`, ready for the future `attachments.sha256` column (M6-T2b migration; not created here).
- Documented as integrity only, not authentication.

## 7. Staging and promotion

- Staging: `{root}/staging/stage-{guid}.part`, opened with `FileMode.CreateNew` (never overwrites).
- Promotion: `Directory.CreateDirectory(partition)` then `File.Move(staging, final)` — atomic rename on the same volume (staging and final share the root). Final layout: `{root}/{ab}/{storageName}` where `ab` = first two hex chars of the storage id.
- The final file is invisible until validation succeeds; the storage id is returned only after successful promotion.
- No message or DB row is created here (M6-T2d coordinates promotion with PostgreSQL).

## 8. Cleanup behavior

- **Per-failure:** every exception path deletes the staging file (and a partially promoted final file) via best-effort `TryDelete`; the original exception propagates.
- **Startup sweep:** `CleanupStaleStagingAsync(staleAfter)` enumerates only the staging directory, touches only `stage-*.part`-shaped names, deletes files older than the threshold, reports per-file errors through the `onError` callback (never crashes the server), and **never touches final promoted files**. Default conservative threshold 24 h; startup-only per D8.
- **Future reconciliation interface:** `DeleteIfExistsAsync` is the compensation hook for M6-T2d's DB-failure cleanup; final-file orphan reconciliation (needs `attachments` metadata) is documented as M6-T2d work.

## 9–10. Files changed and commits (one file per commit)

| Commit | File |
|---|---|
| `8b79b23` | `src/Chat.Server.Core/Files/IAttachmentStorage.cs` (new, 150 lines) |
| `a8b4366` | `src/Chat.Server.Core/Files/AttachmentTypePolicy.cs` (new, 107 lines) |
| `5499b1c` | `src/Chat.Server.Infrastructure/FileSystemAttachmentStorage.cs` (new, 475 lines) |
| `95bf2d4` | `Tests/IntegrationTests/Chat.Server.Tests/FileSystemAttachmentStorageTests.cs` (new, 748 lines) |
| `1a5f9e7` | `docs/DECISION_OVERRIDES.md` (storage policy + D1–D9 recorded, +10 lines) |

Each commit verified with `git diff --cached --stat` = exactly 1 file. No push performed.

## 11. Build and test results

| Command | Result |
|---|---|
| `dotnet build ChatApp.sln -p:EnableWindowsTargeting=true --nologo -v q` | **Build succeeded**, 0 errors |
| `dotnet test Tests/UnitTests/Chat.Protocol.Tests/Chat.Protocol.Test.csproj --no-build` | **49/49 passed** |
| `dotnet test Tests/UnitTests/Chat.Client.Tests/Chat.Client.Tests.csproj --no-build` | **63/63 passed** |
| `dotnet test Tests/IntegrationTests/Chat.Server.Tests/Chat.Server.Tests.csproj --no-build` (`CHATAPP_TEST_DB` = securechat_test) | **785/785 passed** (733 prior + 52 new) |

Total: **897/897**. `securechat_dev` untouched; storage tests use per-test temp directories only.

**Test coverage highlights (52 tests):** all 9 allowed types incl. case-insensitivity; unsupported/extensionless/trailing-dot rejection; image magic-byte mismatch; zero-byte; **exactly 100 MiB accepted and 100 MiB + 1 rejected via generated streams (no full-size allocations)**; bounded-buffer proof (8 KiB-chunk source); SHA-256 digest match + lowercase/length; staging created and emptied on success; partitioned layout; 8 concurrent uploads with distinct ids; no-overwrite; interrupted-stream, truncated-stream and cancellation cleanup; storage-id validation (traversal, drive letters, uppercase hex, wrong length, bad extension) for open/delete; missing-file semantics; stale-staging cleanup (removes stale, preserves recent, never deletes final files, reports locked-file errors); avatar-storage coexistence regression.

**Incident during testing (fixed):** the first run hung because `Save_CancellationDuringStreaming_CleansUp` used `Task.Delay(Timeout.Infinite, ct)` in the fake stream and the test never cancelled — the storage loop waited forever. Fixed by delivering one chunk then blocking on a **10-second-bounded** CTS (hard timeout per testing rules); hung testhosts were killed and the suite re-run green. No production code was changed for this.

## 12. Remaining risks

1. **Disk exhaustion:** no quota mechanism; a 100 MiB upload consumes disk before any DB row exists. Mitigation deferred to M6-T2c (concurrency cap per D7 + free-space check).
2. **Crash window:** a crash between promotion and DB commit leaves an orphan final file — accepted until M6-T2d reconciliation (staging sweep does not cover it, by design).
3. **Document contents unvalidated:** `.pdf`/`.docx`/etc. are stored without content inspection (scope decision); the allowlist is not malware detection — documented in code and decisions.
4. **No server wiring yet:** `FileSystemAttachmentStorage` is not registered in DI and no handler uses it — intentional (M6-T2c/d).
5. **Windows-only assumption:** `File.Move` atomicity relies on same-volume rename; the storage root is a single directory so this holds, but cross-volume roots must never be configured.

## 13. Scope confirmation

- No database migration created; no metadata persistence; no protocol change; no upload/download handlers; no WPF UI; no notifications.
- `FileSystemAvatarStorage` and all avatar behavior unchanged (regression tests green).
- D1–D9 recorded in `docs/DECISION_OVERRIDES.md`; historical SRS/SAD/SDD not rewritten.
- M6-T2b not started; M6 not frozen. Stopping here and waiting for review.
