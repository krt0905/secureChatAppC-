# M3-T4 Report — Avatar Management (P0)

**Task:** Implement P0 Avatar Management using a reusable file-transfer foundation.
**Branch:** `userGUIdev` (base: `a8a1556` — M3-T3 final verification report)
**Status:** Implementation complete, all tests green, awaiting review. M3-T5 NOT started; M3 NOT frozen.

---

## 1. Requirement IDs and Scope

Implemented (from the user's M3-T4 spec):

| # | Requirement |
|---|-------------|
| R1 | Separate authenticated TLS connection for file transfer; NO binary image data inside JSON messages |
| R2 | Max 5 MB per avatar |
| R3 | JPEG / PNG / WebP only — validated by ACTUAL file format (magic bytes), not extension |
| R4 | Random server-side Storage ID (client never names the file) |
| R5 | Stream to temp storage, then move to permanent storage |
| R6 | `user_profiles.avatar_path` updated ONLY after successful storage |
| R7 | Temp/partial files cleaned up on failed uploads |
| R8 | Path traversal prevention |
| R9 | Download with server-controlled ID + permission validation |
| R10 | Avatar display + upload in WPF ProfileWindow |
| R11 | Avatar preserved across logout/re-login (persisted in DB + filesystem) |
| R12 | Windows file system storage, configurable, no hardcoded absolute paths |
| R13 | Design extensible for M6 attachments (limits/framing headroom) — attachments NOT implemented |

Explicitly out of scope (per spec): avatar removal (button shows "coming later" message), attachments, video/audio, resume, chunked upload, M3-T5, milestone freeze.

## 2. Architecture Changes

**New dedicated binary channel.** The JSON chat channel (`MessageFraming`) caps messages at 1 MiB and is text-oriented. Avatars therefore travel over a **second TLS listener** (port 5001, `ServerServiceConfig.FileTransferPort`) with its own framing:

```
Chat.Protocol/FileTransferFraming.cs
  4-byte big-endian length + raw bytes (no JSON)
  FileTransferLimits: MaxAvatarBytes = 5 MB, MaxTransferBytes = 64 MB (M6 headroom), TokenLifetime = 60 s
```

**Token-mediated authentication.** The client never sends credentials on the transfer channel. It requests a single-use transfer token on the main authenticated JSON connection:

```
users.avatar_upload_token   → UsersAvatarTokenResult { TransferToken, Host, Port }
users.avatar_download_token → UsersAvatarTokenResult { TransferToken, Host, Port }
```

The token is a 256-bit random value (`RandomNumberGenerator`), single-use (atomic `ConcurrentDictionary.TryRemove`), kind-bound (`upload`/`download`), and expires after 60 s.

**Layering (reusable foundation for M6):**

```
Chat.Protocol            FileTransferFraming (wire format, limits)
Chat.Server.Core/Files   IFileStorage, IFileTransferTokenService,
                         ImageFormatValidator (magic bytes), FileValidationException
Chat.Server.Infrastructure  FileSystemAvatarStorage (IFileStorage impl)
Chat.Server/FileTransfer FileTransferTokenService, FileTransferServer + FileTransferListener
Chat.Client.Infrastructure  FileTransferClient (one instance = one transfer)
```

## 3. File-Transfer Implementation

**Server (`FileTransferServer.HandleConnectionAsync`):**
1. Read token (length-prefixed, cap 256 B) and kind (cap 16 B).
2. Redeem token — unknown/expired/reused/wrong-kind all rejected identically (status byte `1`).
3. **Upload:** write status `0` (redemption ok) → read payload header (cap 5 MB; oversized/invalid header rejected with explicit status `1` before any allocation) → read payload → validate + store → resolve profile → update `avatar_path` → delete previous avatar file after successful swap → final status `0`.
4. **Download:** resolve profile → load avatar → status `0` + content-type + bytes, or status `1` if absent/invalid.

**Failure cleanup:** if validation fails, the profile is missing, or the DB update fails, the just-stored file is deleted and status `1` is returned. If the peer disconnects mid-payload (`EndOfStreamException`), the temp file is never promoted, so nothing partial remains.

**Listener (`FileTransferListener.RunAsync`):** accept loop; per-connection TLS handshake (TLS 1.2/1.3, 30 s timeout) then `HandleConnectionAsync`; all expected failure categories (cancellation, auth, IO, socket, invalid data, disposed) are caught and the loop continues.

**Storage (`FileSystemAvatarStorage`):**
- Root: env `CHATAPP_AVATAR_DIR`, else `%ProgramData%/SecureChatApp/avatars` (configurable, no hardcoded absolute paths).
- Storage name: `Guid "N"` (32 hex chars) + extension from validated content type — server-controlled, random (R4).
- `ValidateStorageName`: exactly 32 lowercase hex + `.` + known extension → rejects path traversal (R8).
- Save: validate (empty / too large / unsupported format via magic bytes) → write `.tmp-{guid}.part` → `File.Move` to final name (R5). On any failure both temp and partial files are deleted (R7).
- Load: extension → content type mapping; Delete: best-effort.

**Format validation (`ImageFormatValidator`):** magic bytes only — JPEG `FF D8 FF`, PNG `89 50 4E 47 0D 0A 1A 0A`, WebP `RIFF????WEBP`. Extension is never trusted (R3).

## 4. Upload / Download Workflows

**Upload:**
```
WPF ProfileWindow (OpenFileDialog, client-side size/extension pre-check)
  → main TLS conn: users.avatar_upload_token
  ← UsersAvatarTokenResult { token, host, port }
  → NEW TLS conn (FileTransferClient): token + "upload" + image bytes
  ← status 0 → avatar stored, avatar_path updated, old file deleted
  ProfileWindow reloads avatar from server (single source of truth)
```

**Download (own or another user's avatar):**
```
main TLS conn: users.avatar_download_token (optional username; absent = own)
  ← token (profile without avatar OR unknown user → identical "not_found", no enumeration)
  → NEW TLS conn: token + "download"
  ← status + content type + bytes → BitmapImage (OnLoad + Freeze) in ProfileWindow
```

**Persistence across logout/re-login (R11):** the avatar lives in the server filesystem + `user_profiles.avatar_path`; the client caches nothing durable, so re-login re-downloads the same avatar.

**WPF details:** 96×96 `Border` + `Image` (UniformToFill); upload button hidden when viewing a non-own profile; failures during avatar load are non-fatal (profile still opens); remove button intentionally shows a "later phase" message (P0 scope).

## 5. Security Validation

- **No binary in JSON:** avatars use the separate framing/channel exclusively; the JSON path only ever carries tokens and metadata.
- **TLS:** transfer listener uses the same certificate and TLS 1.2/1.3-only policy as the main listener; client uses the same dev-pinning model (`DevCertificatePinning`), fail-closed.
- **Authorization:** upload token is issued only to the authenticated user and is bound to their own profile; download token is bound to a specific username; tokens are single-use, kind-bound, 60 s expiry, 256-bit random.
- **No user-controlled paths:** storage names are server-generated GUIDs; `ValidateStorageName` rejects anything but `^[0-9a-f]{32}\.(jpg|png|webp)$` (path traversal impossible).
- **Content validation:** magic bytes + 5 MB cap enforced server-side before allocation/storage; client-side pre-checks are UX only, never trusted.
- **No user enumeration:** unknown user and user-without-avatar return identical `not_found`.
- **Atomicity:** `avatar_path` updated only after successful storage; old file deleted only after successful swap; orphan files cleaned on every failure path.

## 6. Files Changed (26 files, one commit each)

| Commit | File |
|---|---|
| `82e1662` | src/Chat.Protocol/MessageTypes.cs |
| `837d27f` | src/Chat.Protocol/Contracts.cs |
| `8400be0` | src/Chat.Protocol/FileTransferFraming.cs (new) |
| `8bfb1c9` | src/Chat.Server.Core/Files/ImageFormatValidator.cs (new) |
| `1bd0c6b` | src/Chat.Server.Core/Files/IFileStorage.cs (new) |
| `11192af` | src/Chat.Server.Core/Files/IFileTransferTokenService.cs (new) |
| `bc9c311` | src/Chat.Server.Core/Profiles/IUserProfileRepository.cs |
| `4e576a7` | src/Chat.Server.Infrastructure/FileSystemAvatarStorage.cs (new) |
| `afe6626` | src/Chat.Server.Infrastructure/EfUserProfileRepository.cs |
| `7ada1c2` | src/Chat.Server/FileTransfer/FileTransferTokenService.cs (new) |
| `6f4bcf2` | src/Chat.Server/FileTransfer/FileTransferServer.cs (new) |
| `9bd0d64` | src/Chat.Server/Handlers/AvatarUploadTokenMessageHandler.cs (new) |
| `5ed0c42` | src/Chat.Server/Handlers/AvatarDownloadTokenMessageHandler.cs (new) |
| `8549d74` | src/Chat.Server/ServerServiceConfig.cs |
| `1e64d0d` | src/Chat.Server/server.cs |
| `24af340` | src/Chat.Client.Core/IChatTransport.cs |
| `3d0eb29` | src/Chat.Client.Infrastructure/TlsChatConnection.cs |
| `4f406a5` | src/Chat.Client.Infrastructure/FileTransferClient.cs (new) |
| `8c30218` | src/Chat.Client.Wpf/ProfileWindow.xaml |
| `929bc46` | src/Chat.Client.Wpf/ProfileWindow.xaml.cs |
| `42722da` | Tests/UnitTests/Chat.Client.Tests/FakeChatTransport.cs |
| `582bee4` | Tests/UnitTests/Chat.Client.Tests/Chat.Client.Tests.csproj |
| `46c9ada` | Tests/UnitTests/Chat.Client.Tests/FileTransferLoopbackTests.cs (new) |
| `da2437d` | Tests/IntegrationTests/Chat.Server.Tests/FileSystemAvatarStorageTests.cs (new) |
| `70015f1` | Tests/IntegrationTests/Chat.Server.Tests/AvatarFileTransferTests.cs (new) |
| `843fbae` | Tests/IntegrationTests/Chat.Server.Tests/UserProfileHandlerTests.cs |

## 7. Build Results

```
dotnet build ChatApp.sln -p:EnableWindowsTargeting=true --nologo -v q
→ Build succeeded. (EXIT=0)
```
Only NU1900 warnings (NuGet vulnerability-data network fetch failures) — environment noise, not code issues.

## 8. Test Results

| Suite | Command | Result |
|---|---|---|
| Protocol | `dotnet test Tests/UnitTests/Chat.Protocol.Tests/Chat.Protocol.Test.csproj --nologo` | **Passed! 30/30** |
| Server (integration, DB) | `$env:CHATAPP_TEST_DB=…; dotnet test Tests/IntegrationTests/Chat.Server.Tests/Chat.Server.Tests.csproj --nologo` | **Passed! 266/266** |
| Client (unit) | `dotnet test Tests/UnitTests/Chat.Client.Tests/Chat.Client.Tests.csproj --nologo` | **Passed! 46/46** |

New test coverage:
- **`FileTransferLoopbackTests` (12):** real `FileTransferClient` vs real `FileTransferServer` over TLS loopback — valid JPEG/PNG/WebP upload + storage + DB update; invalid format rejected with nothing stored; oversized header rejected; invalid token rejected; token reuse rejected; avatar replacement swaps files and deletes the old one; interrupted upload leaves no partial file; download round-trip; download without avatar rejected; download with invalid token rejected. All operations timeout-bounded (10 s `WaitAsync`).
- **`FileSystemAvatarStorageTests`:** valid formats stored, invalid rejected, oversize rejected, round-trip, delete, path-traversal storage-name rejection.
- **`AvatarFileTransferTests`:** unauthenticated token request rejected; token issued for authenticated user; wrong-kind redemption rejected; single-use enforcement; expiry.

**Debugging note (for the record):** during verification the loopback suite initially hung. Root causes found and fixed: (a) the server did not send a rejection status byte when the framing layer threw `InvalidDataException` on an oversized header, leaving a raw client waiting forever — the server now writes an explicit rejection; (b) one test reused a single connection for two transfers, violating the one-connection-per-transfer protocol — the test now opens a fresh connection. A stale `testhost` process from the hung run also had to be killed before rebuild (MSB3027).

## 9. Remaining Risks

1. **Avatar removal is not implemented** (P0 scope decision); the WPF button currently shows a placeholder message. Should be a follow-up task.
2. **No disk-quota / per-user storage accounting** — a user can replace avatars repeatedly; old files are deleted on swap, but there is no global cap on avatar directory growth beyond the 5 MB per-file limit.
3. **`TlsChatConnection` has pre-existing CS8603 nullable warnings** (lines ~165/181/221) — present before this task, untouched.
4. **Transfer host/port advertisement** defaults to `127.0.0.1:5001`; deploying the server behind NAT/containerization will require making the advertised host configurable (currently only the storage dir is env-configurable).
5. **No antivirus/malware scanning** of uploaded images (magic-byte validation confirms container format, not content safety) — acceptable for P0, worth noting for M6 attachments.
6. **Untracked scratch files** in the worktree (build/test logs, `check-*.sql`, `snap*.txt`, etc.) were deliberately NOT committed and remain untracked; they can be deleted at any time.
