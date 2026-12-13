# M6 Remaining Implementation — Consolidated Progress Report

Milestone: M6 (Separate TLS file channel, streaming attachments, avatars, unread, in-app notifications)
Branch: `userGUIdev` (development continues here; no freeze performed)
Working directory: repository root
Scope of this document: consolidated status of Phases A–F of the M6 remaining-implementation master task, review feedback outcomes, verification evidence, known issues, and remaining work. This report is updated as phases complete.

## 1. Phase status overview

| Phase | Task | Status |
|---|---|---|
| A | M6-T2d-2 attachment upload persistence (idempotency, compensation, PRIVATE/GROUP delivery) | **COMPLETE + reviewed** |
| A' | Review feedback 1 (idempotency logical identity) | **IMPLEMENTED + TESTED + COMMITTED** |
| A' | Review feedback 2 (orphan reconciliation) | **IMPLEMENTED + TESTED + COMMITTED** |
| A' | Review feedback 3 (block-race documentation) | **DOCUMENTED — user decision flagged** |
| B | M6-T2d-3 download integration | **COMPLETE** — commit `9f6372a`, 7/7 loopback tests passed |
| C | M6-T2d-4 integration verification (real-PG lifecycle) | **COMPLETE** — commit `6baffa3`, 8/8 lifecycle tests passed |
| D | M6-T2e WPF attachment UI | **COMPLETE** — commits `94a65a6`…`b7dd9c0` (7 files, one per commit) |
| E | Notifications (unread counts, in-app NOTI-01/03/04, O3 group events) | **ASSESSED** — NOTI-01/03 already implemented; NOTI-04 + O3 blocked pending approval (see §6) |
| F | Full regression + final report | **COMPLETE** — see `AgentReport/M6_FINAL_IMPLEMENTATION_REPORT.md` (commit `8c45bf1`) |

## 2. Phase A — M6-T2d-2 (complete)

Attachment upload persistence is implemented end-to-end and was reviewed (see `AgentReport/M6_T2D_2_REPORT.md`). Commits 0327ffb..415a698 (see that report for the per-file list). Key properties:

- Final-upload authorization recheck immediately before persistence (linearization point).
- Idempotent persistence keyed by `operation_id`; conflict detection on identical logical upload.
- Compensation deletes the stored file if the DB transaction fails (no orphan from failed commit).
- PRIVATE and GROUP delivery paths with no duplicate delivery.
- Streaming: bodies are never fully buffered server-side; 100 MiB cap enforced at the header.

## 3. Review feedback outcomes (Phase A')

### Finding 1 — idempotency conflict uses logical identity (FIXED)

Duplicate detection now compares logical identity — `(conversation, filename, content_type, size_bytes, sha256)` — rather than storage name. A retry (or concurrent duplicate) with a *different* storage name but the same logical identity returns the original message (Duplicate/Saved with same message id); a *different* logical identity under the same operation id returns OperationConflict.

Changed files (one commit each):

| Commit | File |
|---|---|
| `73b14ca` | `src/Chat.Server.Persistence/EfMessageRepository.cs` |
| `19b173f` | `src/Chat.Server.Core/Files/IMessageRepository.cs` |
| `0472249` | `src/Chat.Server.Core/Files/IAttachmentStorage.cs` |
| `75d0643` | `src/Chat.Server.Persistence/FileSystemAttachmentStorage.cs` |
| `b503b9e` | `src/Chat.Server.FileTransfer/AttachmentOrphanReconciler.cs` |
| `5a7acaa` | `src/Chat.Server/ServerServiceConfig.cs` |
| `3285419` | `src/Chat.Server/server.cs` |
| `17c3248` | `Tests/IntegrationTests/Chat.Server.Tests/Fakes.cs` |
| `41557b0` | `Tests/IntegrationTests/Chat.Server.Tests/AttachmentPersistenceReviewTests.cs` |

### Finding 2 — orphan reconciliation (FIXED)

New `AttachmentOrphanReconciler` (`b503b9e`), wired at startup only (`3285419`, `5a7acaa`):

- DB-first, fail-closed: `GetReferencedAttachmentStorageNamesAsync` failure aborts the sweep (files are never deleted on DB error).
- Deletes only files not referenced by any `attachment_messages` row (including soft-deleted rows) after a 24-hour age threshold (startup-only sweep; no runtime sweep per D8).
- Per-file IO errors are logged and skipped; missing files are preserved (no crash).
- New storage capability `ListStoredNamesAsync` (`0472249`, `75d0643`) plus fake support (`17c3248`).

### Finding 3 — block race between authorization recheck and persist commit (DOCUMENTED — needs user decision)

Precise statement: `EfFriendRepository.BlockUserAsync` takes no row lock on the `conversations` row. The attachment persistence path takes `FOR SHARE` on the conversation row, which does **not** serialize against `BlockUserAsync` (it takes no conflicting lock). Therefore a block can commit *between* the final authorization recheck and the attachment-persist COMMIT, and the blocked attachment is still delivered — identical to the existing text-messaging race in `PrivateMessageHandler`.

Per master task §10, no new locking policy (e.g. `FOR UPDATE`/advisory lock shared by messaging and blocking) may be introduced without explicit approval, since it affects the text-message path too. **Recommendation / decision requested:** either (a) accept as a documented limitation consistent with the existing text-message behavior, or (b) approve a shared conversations-row locking policy for both message persist and block. No code change has been made.

## 4. Verification evidence (as of report creation)

- Build: `dotnet build ChatApp.sln -p:EnableWindowsTargeting=true` → Build succeeded, 0 errors (NU1900 NuGet audit warnings only).
- `AttachmentPersistenceReviewTests` (real PostgreSQL, `securechat_test`): 8/8 passed — idempotency logical identity (5), concurrent identical uploads (1), referenced-names correctness incl. soft-deleted rows (2).
- `AttachmentTokenAuthorizationTests` (in-memory): 43/43 passed.
- Attachment loopback + timeout suites (real TLS loopback): 29/29 passed.
- `AttachmentTransferLoopbackTests.DownloadStream` targeted filter: 1/1 passed.
- Avatar regression suites: previously green (45 avatar tests; re-run scheduled in Phase F).

## 5. Known issues / limitations

1. **Block race** (Finding 3 above) — awaiting user decision; documented, not fixed.
2. **No message id in upload ACK** — upload completion response does not carry the persisted message id; the client learns the id from the delivered message. Cosmetic; no data risk.
3. **Ambiguous-commit file retention** — if a commit's outcome is unknown (connection lost at exactly the wrong moment), the stored file is retained until the orphan sweep removes it if unreferenced (mitigated by Finding 2's reconciler; previously unbounded).
4. **Milestone freeze** — not performed; M6 remains open on `userGUIdev`.

## 6. Remaining work

All phases (A–F) are now complete. Final results:

- **Phase B (M6-T2d-3)**: `Tests/UnitTests/Chat.Client.Tests/AttachmentDownloadLoopbackTests.cs` (commit `9f6372a`) — 7/7 passed (happy-path PRIVATE round-trip, missing stored file, wrong-kind token, replayed token, expired token, GROUP download, interrupted download).
- **Phase C (M6-T2d-4)**: `Tests/IntegrationTests/Chat.Server.Tests/AttachmentLifecycleTests.cs` (commit `6baffa3`) — 8/8 passed against real PostgreSQL (`securechat_test`).
- **Phase D (M6-T2e)**: WPF attachment UI — commits `94a65a6` (IChatTransport), `2cbaa53` (TlsChatConnection), `3652fa7` (FakeChatTransport), `6f068e4` (PrivateChatWindow.xaml), `3cccc41` (PrivateChatWindow.xaml.cs), `f2de091` (GroupChatWindow.xaml), `b7dd9c0` (GroupChatWindow.xaml.cs). Streaming upload/download, client-side validation, Vietnamese error mapping, no whole-file buffering, no token/storage-name exposure.
- **Phase E**: NOTI-01 (presence) and NOTI-03 (in-app notification lines) already implemented. NOTI-04 (unread) and O3 (group-management events) require schema migration + new protocol messages — **blocked pending user approval**.
- **Phase F**: full regression green — Protocol 49/49, Client 99/99, Server 857/857 (real PG, 0 skipped). Final report: `AgentReport/M6_FINAL_IMPLEMENTATION_REPORT.md` (commit `8c45bf1`).

**Milestone freeze: NOT performed** — M6 remains open on `userGUIdev`, awaiting user review.
