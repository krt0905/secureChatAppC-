# M6-T2a Final Verification Report

**Task:** Verify streaming completion semantics and safe cleanup ownership before M6-T2b
**Milestone:** M6 — Attachments (P0)
**Status:** COMPLETED — awaiting review
**Date:** 2026-12-09
**Branch:** `userGUIdev`

---

## 1. Scope

Verification-only task on the M6-T2a attachment storage core
(`IAttachmentStorage`, `AttachmentTypePolicy`, `FileSystemAttachmentStorage`).
No production code was modified. The task asked to:

1. Verify streaming completion semantics (what happens when the source
   stream ends early).
2. Verify safe cleanup ownership (which paths the storage layer may
   delete, and when).
3. Add regression tests for any discovered defect.

Per instruction: **M6-T2b was NOT started; M6 was NOT frozen.**

## 2. Requirement IDs / touchpoints

- M6-T2a deliverables (storage core) — verified, not changed.
- `src/Chat.Server.Core/Files/IAttachmentStorage.cs`
- `src/Chat.Server.Core/Files/AttachmentTypePolicy.cs`
- `src/Chat.Server.Infrastructure/FileSystemAttachmentStorage.cs`
- `src/Chat.Protocol/FileTransferFraming.cs` (read-only reference)
- `Tests/IntegrationTests/Chat.Server.Tests/FileSystemAttachmentStorageTests.cs` (extended)

## 3. Findings

### 3.1 Streaming completion semantics

- `SaveAsync` detects end-of-stream via a clean `read == 0` from the
  source. It has **no declared-length parameter** and therefore
  **cannot distinguish truncation from a legitimately short file**.
  Given a stream that delivers 10 of 100 bytes and then ends cleanly,
  storage stores exactly 10 bytes and reports the actual size and the
  SHA-256 of those 10 bytes. This is by design: storage is a passive
  sink.
- **Truncation enforcement is the caller's responsibility.**
  `FileTransferFraming.CopyPayloadToStreamAsync(stream, length, target)`
  throws `EndOfStreamException("Connection closed in the middle of a
  transfer.")` when the framed source ends before the declared length.
  Proven by test `Save_FramingEnforcedByCaller_TruncationNeverReachesStorage`.
- **Contract for M6-T2c:** the framed upload handler must stream
  framing → storage (never buffer the whole payload), so a truncated
  framed upload throws inside the framing copy and never reaches
  `SaveAsync` as a "complete" short file. A zero-byte stream is still
  rejected by storage itself (`empty_file`).

### 3.2 Cleanup ownership

- Staging paths are per-operation (`staging/stage-{guid:N}.part`) and
  opened with `FileMode.CreateNew`, so concurrent uploads cannot
  collide; a failing upload deletes only its own staging file
  (`Cleanup_ConcurrentUploads_FailureDeletesOnlyOwnStagingFile`).
- Failure paths delete only the operation's own `stagingPath` and
  `finalPath`. When promotion fails (e.g. `Directory.CreateDirectory`
  throws because a file occupies the shard path), `finalPath` never
  existed — `File.Move` was never reached — so **no pre-existing final
  file can ever be deleted by a failed save**
  (`Save_FailedPromotion_DoesNotDeleteExistingFinalFile`).
- A successful `SaveAsync` never later deletes the promoted file; no
  deferred cleanup exists
  (`Save_Success_NeverDeletesPromotedFileAfterwards`).
- `CleanupStaleStagingAsync` only touches `stage-*.part`-shaped names
  in the staging directory and never touches final files.
- **Caveat for M6-T2d:** `DeleteIfExistsAsync` cannot distinguish
  ownership — it deletes whatever valid storage id it is given. It must
  only be called with a storage id known to belong to an uncommitted
  (rolled-back) upload. This caller contract must be enforced/documented
  in M6-T2d.

### 3.3 Defects found

- **No production defects.**
- Two test bugs in the new verification tests were found and fixed
  during this task:
  1. `DeleteIfExists_OnlyAffectsExactStorageId` asserted both saves
     land in the same partition — random Guid shards differ; removed
     the same-partition assertion.
  2. `Save_FailedPromotion_DoesNotDeleteExistingFinalFile` blocked only
     the first save's partition, but the second save's random Guid
     almost always maps to a different (unblocked) shard, so promotion
     succeeded. Fixed by blocking **all 256 shard paths** ("00".."ff")
     as files, making promotion failure deterministic for any new id.
- Process lesson (from M6-T2a, retained): test fake streams must never
  use unbounded delays without a bounded `CancellationTokenSource`.

## 4. Tests added (6)

All in `Tests/IntegrationTests/Chat.Server.Tests/FileSystemAttachmentStorageTests.cs`:

1. `Save_TruncatedSource_StoresOnlyDeliveredBytes` — documents that
   storage stores exactly the delivered bytes (10) and hashes them;
   truncation is invisible to storage.
2. `Save_FramingEnforcedByCaller_TruncationNeverReachesStorage` —
   `FileTransferFraming.CopyPayloadToStreamAsync` throws
   `EndOfStreamException` on truncation; target holds only delivered
   bytes.
3. `Cleanup_ConcurrentUploads_FailureDeletesOnlyOwnStagingFile` — a
   pre-planted survivor staging file survives a failing upload.
4. `Save_FailedPromotion_DoesNotDeleteExistingFinalFile` — promotion
   failure (all 256 shards blocked) cleans staging and deletes no
   blocked path.
5. `Save_Success_NeverDeletesPromotedFileAfterwards` — promoted file
   remains intact after success.
6. `DeleteIfExists_OnlyAffectsExactStorageId` — delete affects only the
   exact storage id.

## 5. Build / test evidence

| Command | Result |
|---|---|
| `dotnet build ChatApp.sln -p:EnableWindowsTargeting=true --nologo -v q` | Build succeeded, 0 errors |
| `dotnet test Tests/UnitTests/Chat.Protocol.Tests/Chat.Protocol.Test.csproj --no-build` | **Passed: 49/49** |
| `dotnet test Tests/UnitTests/Chat.Client.Tests/Chat.Client.Tests.csproj --no-build` | **Passed: 63/63** |
| `$env:CHATAPP_TEST_DB='Host=localhost;Port=5432;Database=securechat_test;Username=postgres;Password=***'; dotnet test Tests/IntegrationTests/Chat.Server.Tests/Chat.Server.Tests.csproj --no-build` | **Passed: 791/791** (785 previous + 6 new) |

Total: **903 / 903 passing** (was 897/897 before this task).
Filtered run of the storage class alone: 58/58.

## 6. Changed files / commits

| Commit | File |
|---|---|
| `ed43fb8` | `Tests/IntegrationTests/Chat.Server.Tests/FileSystemAttachmentStorageTests.cs` |
| *(this commit)* | `AgentReport/M6_T2A_FINAL_VERIFICATION_REPORT.md` |

No production source files were changed in this task.

## 7. Remaining risks

1. **Crash-window staging orphans:** a process crash between staging
   write and promotion leaves `stage-*.part` files; they are removed by
   the startup sweep (`CleanupStaleStagingAsync`, D8) — acceptable for
   P0.
2. **`DeleteIfExistsAsync` caller contract:** must only be invoked with
   ids belonging to uncommitted uploads; to be enforced in M6-T2d.
3. **Truncation responsibility:** M6-T2c must stream framing → storage;
   if a future caller bypasses framing, short files are accepted
   silently (documented contract, not a defect).
4. Pre-existing unstaged edits to `AgentReport/M4_T5_FINAL_VERIFICATION_REPORT.md`
   and `AgentReport/M4_T6_REPORT.md` were left untouched (not part of
   this task).

## 8. Stop state

Per instruction: M6-T2b not started, M6 not frozen. Waiting for review.
