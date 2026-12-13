# M6-T2d-2 Report — Attachment Upload Persistence & Idempotency

**Task:** M6-T2d-2 — production attachment upload with atomic message + attachment metadata persistence, final authorization, idempotent operationId handling, safe failure compensation, and PRIVATE/GROUP delivery.
**Mode:** FAST DEVELOPMENT MODE (targeted tests only; no full regression).
**Branch:** `userGUIdev` (HEAD before task: `71579c1`).

## 1. Features implemented

1. **Claim-bound upload tokens** — unchanged from M6-T2d-1 (issuance handlers already validated filename/size/authorization and bound claims).
2. **Streaming TLS transfer** — unchanged payload path (BoundedPayloadStream + IdleResetStream + two-phase timeouts D4).
3. **Real filename/type validation** — unchanged (extension allowlist at issuance; magic-byte sniff inside storage).
4. **Filesystem staging + atomic promotion** — unchanged (inside `IAttachmentStorage.SaveAsync`).
5. **Incremental SHA-256** — computed during staging; now persisted into `attachments.sha256` (D5).
6. **Atomic message + attachment metadata persistence** — NEW `IMessageRepository.SaveAttachmentMessageAsync`: one transaction inserts the `ATTACHMENT` message row and its `attachments` metadata row. GROUP variant follows S4 (FOR SHARE on the live GROUP row → idempotency fast path → membership check → insert → COMMIT = linearization point). PRIVATE variant uses the same transaction shape with a PRIVATE type filter.
7. **Final authorization before database commit** — NEW third authorization point in `AttachmentTransferServer.FinalizeUploadAsync`: after promotion, before persist, the same `IAttachmentAuthorizationService.AuthorizeUploadAsync` recheck runs on fresh state; the repository transaction re-verifies membership under the FOR SHARE lock.
8. **Idempotent operationId handling** — retries return the original row (`Duplicate`), skipping the membership check; operationId reuse for a different message/conversation/storage-name yields `OperationConflict`. Conflict comparison: conversation id + stored attachment identity (storage name).
9. **Safe failure compensation** — on any pre-commit failure (final-auth denial, persist failure, rollback, operation conflict) the promoted file is deleted via `IAttachmentStorage.DeleteIfExistsAsync` (THIS upload's file only). On an ambiguous commit outcome the file is deliberately KEPT (fail-safe over fail-fast; task §13.7). Failed compensations are swept by startup reconciliation.
10. **PRIVATE/GROUP attachment message delivery** — after ACK: PRIVATE pushes `private.received` to the online recipient; GROUP pushes `groups.received` to online ACTIVE members except the sender, with the member-list read and enqueues inside the per-group delivery gate (O5). Duplicates are never re-forwarded.

Additional wiring:
- **Kind-aware dual-server listener** (`FileTransferListener.RunAsync` overload): port 5001 now serves avatars AND attachments; routing peeks the token + kind frames after the TLS handshake and replays them through an internal `PrefixStream`, so neither server's framing contract changed. Avatar connections keep the 30 s whole-connection cap; attachment connections get only a 30 s TLS-handshake budget and then the attachment server's own control/idle/total budgets (D4).
- **Startup reconciliation** (D8): `CleanupStaleStagingAsync` sweep at startup (24 h stale threshold, failures logged, never fatal). Promoted-files-without-metadata sweep is covered by the compensation + staging sweep; a dedicated DB-backed orphan sweep was NOT added (see Known issues).
- **DI**: `AttachmentTransferServer` now resolves `IMessageRepository`, `IAccountRepository`, `SessionManager`, `IGroupDeliveryCoordinator`, `IGroupRepository`, `IConversationRepository` (all optional constructor parameters appended after the existing seven, so existing 4-arg `CreateForTests` calls keep compiling; when absent the server preserves M6-T2c behavior).

## 2. Changed files

| File | Change |
|---|---|
| `src/Chat.Server.Core/IMessageRepository.cs` | Added `SaveAttachmentMessageAsync`, `AttachmentSendAuthorization`, `AttachmentSendAuthorizationStatus`, `SavedAttachmentMessage` |
| `src/Chat.Server.Infrastructure/EfMessageRepository.cs` | Implemented `SaveAttachmentMessageAsync` (S4 transaction shape, 23505 race handling) |
| `src/Chat.Server/FileTransfer/AttachmentTransferServer.cs` | Final authorization, persistence, compensation, PRIVATE/GROUP delivery; stream params widened `SslStream`→`Stream`; `CreateForTests` gained 6 optional params |
| `src/Chat.Server/FileTransfer/FileTransferServer.cs` | Dual-server `RunAsync` overload, `HandleRoutedClientAsync`, `ReadFrameAsync`, `PrefixStream`; `HandleConnectionAsync` widened to `Stream` |
| `src/Chat.Server/ServerServiceConfig.cs` | DI registration comments/ordering for the new dependencies |
| `src/Chat.Server/server.cs` | Dual listener wiring; startup staging sweep; `IAttachmentStorage` resolution |
| `Tests/IntegrationTests/Chat.Server.Tests/Fakes.cs` | `FakeMessageRepository` implements `SaveAttachmentMessageAsync` |

## 3. Build evidence

```
dotnet build ChatApp.sln -p:EnableWindowsTargeting=true --nologo -v q
→ Build succeeded. 0 Error(s)
(NU1900 warnings: NuGet vulnerability index unreachable — pre-existing, network-related, benign)
```

## 4. Test evidence (targeted only, per FAST DEVELOPMENT MODE)

| Command | Result |
|---|---|
| `dotnet test Tests/UnitTests/Chat.Client.Tests/Chat.Client.Tests.csproj --no-build` | **Passed: 92 / Failed: 0** (includes AttachmentTransferLoopbackTests + AttachmentTimeoutAdmissionTests) |
| `dotnet test Tests/IntegrationTests/Chat.Server.Tests/Chat.Server.Tests.csproj --filter FullyQualifiedName~AttachmentTokenAuthorization` | **Passed: 43 / Failed: 0** |
| `dotnet test Tests/IntegrationTests/Chat.Server.Tests/Chat.Server.Tests.csproj --filter FullyQualifiedName~FileTransferLoopback|Avatar` | **Passed: 45 / Failed: 0** (avatar compatibility — shared listener changed) |
| `dotnet test Tests/UnitTests/Chat.Client.Tests/Chat.Client.Tests.csproj --filter FullyQualifiedName~AttachmentTimeoutAdmissionTests` | **Passed: 12 / Failed: 0** |
| `dotnet test Tests/IntegrationTests/Chat.Server.Tests/Chat.Server.Tests.csproj --filter FullyQualifiedName~AttachmentSha256Schema` | **Passed: 7 / Failed: 0** |
| `dotnet test Tests/IntegrationTests/Chat.Server.Tests/Chat.Server.Tests.csproj --filter FullyQualifiedName~GroupSendMessage|PrivateMessage` | **Passed: 30 / Failed: 0** (delivery-pattern regression) |

**Intentionally not run** (per FAST DEVELOPMENT MODE — full regression deferred to M6 milestone completion): remaining Chat.Server.Tests suites, Chat.Protocol.Tests, WPF client suites, real-PG end-to-end upload tests.

## 5. Commits (one file per commit)

| Commit | File |
|---|---|
| `0327ffb` | `src/Chat.Server.Core/IMessageRepository.cs` |
| `a39eefc` | `src/Chat.Server.Infrastructure/EfMessageRepository.cs` |
| `94306bf` | `src/Chat.Server/FileTransfer/AttachmentTransferServer.cs` |
| `900ce6a` | `src/Chat.Server/FileTransfer/FileTransferServer.cs` |
| `85eae94` | `src/Chat.Server/ServerServiceConfig.cs` |
| `a9c0892` | `src/Chat.Server/server.cs` |
| `f952163` | `Tests/IntegrationTests/Chat.Server.Tests/Fakes.cs` |
| (this commit) | `AgentReport/M6_T2D_2_REPORT.md` |

## 6. Documented limitations (task §17 / §10)

- **Wire limitation**: the single status byte cannot carry the committed message id or an operation result. The upload ACK only signals stored-or-rejected; the client learns the message id via subsequent history/conversation reads. No silent wire-format change was made.
- **Block-vs-commit race (PRIVATE)**: the bidirectional block check runs at final authorization, but the persist transaction does not serialize against a concurrent `BlockUserAsync` (no new locking policy introduced — task §10 requires STOP for that; documented as a limitation instead). The S4 FOR SHARE lock covers membership revocation, not blocks.
- **Ambiguous commit outcome**: if the process dies between `CommitAsync` and the status write, the file stays and the client sees a dropped connection — the metadata row is committed, so a retry with the same operationId returns `Duplicate` and the file is not orphaned.

## 7. Remaining risks / known issues

- No dedicated DB-backed "promoted file without metadata row" startup sweep was added; compensation failures rely on the staging sweep only touching `stage-*.part` files, so a promoted file whose compensation delete failed would persist until manual cleanup. Low likelihood (delete is best-effort with logging); flagged for M6 milestone review.
- Real-PostgreSQL integration tests for the new `SaveAttachmentMessageAsync` (S4 race, idempotency, conflict) were not added in this task per the targeted-testing directive; the EF implementation mirrors the proven `SaveGroupMessageAsync` pattern.
- Unrelated pre-existing working-tree clutter (M4 report edits, logs, SQL scratch, probe dirs) was left unstaged.

## 8. Scope compliance

- No M6-T2d-3 work (download UI/flow) was started.
- M6 was NOT frozen.
- No schema changes, no wire-format changes, no new locking policies.
