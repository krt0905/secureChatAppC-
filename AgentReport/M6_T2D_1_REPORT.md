# M6-T2d-1 Report — Attachment Token Claims & Authorization

**Task:** M6-T2d-1 — Implement secure, claim-bound attachment transfer tokens and server-side authorization for PRIVATE and GROUP conversations. Authorization checked at (1) token issuance and (2) token redemption for binary transfer.
**Branch:** `userGUIdev` · **Status:** COMPLETE — awaiting review
**Scope guard:** No attachment message persistence, no metadata INSERT, no production upload promotion, no full download UI, no notifications, no migrations, no new storage. M6-T2d-2 NOT started. M6 NOT frozen.

---

## 1. Requirement IDs & Touchpoints

| Requirement | Implementation |
|---|---|
| P0 MEDIA-03 (claim-bound tokens) | `AttachmentTransferClaims` + `IssueAttachment` |
| P0 MEDIA-04 (authorization, PRIVATE/GROUP) | `IAttachmentAuthorizationService` + EF implementation |
| D1 (60 s TTL) | unchanged `FileTransferLimits.TokenLifetime` |
| D2 (former GROUP members denied) | history-boundary + active-role checks in download path |
| D5 (extension allowlist) | enforced at issuance via `AttachmentTypePolicy` |
| D6 (100 MiB cap) | enforced at issuance via `AttachmentTypePolicy.MaxAttachmentBytes` |
| D7 (4 concurrent transfers) | unchanged `TransferAdmissionPolicy` (recheck runs before lease) |
| Task §14 (linearization) | transfer-start recheck documented as the authorization linearization point |

Existing-code touchpoints: `IFileTransferTokenService`/`FileTransferTokenService` (ticket records), `AttachmentTransferServer` (both AUTHORIZATION-SEAM points), `IConversationRepository`/`EfConversationRepository` (scope lookup), `MessageTypes`/`Contracts` (wire), `TlsChatConnection`/`IChatTransport` (client), `ServerServiceConfig` (DI).

## 2. Architecture Changes

- **New seam** `IAttachmentAuthorizationService` (Chat.Server.Core.Files) — one service, two methods (`AuthorizeUploadAsync`, `AuthorizeDownloadAsync`), used at BOTH authorization points so issuance and recheck always evaluate identical fresh-state logic.
- **New record** `AttachmentMessageScope` + `ConversationTypes` (Chat.Server.Core) — server-side resolution of one attachment message's conversation scope (type, canonical pair, created_at, storage name).
- **New repo method** `IConversationRepository.FindAttachmentMessageScopeAsync` — EF implementation joins messages → attachments (first row) → conversation, filtering soft-deleted message/conversation.
- **New handlers** `FileUploadTokenMessageHandler` (`file.upload_token`) and `FileDownloadTokenMessageHandler` (`file.download_token`) — attachment tokens are now reachable from the public JSON protocol (previously unreachable in M6-T2c).
- **Retired public bypass** — `AllowPromotingUploadsForTests` changed from `public { get; set; }` to `internal { get; private set; }`, settable only via `AttachmentTransferServer.CreateForTests` (internal factory, `InternalsVisibleTo` limited to the two test assemblies). No production composition root can enable it.

## 3. Token Claims

`AttachmentTransferClaims` (server memory only, never serialized to the client):

| Field | Upload | Download |
|---|---|---|
| `ConversationId` | client-requested, authorized | resolved from message scope |
| `OperationId` | client idempotency token | `Guid.Empty` |
| `OriginalFileName` | validated at issuance (allowlist) | empty (resolved at recheck) |
| `ContentType` | normalized extension | empty |
| `DeclaredSizeBytes` | validated ≤ 100 MiB | 0 |
| `MessageId` | null | client-requested, authorized |
| `StorageName` | null | **server-resolved** from attachments row |

Fail-closed: `IssueAttachment` throws `ArgumentException` when an attachment kind is issued without claims; `FileTransferTicket.Claims` remains optional so avatar tickets (M3-T4) are untouched. The transfer server rejects any attachment-kind ticket whose claims are null (defense in depth).

## 4. Authorization Rules

**PRIVATE (upload & download):** conversation exists, is PRIVATE, not soft-deleted; caller is an active participant; blocking is BIDIRECTIONAL (either direction rejects); friendship NOT required.

**GROUP (upload):** group exists, not soft-deleted; caller has an ACTIVE membership (`GetActiveMemberRoleAsync` non-null — ADMIN and MEMBER both allowed, former members rejected).

**GROUP (download):** active membership + the ACTIVE membership's history boundary (`GetActiveMemberHistoryAccessFromAsync`, M5-T3-D02) against the message's `created_at`; message older than the boundary → denied; null boundary (creator / share-all) → full access. Previous membership intervals never grant access.

**Status mapping** (`AttachmentAuthorizationStatus` → `FileTokenStatus`): `Allowed→ok`, `Unauthorized→unauthorized`, `ConversationNotFound→conversation_not_found`, `NotMember→not_member`, `AttachmentNotFound→attachment_not_found`, `Blocked→blocked`, `Unavailable→unavailable`. One generic not-found code — no enumeration of other conversations.

All repository calls are wrapped in `catch (InvalidOperationException or DbException)` → `Unavailable` (fail-closed, retryable).

## 5. Issuance Flow (Authorization Point 1)

`file.upload_token`: auth check → payload validation (ids, filename sanity — path separators/control chars rejected, extension allowlist, size cap, operationId) → `AuthorizeUploadAsync` → `IssueAttachment` with frozen claims → `file.token_result` (token + endpoint + client metadata; **never** storage name or internal claims).

`file.download_token`: auth check → payload validation → `AuthorizeDownloadAsync` (resolves message scope + storage name server-side) → `IssueAttachment` with storage name in claims → `file.token_result` (token + endpoint only).

## 6. Transfer-Start Recheck (Authorization Point 2)

**Upload** (`AttachmentTransferServer.HandleUploadAsync`): claims null-check → `AuthorizeUploadAsync` → **then** size header read → admission lease → payload. The recheck runs BEFORE the first payload byte is consumed.

**Download** (`HandleDownloadAsync`): claims/message-id null-check → `AuthorizeDownloadAsync` → `OpenReadAsync(claims-resolved storage name)` → status byte → content-type frame → streamed content (`WriteFromStreamAsync`, bounded memory). The recheck runs BEFORE the storage file is opened and before any byte is sent.

## 7. Revocation Race Handling (Task §14 E/F)

The transfer-start recheck is the **authorization linearization point**. It reads fresh server state after token redemption; a membership/block/soft-delete/boundary change that commits after the recheck does not abort the in-flight transfer. Final persistence (metadata INSERT) is M6-T2d-2's responsibility and must re-authorize there. Verified by R01/R02/R05/R06 (state mutated between issuance and recheck → recheck denies).

## 8. Production Reachability

`ServerServiceConfig` registers `IAttachmentAuthorizationService` (singleton, stateless over repositories) and both handlers in BOTH DI blocks (concrete + `IMessageHandler` forwarding). `AttachmentTransferServer` remains registered; the binary channel wiring in `server.cs` is unchanged (out of task scope). The public JSON protocol can now issue attachment tokens; the binary phase enforces the recheck.

## 9. Test-Only Switch Removal

`public bool AllowPromotingUploadsForTests { get; set; }` → `internal bool AllowPromotingUploadsForTests { get; private set; }` + `internal static CreateForTests(...)`. `Chat.Server.csproj` adds `InternalsVisibleTo` for `Chat.Client.Tests` and `Chat.Server.Tests` only. R07 asserts via reflection: no public writable property, and every public constructor requires `IAttachmentAuthorizationService` (a server cannot be built without authorization). The switch was NOT simply set to true.

## 10. Files Changed (23 files, one commit each)

| Commit | File |
|---|---|
| `3e75fae` | `src/Chat.Server.Core/Files/IFileTransferTokenService.cs` |
| `97cdb95` | `src/Chat.Server.Core/AttachmentMessageScope.cs` (new) |
| `1eafa9d` | `src/Chat.Server.Core/Files/IAttachmentAuthorizationService.cs` (new) |
| `55dd8eb` | `src/Chat.Server.Core/IConversationRepository.cs` |
| `e478fa1` | `src/Chat.Server.Infrastructure/EfConversationRepository.cs` |
| `74b0dd5` | `src/Chat.Server/FileTransfer/FileTransferTokenService.cs` |
| `e9227ba` | `src/Chat.Server/FileTransfer/AttachmentAuthorizationService.cs` (new) |
| `94f6423` | `src/Chat.Server/FileTransfer/AttachmentTransferServer.cs` |
| `a14cfe6` | `src/Chat.Protocol/MessageTypes.cs` |
| `12e4a2b` | `src/Chat.Protocol/Contracts.cs` |
| `bd0e905` | `src/Chat.Server/Handlers/FileUploadTokenMessageHandler.cs` (new) |
| `29716e8` | `src/Chat.Server/Handlers/FileDownloadTokenMessageHandler.cs` (new) |
| `20cd73f` | `src/Chat.Server/ServerServiceConfig.cs` |
| `cbc3a25` | `src/Chat.Server/Chat.Server.csproj` |
| `0390091` | `src/Chat.Client.Core/IChatTransport.cs` |
| `407801b` | `src/Chat.Client.Infrastructure/TlsChatConnection.cs` |
| `380064c` | `Tests/UnitTests/Chat.Client.Tests/FakeChatTransport.cs` |
| `1f66c54` | `Tests/UnitTests/Chat.Client.Tests/FakeAttachmentAuthorizationService.cs` (new) |
| `75ff66f` | `Tests/UnitTests/Chat.Client.Tests/AttachmentTransferLoopbackTests.cs` |
| `7b1dc3e` | `Tests/UnitTests/Chat.Client.Tests/AttachmentTimeoutAdmissionTests.cs` |
| `648aab6` | `Tests/IntegrationTests/Chat.Server.Tests/ConversationsListHandlerTests.cs` |
| `04a458c` | `Tests/IntegrationTests/Chat.Server.Tests/PrivateMessageHandlerTests.cs` |
| `144b33b` | `Tests/IntegrationTests/Chat.Server.Tests/AttachmentTokenAuthorizationTests.cs` (new) |

## 11. Build & Test Evidence

**Build** (all green):
- `dotnet build ChatApp.sln -p:EnableWindowsTargeting=true --nologo -v q` → **Build succeeded** (4 pre-existing warnings, 0 errors)

**Tests executed** (all pass):
| Command | Result |
|---|---|
| `dotnet test Tests/IntegrationTests/Chat.Server.Tests/Chat.Server.Tests.csproj --filter "FullyQualifiedName~AttachmentTokenAuthorizationTests\|FullyQualifiedName~FileTransferTokenServiceTests" --no-build` | **51/51 passed** (43 new + 8 existing token tests) |
| `dotnet test Tests/IntegrationTests/Chat.Server.Tests/Chat.Server.Tests.csproj --no-build` (full regression) | **841/841 passed** |
| `dotnet test Tests/UnitTests/Chat.Client.Tests/Chat.Client.Tests.csproj --filter "FullyQualifiedName~AttachmentTransferLoopbackTests\|FullyQualifiedName~AttachmentTimeoutAdmissionTests" --no-build` | **29/29 passed** |
| `dotnet test Tests/UnitTests/Chat.Client.Tests/Chat.Client.Tests.csproj --no-build` (full regression) | **92/92 passed** |

**Not executed** (per targeted-suite policy): Chat.Protocol.Tests, PfxDiagnostic, WPF manual flows, end-to-end with a live PostgreSQL database.

**New test coverage:** T01–T10 (claims, fail-closed issuance, expiry, replay, wrong-kind, avatar regression, uniqueness, unauthenticated, invalid requests), A01–A15 (PRIVATE/GROUP upload + download authorization at issuance, file-type/size/filename policy), D01–D10 (history boundary, former member, soft-deleted message, storage-name resolution, repository failure), R01–R08 (revocation between issuance and recheck, fresh-state re-evaluation, ordering, no public bypass, fail-closed on repository failure). Loopback tests updated to claim-bound tokens; production-default tests now prove the recheck denies unauthorized uploads.

## 12. Remaining Risks

1. **Metadata persistence gap (by design):** a successful upload stores the file but no attachment row yet — the file is orphaned until M6-T2d-2 implements the INSERT + confirmation. Download of a *newly uploaded* file is impossible until then (download requires an existing attachment row).
2. **Download claims carry a snapshot:** the storage name is bound at issuance; the recheck re-resolves it from the message row, so a metadata change between issuance and redemption is observed — but the transfer itself streams the recheck-resolved name, not the claim snapshot.
3. **`server.cs` wiring unchanged:** `AttachmentTransferServer` is DI-registered but not yet attached to a dedicated listener in the composition root; the binary channel for attachments becomes live in M6-T2d-2 together with persistence.
4. **4 pre-existing build warnings** (unrelated to this task; present before M6-T2d-1).
5. **Unrelated working-tree clutter** (M4 report edits, probe folders, logs, SQL scripts) left unstaged and uncommitted per git rules.

## 13. Scope Confirmation

Implemented: token claims, secure issuance, kind validation, expiry/replay, PRIVATE/GROUP authorization (issuance + transfer-start recheck), typed protocol contracts, token-issuing handlers, client control-channel requests, targeted security tests, test-only switch retirement.
NOT implemented (deferred to M6-T2d-2+): attachment message persistence, metadata INSERT, production upload promotion, full download flow wiring, WPF UI, notifications, migrations, new storage. M6-T2d-2 not started; M6 not frozen.
