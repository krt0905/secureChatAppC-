# M6-T1 Investigation Report — File Attachment Foundation

**Task type:** INVESTIGATION ONLY — no production code, no migrations, no protocol changes.
**Branch:** `userGUIdev` · **Date:** 2026-12-09 · **Status:** Complete, awaiting review.

---

## 0. Sources inspected

- `AGENTS.md`, `docs/PROJECT_CONTEXT.md`, `docs/DECISION_OVERRIDES.md`, `docs/IMPLEMENTATION_PLAN.md`, `docs/SRS.md`, `docs/SAD.md`, `docs/SDD.md`, `docs/MILESTONE_HISTORY.md`
- `src/Chat.Protocol/FileTransferFraming.cs`
- `src/Chat.Client.Infrastructure/FileTransferClient.cs`, `DevCertificatePinning.cs`, `TlsChatConnection.cs`
- `src/Chat.Server/FileTransfer/FileTransferServer.cs`, `FileTransferTokenService.cs`
- `src/Chat.Server.Core/Files/IFileStorage.cs`, `ImageFormatValidator.cs`
- `src/Chat.Server.Infrastructure/FileSystemAvatarStorage.cs`, `EfMessageRepository.cs`, `ChatDbContext.cs`, `EfGroupRepository.cs`, `Migrations/`
- `src/Chat.Server/Handlers/AvatarUploadTokenMessageHandler.cs`, `AvatarDownloadTokenMessageHandler.cs`, `PrivateMessageHandler.cs`, `GroupSendMessageHandler.cs`, `GroupHistoryHandler.cs`, `FileTransferEndpointOptions.cs`, `ServerServiceConfig.cs`, `server.cs`
- `src/Chat.Server/GroupDeliveryCoordinator.cs`, `src/Chat.Server.Core/IGroupDeliveryCoordinator.cs`
- `src/Chat.Client.Wpf/ProfileWindow.xaml.cs`
- Tests: `AvatarFileTransferTests.cs`, `FileSystemAvatarStorageTests.cs`, `FileTransferLoopbackTests.cs`, `FileTransferFramingTests.cs`, `TlsChatConnectionAvatarTokenCorrelationTests.cs`

---

## 1. Existing architecture

### 1.1 Wire framing (`src/Chat.Protocol/FileTransferFraming.cs`)

Deliberately separate from the JSON `MessageFraming` (1 MiB cap). Each transfer is raw length-prefixed frames on a dedicated connection:

```
4-byte big-endian int32 payload length + payload bytes
```

Key API: `WriteHeader(int)`, `ReadHeaderAsync(Stream, long maxBytes, CancellationToken)` (returns `null` on clean EOF; throws `InvalidDataException("Invalid transfer size.")` when `length <= 0 || length > maxBytes`), `ReadPayloadAsync` (single `byte[length]` allocation), `WriteTransferAsync`.

**Limits (`FileTransferLimits`):**

| Constant | Value | Note |
|---|---|---|
| `MaxAvatarBytes` | 5 MB | enforced end-to-end for avatars |
| `MaxTransferBytes` | **128 MB** | framing headroom **explicitly reserved for the 100 MB attachment ceiling (M3-T4.1)** |
| `TokenLifetime` | 60 s | injectable via ctor |
| `DefaultTransferPort` | 5001 | `CHATAPP_TRANSFER_PORT` override |
| `StreamCopyBufferSize` | 64 KB | chunk size for streaming helpers |

**Streaming helpers already exist and are wire-compatible but unused:** `CopyPayloadToStreamAsync` (bounded 64 KB chunked read → target stream) and `WriteFromStreamAsync` (chunked write from source stream). They were added in M3-T4.1 specifically in anticipation of M6.

### 1.2 Transfer protocol (one connection per transfer)

```
client → server: 4B BE len + token (UTF-8)
client → server: 4B BE len + kind ("upload" | "download")
server → client: 1 status byte (0 = ok, 1 = rejected)
upload:   client → server: 4B BE len + bytes
download: server → client: 4B BE len + content type, 4B BE len + bytes
```

### 1.3 Server side (`src/Chat.Server/FileTransfer/FileTransferServer.cs`)

- `FileTransferListener.RunAsync` — accept loop on port 5001, same `X509Certificate2` as the chat listener (port 5000). Per-connection failures are swallowed; the loop keeps running; `using TcpClient` guarantees disposal.
- **Timeout:** `FileTransferListener.HandleClientAsync` does `timeoutCts.CancelAfter(TimeSpan.FromSeconds(30))` — this applies to the **entire connection**: TLS handshake + token exchange + full payload. A 100 MB transfer on a realistic link would be killed mid-flight. This is the single hardest blocker for P0 attachments.
- `HandleConnectionAsync`: read token (≤256 B) → read kind (≤16 B) → `_tokens.Redeem(token, kind)` (null ⇒ status `1`, close; unknown/expired/reused/wrong-kind are indistinguishable) → upload: status `0` written **before** reading payload (deadlock avoidance), size capped at `MaxAvatarBytes`, `FileValidationException` ⇒ rejected status → storage → DB update → old-file cleanup. Download: load by storage name, send content-type frame (≤64 B) + content frame (≤`MaxTransferBytes`).

### 1.4 Token service (`src/Chat.Server/FileTransfer/FileTransferTokenService.cs`)

- 256-bit `RandomNumberGenerator` token, hex-encoded; ticket = `(Token, Username, Kind, ExpiresAtUtc)`; lifetime 60 s (injectable); lazy eviction of expired tickets on issue.
- **Single-use enforcement:** `ConcurrentDictionary.TryRemove` inside `Redeem` — atomic; replay of a redeemed token fails identically to an unknown token.
- **In-memory only:** server restart invalidates all outstanding tokens. Payload carries **no scopes** — no conversation/file claims, so it cannot by itself authorize a conversation-scoped attachment.

### 1.5 Storage (`FileSystemAvatarStorage` / `IFileStorage`)

- Root: `CHATAPP_AVATAR_DIR` env var, default `%ProgramData%\SecureChatApp\avatars`; `Directory.CreateDirectory` at startup; ctor takes `maxBytes` (default 5 MB).
- Naming: `Guid.NewGuid().ToString("N") + extension` (server-generated random ID — matches SAD §10 "physical storage uses server-generated random IDs").
- **Atomic promotion:** content validated (size + magic bytes) **before any write**; write to `.tmp-{guid}.part` then `File.Move` to final name; on failure both paths are best-effort deleted.
- **Path-traversal defense:** strict shape check before `Path.Combine` — length 36–37, `storageName[32] == '.'`, extension in {`.jpg`,`.png`,`.webp`}, first 32 chars lowercase hex. No `..`, separators, or arbitrary names can pass.
- Content type derived from extension on load; unknown extension ⇒ `FileValidationException("unsupported_format")`.
- `ImageFormatValidator` sniffs JPEG/PNG/WebP magic bytes — **image-only**; attachments need a parallel policy for arbitrary document types.

### 1.6 Client side

- `FileTransferClient` (`IAsyncDisposable`): one instance per transfer; TLS 1.2/1.3, OS validation + optional dev-only pinning via `DevCertificatePinning` (`CHATAPP_TLS_PIN_SHA256`; validates hostname, validity, ServerAuth EKU, SHA-256 fingerprint; **fails closed**). No bypass anywhere.
- `UploadAsync` rejects `> MaxAvatarBytes` client-side; `DownloadAsync` caps content-type header at 64 B and content at `MaxTransferBytes`. **Everything is fully buffered `byte[]`** — no client streaming exists.
- Token request/response runs on the main authenticated JSON connection (`TlsChatConnection.RequestAvatarUploadTokenAsync` / `RequestAvatarDownloadTokenAsync`, correlated by RequestId); the handler embeds `FileTransferEndpointOptions.AdvertisedHost`/`Port` in the reply.
- WPF (`ProfileWindow.xaml.cs`): `File.ReadAllBytesAsync` → full buffering end-to-end.

### 1.7 Database

- **`attachments` table already exists** (EF migration `20261204081422_AddMessagingAttachmentsReactions`): `id`, `message_id` FK → messages **ON DELETE CASCADE**, `original_name` varchar(255), `storage_name` varchar(255) **UNIQUE** (`UX_attachments_storage_name`), `content_type` varchar(100), `size_bytes` bigint CHECK `> 0`, `created_at`; index `IX_attachments_message_id`. **No `sha256` column** (SDD §2 logical design includes it; not migrated). **No handler writes to it today** — it is dormant schema.
- `messages`: `message_type` CHECK `IN ('TEXT','ATTACHMENT')` — the ATTACHMENT type is already legal; `operation_id` uuid with UNIQUE `UX_messages_sender_operation (sender_account_id, operation_id)` — idempotency infrastructure exists.
- `conversations` (PRIVATE/GROUP, `deleted_at` soft delete), `conversation_members` (`left_at`, `history_access_from`, `last_read_message_id`, partial unique active-membership index), `blocked_users`, `user_profiles.avatar_path`.
- `schema.sql` contains only legacy `accounts`; EF migrations are authoritative.

### 1.8 Message handlers (authorization + persistence patterns to reuse)

- **`PrivateMessageHandler`**: auth → payload validation (`OperationId != Guid.Empty`) → sender resolved from **identity, never payload** → conversation resolution (live PRIVATE + participant) or username addressing → **bidirectional block check** (`IsBlockedAsync` both directions) → `FindOrCreatePrivateAsync` (canonical MIN/MAX pair + unique index) → `SavePrivateAsync` idempotent on `(sender, operationId)` (`IsConflict` ⇒ `operation_conflict`) → **save → ACK → forward** (duplicates never re-forwarded).
- **`GroupSendMessageHandler`**: authorization + persistence in **one transaction** (`SaveGroupMessageAsync`): `FOR SHARE` lock on the live GROUP conversation row → idempotency fast path (membership check skipped on duplicate path) → ACTIVE membership check (`LeftAt == null`) → insert → COMMIT (the **S4 authorization linearization point**) → delivery of online ACTIVE members (except sender) **inside the per-group delivery gate** (`WithDeliveryGateAsync`), which is the same gate `EfGroupRepository` revocation paths hold across their commit (**O5**). Lock ordering: DB conversation lock → per-group delivery gate → session outbound channel; never socket I/O under the gate.

---

## 2. Reusable components

| Component | Reuse verdict |
|---|---|
| `FileTransferFraming` framing + `MaxTransferBytes = 128 MB` headroom | **Reuse as-is** — wire format already accommodates 100 MB |
| `CopyPayloadToStreamAsync` / `WriteFromStreamAsync` | **Reuse** — wire them into client/server paths (currently dead code) |
| `FileTransferListener` accept loop, TLS setup, per-connection disposal | **Reuse** — only the 30 s timeout policy must change |
| `FileTransferTokenService` single-use `TryRemove` gate | **Reuse the mechanism**; extend ticket payload (claims) and lifetime policy |
| `DevCertificatePinning` + TLS policy | **Reuse as-is** (identical to chat connection) |
| `FileSystemAvatarStorage` temp-then-move, shape-check traversal defense, random IDs | **Reuse the patterns**; new attachment storage class (partitioned, stream-based) rather than overloading the avatar one |
| `ImageFormatValidator` | Reuse for image attachments; needs a document-type policy alongside |
| `attachments` table + `messages.message_type='ATTACHMENT'` + `UX_messages_sender_operation` | **Reuse as-is** (one migration needed for `sha256`) |
| `SavePrivateAsync` / `SaveGroupMessageAsync` idempotency + S4 transaction pattern | **Reuse** for the attachment-message persistence step |
| `PrivateMessageHandler` block check, `GroupSendMessageHandler` membership check | **Reuse** the exact checks for attachment-message authorization |
| `IGroupDeliveryCoordinator` gates | **Reuse** for group attachment push (O5) |
| Token-request-over-main-connection pattern (`AvatarUploadTokenMessageHandler`) | **Reuse** as the template for `file.upload_token` / `file.download_token` handlers |

---

## 3. Required changes (gap analysis)

| # | Area | Current | Required for P0 |
|---|---|---|---|
| 1 | Size limit | 5 MB everywhere (`MaxAvatarBytes`) | 100 MB per attachment (`MEDIA-08`, `NFR-PERF-06`); framing cap 128 MB already sufficient |
| 2 | Server timeout | 30 s whole-connection `CancelAfter` | Scaled/idle-based timeout (e.g. handshake+control 30 s, payload phase idle-timeout or size-proportional budget) |
| 3 | Server upload path | `ReadPayloadAsync` → whole `byte[]` in RAM | `CopyPayloadToStreamAsync` into staging file; enforce 100 MB via `ReadHeaderAsync(maxBytes)` **before** reading |
| 4 | Server download path | load whole file into `byte[]` | stream from disk via `WriteFromStreamAsync` (SAD §10: "Do not load full file into RAM") |
| 5 | Client upload | `File.ReadAllBytesAsync` + `WriteTransferAsync` | `FileStream` + `WriteFromStreamAsync`; pre-check file length ≤ 100 MB |
| 6 | Client download | `ReadPayloadAsync` into `byte[]` | `CopyPayloadToStreamAsync` into destination file |
| 7 | SHA-256 | absent in transfer/storage path | compute during streaming (server upload; optionally client pre-hash), persist in `attachments` (migration), verify on download |
| 8 | Token claims | username + kind + 60 s | add conversationId (+ attachment/fileId) claims; lifetime sized to transfer duration; consider DB-backed issuance record for audit/revocation (decision needed) |
| 9 | Token-issuance authorization | avatar: own-profile only / any-authenticated-download | conversation authorization at issuance: PRIVATE participant + bidirectional block check; GROUP active membership |
| 10 | Transfer-time authorization | none (token = authorization) | **re-check at binary-transfer start** (see §8) |
| 11 | Storage | flat avatar dir, `byte[]` API, image-only validation | new `IAttachmentStorage` (or extended `IFileStorage`): stream API, partitioned dirs, 100 MB cap, document-type policy |
| 12 | Metadata | `attachments` table dormant | upload flow creates ATTACHMENT message + attachment row idempotently; add `sha256` column (migration) |
| 13 | Cleanup | avatar orphan delete on profile-miss | staging cleanup on failure/crash; orphan reconciliation (see §6) |
| 14 | Config | `CHATAPP_AVATAR_DIR` only | `CHATAPP_ATTACHMENT_DIR` (separate root) + transfer timeout/limit knobs |
| 15 | Wire protocol | avatar token messages only | new `file.*` control messages (SDD §3) for upload/download token + attachment metadata |

---

## 4. Proposed upload workflow

```
1. Client → server (main TLS JSON connection): file.upload_token request
   { conversationId, originalName, contentType, sizeBytes, operationId, sha256? }
2. Server authorizes (see §8), validates size ≤ 100 MB and type policy,
   issues single-use upload token bound to {username, conversationId, size, operationId}
   + transfer endpoint (host/port). Rejects with FILE_TOO_LARGE / unauthorized / blocked.
3. Client opens SEPARATE TLS connection (port 5001), sends token + "upload",
   streams the file (64 KB chunks, WriteFromStreamAsync) — never whole-file in RAM.
4. Server streams into staging file  attachments/staging/{guid}.part,
   enforcing the size cap from the framing header; computes SHA-256 while copying.
5. Server validates: actual size == declared size; SHA-256 == declared (if provided);
   type policy. On any failure → delete staging file → rejected status. (SR-08)
6. Atomic promotion: File.Move(staging → attachments/ab/{storageName})  (partitioned)
7. Persist metadata + message in ONE transaction (S4 pattern for groups):
   INSERT message (message_type='ATTACHMENT', operation_id) idempotently
   + INSERT attachments row (storage_name UNIQUE, sha256, size, content_type, original_name)
8. ACK sender (operation_conflict on duplicate-with-different-content), then push:
   PRIVATE → recipients online via sessions (bidirectional block already checked);
   GROUP  → active members inside WithDeliveryGateAsync (O5).
9. Failure compensation: if step 7 fails after promotion → delete promoted file
   (compensating action — the open DECISION_OVERRIDES item).
```

Duplicate `operationId` handling: reuse the `SavePrivateAsync`/`SaveGroupMessageAsync` pattern — same content ⇒ return original result (`WasDuplicate`, no re-push); different content/conversation ⇒ `operation_conflict`. The upload token itself is single-use, so a retried upload needs a fresh token; idempotency lives at the message layer.

## 5. Proposed download workflow

```
1. Client → server (main connection): file.download_token request { messageId }
2. Server authorizes: authenticated caller; message exists, not soft-deleted;
   PRIVATE → caller is participant; GROUP → caller has (or had, per history
   boundary policy — decision D2 in §12) access; load attachment metadata.
3. Issue single-use download token bound to {username, attachmentId/storageName}.
4. Client opens separate TLS connection, sends token + "download".
5. Server RE-CHECKS authorization at transfer start (fresh DB read, §8) —
   token possession alone is not sufficient.
6. Server streams file from disk (WriteFromStreamAsync) + sends stored
   content-type; client streams to disk (CopyPayloadToStreamAsync) and
   verifies SHA-256 after completion; mismatch ⇒ discard + error (integrity only —
   SDD §8: "SHA-256 is an integrity check, not authentication").
```

---

## 6. Storage design

1. **Configurable root:** `CHATAPP_ATTACHMENT_DIR` (new), default `%ProgramData%\SecureChatApp\attachments`; created at startup. Separate from `CHATAPP_AVATAR_DIR` so avatar quotas/validation never interact with attachments.
2. **Partitioning:** two-level shard by storage-ID prefix, e.g. `attachments/ab/abcdef01….jpg` — avoids flat-directory degradation at large file counts (SDD-019 "Partitioned storage directories").
3. **Random server-side IDs:** keep the existing `Guid.NewGuid("N")` scheme; `original_name` is metadata only, never used in paths (SAD §10).
4. **Temporary staging:** `.part` file inside a `staging/` subfolder (or same dir with `.tmp-` prefix as today) — staging and final must be on the same volume so promotion is an atomic rename.
5. **Atomic promotion:** `File.Move(staging, final)` — already the proven avatar pattern; crash between promotion and DB commit leaves an orphan file, handled by (9).
6. **Metadata persistence:** `attachments` row in the same transaction as the ATTACHMENT message insert; `storage_name` UNIQUE constraint is the natural idempotency guard for storage names.
7. **SHA-256:** computed incrementally during the staging copy (`IncrementalHash`/`SHA256.HashData` over chunks) — no second read pass needed; stored in a new `sha256` column (migration required, deferred per task scope).
8. **Partial upload cleanup:** framing failure, size violation, hash mismatch, cancellation, or the 30 s/idle timeout ⇒ delete staging file in a `finally`/catch path (avatar storage already does TryDelete on both paths).
9. **Orphan cleanup:** startup or periodic sweep: staging files older than a threshold are deleted; promoted files with no `attachments` row (crash between steps 6 and 7) are reconciled/deleted. Keep it simple — a startup sweep is sufficient for P0.
10. **Disk quota/capacity risks:** 100 MB × 50 concurrent users (NFR-PERF-04) ⇒ up to ~5 GB in flight; no quota mechanism exists today. P0: enforce per-upload size limit + monitor free disk space before accepting staging (reject with a clear error when low). Per-user/per-conversation quotas are future hardening, not P0.

No new storage services are proposed — one new `IFileStorage`-style implementation reusing the proven avatar patterns.

---

## 7. Database integration

1. **Existing attachment metadata fields:** `attachments(id, message_id, original_name, storage_name UNIQUE, content_type, size_bytes CHECK>0, created_at)` — already migrated and dormant.
2. **Relationship to messages:** `message_id` FK, ON DELETE CASCADE, `IX_attachments_message_id`; message carries `message_type='ATTACHMENT'` (already legal per CHECK constraint).
3. **Relationship to conversations:** indirect via `messages.conversation_id` — authorization joins message → conversation → membership; no direct attachment↔conversation link needed.
4. **Upload lifecycle:** token issued (no DB write) → binary staged → promoted → message+attachment row committed → push. Only one DB write point, at the end.
5. **Metadata transaction boundaries:** message + attachment INSERT in ONE transaction (the group variant inside the S4 `FOR SHARE` transaction; private variant mirroring `SavePrivateAsync`). The COMMIT is the linearization point; the file promotion happens **before** the transaction, so a DB failure needs the compensating file delete (§4 step 9).
6. **Failure compensation:** DB failure after promotion ⇒ delete promoted file; crash window (promotion committed to disk, DB commit not) ⇒ orphan sweep (§6.9). DB row without file (should be impossible if promotion precedes commit) ⇒ download returns a deterministic not-found error.
7. **Duplicate operationId:** UNIQUE `UX_messages_sender_operation (sender_account_id, operation_id)` + the existing conflict/duplicate read-back pattern; attachment content compared alongside text/conversation for the conflict decision.
8. **Concurrent uploads:** distinct `operationId`s are independent; same `operationId` racing is resolved by the unique index (loser gets `WasDuplicate`); `storage_name` UNIQUE prevents double-insert of the same file row. Staging files are per-connection GUIDs — no shared temp state.
9. **File/message consistency:** promote-then-commit ordering guarantees a committed row always has its file; the reverse (file without row) is the tolerated, sweepable state. This matches SAD §18's requirement to define "file-upload cleanup and consistency".
10. **Migrations required:** yes, but **not in this task** — one migration to add `attachments.sha256` (char(64) or bytea, nullable for pre-existing rows). No other schema change is needed; everything else exists.

---

## 8. Authorization design

### Who may upload
- **PRIVATE:** authenticated sender who is a **participant of the live conversation** (or, for username-addressed first messages, a non-blocked counterpart — same rules as `PrivateMessageHandler`), **and** the bidirectional block check passes (`IsBlockedAsync` both directions — DECISION_OVERRIDES 2026-12-07). Blocked ⇒ reject before token issuance; nothing persisted.
- **GROUP:** authenticated sender with **ACTIVE membership** (`LeftAt IS NULL`) in a **live (non-soft-deleted) GROUP** conversation. Role is irrelevant for sending (MEMBER and ADMIN both may).

### Who may download
- **PRIVATE:** conversation participants only.
- **GROUP:** members with active membership, subject to the **history access boundary** (`HistoryAccessFrom`): a newly added member who cannot read the message (message predates `history_access_from`) must not be able to download its attachment either — the download check should apply the same `historyAccessFrom` filter used by `GroupHistoryHandler`/`GetGroupHistoryAsync`.
- **After leaving a group:** a former member fails the active-membership check ⇒ **no new download tokens**. Whether an already-issued token remains redeemable is exactly why (5) below exists.

### When authorization is checked
1. **At token issuance** (main connection): full authorization — authentication, conversation state, membership/participation, blocking, history boundary. This is where user-visible errors are produced.
2. **At binary-transfer start** (file connection): **mandatory re-check.** The token proves *who* the caller is (single-use, server-issued, bound to username + claims), but between issuance and connection the world can change: membership revoked, group soft-deleted, user blocked, message deleted. The server must re-validate the claims against current DB state when the transfer connection presents the token — **token issuance alone is NOT sufficient authorization** (explicit task requirement, and consistent with SAD §6: "File connection must authenticate and authorize independently or bind securely to existing session").

### Token validity after membership revocation
With claim-bound tokens + transfer-time re-check, a token issued before revocation becomes **inert**: `Redeem` succeeds cryptographically, but the re-check finds no active membership ⇒ rejected with the same generic status as any other denial (no enumeration). This preserves **O5** semantics: after a revocation COMMIT, no new delivery begins, and revoked members cannot pull content afterward. Alternative (embedding authorization *inside* the token with short TTL and no re-check) is rejected: it would allow a revoked member up to TTL of download and contradicts the task constraint.

### S4/O5 alignment
- Group attachment **send** uses the identical `SaveGroupMessageAsync` transaction (FOR SHARE → membership → insert → COMMIT = linearization point).
- Group attachment **push** enqueues inside `WithDeliveryGateAsync`; revocations hold `WithRevocationGateAsync` across their commit — no interleave (lock ordering: DB lock → gate → outbound channel; no socket I/O under the gate).

---

## 9. Security analysis

| Threat | P0 requirement | Mitigation (existing / to build) |
|---|---|---|
| Oversized payload (>100 MB) | **P0** (SR-08, MEDIA-08) | `ReadHeaderAsync(maxBytes: 100 MB)` rejects **before** reading body; client pre-check; staging size enforcement during copy |
| Malformed framing | **P0** | Existing: `InvalidDataException` on bad header/truncation; per-connection failure isolation in accept loop |
| Path traversal | **P0** (SR-08) | Existing shape-check pattern (hex GUID + known extension, length-bound) reused; `original_name` never touches the filesystem |
| Content-type spoofing | **P0** | Server derives/validates type: magic-byte sniffing for images (existing `ImageFormatValidator`); for documents P0 = size + extension allowlist + server-set content type from its own validation, not client claim alone |
| SHA-256 mismatch | **P0** (SDD-018) | Server computes during staging; client verifies after download; mismatch ⇒ reject/discard, nothing persisted |
| Interrupted upload | **P0** | Timeout/cancellation ⇒ staging delete (finally); orphan sweep for crash window |
| Interrupted download | **P0** | Client discards partial file on failure; server streams read-only — no server state to clean |
| Token replay | **P0** | Existing atomic single-use `TryRemove` redeem; replay indistinguishable from unknown token |
| Unauthorized file access | **P0** (SR-04) | Authorization at issuance **and** re-check at transfer start (§8); generic denials, no enumeration |
| Concurrent transfers / resource exhaustion | **P0** (bounded) | Bounded memory (64 KB chunks, no whole-file RAM); per-connection timeout; **new:** cap concurrent attachment transfers (semaphore) + disk-space check before staging. Per-user quotas = future |
| Antivirus / malware scanning | **Future hardening** (P1+) | Out of scope; document as accepted risk |
| Resumable/chunked upload | **Future** | SAD §10: "No resumable/chunk-state upload in Core" — a failed 100 MB upload restarts from zero in P0 |
| Transfer progress events | **P1** (MEDIA-09/10) | Not P0 |

---

## 10. Concurrency considerations

- **Single-use tokens** are already race-safe (`ConcurrentDictionary.TryRemove`).
- **Same-operationId races** resolve via `UX_messages_sender_operation` (loser reads winner, returns duplicate) — proven pattern.
- **Group send vs revocation:** attachment sends must run persistence + push exactly like `GroupSendMessageHandler` (S4 transaction + O5 delivery gate). Never nest the non-reentrant per-group gate (M5-T6 lesson: repo methods that take the gate must never be called inside `WithRevocationGateAsync`).
- **Staging isolation:** one GUID-named staging file per connection; no shared temp paths; promotion is atomic rename on the same volume.
- **Transfer-time re-check races:** the re-check at transfer start is a point-in-time DB read; a revocation committing *during* the subsequent streaming is accepted (same linearization reasoning as S4 — the re-check read is the authorization point for that transfer). Streaming must not hold DB transactions or the delivery gate open (no socket I/O under gates — M5-T6 lock-ordering rule).
- **Concurrent transfer cap:** a server-wide semaphore (e.g. 4–8 concurrent attachment transfers) prevents 50 users × 100 MB from exhausting disk/sockets; excess gets a deterministic busy rejection.
- **30 s timeout replacement:** keep a hard bound (testing rules: every real resource has a timeout) but make it two-phase: short handshake/control timeout (30 s) + payload-phase idle timeout (e.g. 60 s of no bytes) or a total budget sized from declared size — exact policy is an open decision (§12, D4).

---

## 11. Required test plan (all bounded, deterministic, `securechat_test` only; `securechat_dev` untouched)

**Unit tests (no PostgreSQL):**
1. Framing: 100 MB boundary headers (exactly 100 MB accepted, +1 rejected) via `ReadHeaderAsync(maxBytes)`.
2. Streaming helpers: `CopyPayloadToStreamAsync`/`WriteFromStreamAsync` round-trip, chunk boundaries, cancellation mid-copy, truncated source.
3. Attachment storage: partitioned path construction, staging→promotion atomicity, traversal-shape rejection (new extension set), staging cleanup on forced failure.
4. SHA-256: incremental hash equals whole-buffer hash; mismatch detection.
5. Token service: claim-bound tickets, expiry, wrong-kind, single-use replay, transfer-time re-check logic with fake repositories (revoked membership ⇒ reject).
6. Size/type policy: oversized, zero-byte, disallowed extension, spoofed content type.

**PostgreSQL integration tests (`Chat.Server.Tests`, real DB, hard timeouts):**
7. Upload→message→attachment row committed atomically; `sha256` persisted; `storage_name` unique.
8. Duplicate `operationId`: same content ⇒ duplicate (no second row/file); different content ⇒ `operation_conflict`.
9. Private attachment: participant ok; non-participant rejected; **bidirectional block** (either direction) rejects before persistence.
10. Group attachment: active MEMBER and ADMIN ok; non-member rejected; soft-deleted group rejected.
11. History boundary: member with `history_access_from` after the message cannot download; former member cannot get a token.
12. Revocation concurrency: leave/remove/delete committing under `WithRevocationGateAsync` while an attachment send/push is in flight — no push to revoked member (O5), no deadlock (single-gate discipline).
13. Failure compensation: forced DB failure after promotion ⇒ file deleted; orphan sweep removes stale staging/promoted files.
14. Concurrent same-operationId uploads (parallel tasks) ⇒ exactly one message + one attachment row + one file.

**TLS loopback tests (real client vs real `FileTransferListener`, existing harness pattern in `FileTransferLoopbackTests`):**
15. 100 MB streaming upload/download round-trip with SHA-256 verification, bounded memory assertion (no `byte[]` of payload size).
16. Oversized header rejected before body read; malformed framing rejected; connection disposed.
17. Interrupted upload (client aborts mid-stream) ⇒ staging cleaned, server survives, next transfer ok.
18. Interrupted download (server-side cancellation) ⇒ client discards partial file.
19. Token replay after successful transfer ⇒ rejected.
20. Transfer-time re-check: valid token, membership revoked between issuance and connect ⇒ rejected.
21. Timeout policy: stalled payload connection terminated within bound; slow-but-active transfer NOT killed (regression for the 30 s whole-connection timeout).

**WPF E2E (manual/scripted, at M6 final verification):** private image + document send/preview/download, group attachment with membership changes mid-flight, offline recipient syncs attachment from history on login.

**Regression:** full existing suites (Protocol 49, Client 63, Server 733) must stay green; avatar transfer tests must be untouched in behavior.

---

## 12. Unresolved design decisions (need user/approved decisions before implementation)

| # | Decision | Options | Recommendation |
|---|---|---|---|
| D1 | Token lifetime & backing for 100 MB transfers | (a) keep 60 s in-memory, issue at last moment; (b) size-proportional TTL (e.g. 60 s + 2 s/MB); (c) DB-backed tokens | **(b)** — simple, keeps in-memory single-use semantics; re-check at transfer start covers revocation |
| D2 | Download after leaving a group (message received while member) | (a) deny strictly (active membership required); (b) allow via history boundary like text history | **(a) for P0** — matches `GroupHistoryHandler` former-member behavior; simplest consistent rule |
| D3 | Allowed attachment types in P0 | (a) any type, size-capped; (b) extension allowlist (images + common documents) | **(b)** — SR-08 "validate file type"; allowlist is cheap and auditable |
| D4 | Payload-phase timeout policy | (a) idle timeout (e.g. 60 s no bytes); (b) total budget from declared size; (c) both | **(c)** — hard bound preserved (testing rules), slow links still succeed |
| D5 | `sha256` column type | char(64) hex vs bytea | **char(64)** — matches hex token style, debuggable in psql |
| D6 | Client-side pre-hash (declared sha256 in token request) | yes/no | **No for P0** — server hash is authoritative; client verify-after-download only (avoids double read of 100 MB) |
| D7 | Concurrent transfer cap value | 2–8 | **4** initially, configurable via env |
| D8 | Orphan sweep trigger | startup-only vs periodic | **Startup-only for P0** |
| D9 | Whether upload token request carries `operationId` (binding upload to the future message) | yes/no | **Yes** — enables end-to-end idempotency and audit |

Open DECISION_OVERRIDES items this design resolves: "Define upload staging/metadata cleanup transaction or compensating action" (§4 step 9, §6.9, §7.6).

---

## 13. Recommended implementation phases

| Phase | Content | Exit criteria |
|---|---|---|
| **M6-T2a — Storage core** | `IAttachmentStorage` (stream API, partitioned, staging/promotion, SHA-256 incremental, cleanup), size/type policy, unit tests | Unit tests green; no wire changes |
| **M6-T2b — Migration** | EF migration: `attachments.sha256` (+ nothing else) | Migration applies to `securechat_test`; suites green |
| **M6-T2c — Server transfer path** | Wire `CopyPayloadToStreamAsync` into upload; stream download from disk; two-phase timeout; concurrency cap; claim-bound tokens + transfer-time re-check | Loopback tests 15–21 green |
| **M6-T2d — Control protocol + handlers** | `file.upload_token` / `file.download_token` handlers with full authorization (§8); attachment message persistence (private + group, S4/O5 patterns); failure compensation | Integration tests 7–14 green |
| **M6-T2e — Client** | Streaming `FileTransferClient` paths, `file.*` requests on `TlsChatConnection`, WPF attach/download UI (non-blocking, NFR-PERF-05) | Client tests green; manual smoke |
| **M6-T3+ — Notifications** | Unread counts, in-app notifications (NOTI-01/03/04), group-management events deferred from O3 | Per M6 plan |

Each phase: one small change set, build + relevant suites after every step, one file per commit, no push.

---

## 14. Scope compliance

- No production code modified; no migrations created; no attachments implemented; no notifications; M6-T2 not started; M6 not frozen.
- Investigation artifacts: this report only (committed separately, one file per commit).
- `securechat_dev` untouched; all analysis against `securechat_test` schema and frozen M0–M5 code.
