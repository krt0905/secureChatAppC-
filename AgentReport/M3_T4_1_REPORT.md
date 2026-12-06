# M3-T4.1 Report — File Transfer Foundation Review

**Task:** Verify the file-transfer foundation is correct, secure and extensible for future M6 attachments; make the smallest safe corrections.
**Branch:** `userGUIdev` (base: `440a822` — M3-T4 report)
**Status:** Complete. M3-T5 NOT started; M3 NOT frozen.

---

## 1. Current Streaming/Buffering Behavior (as found)

**Data path before this task (fully buffered):**

```
UPLOAD
  WPF: File.ReadAllBytesAsync → byte[] (≤ 5 MB)
  → TlsChatConnection.UploadAvatarAsync (byte[])
  → FileTransferClient.UploadAsync → FileTransferFraming.WriteTransferAsync
      (4-byte BE length header + whole payload in one WriteAsync)
  SERVER: FileTransferFraming.ReadHeaderAsync (validates ≤ 5 MB)
        → ReadPayloadAsync → new byte[length] (whole payload in RAM)
        → FileSystemAvatarStorage.SaveAsync (validates magic bytes,
          writes .tmp-{guid}.part, File.Move to final name)
        → UpdateAvatarPathAsync (DB) → delete previous file

DOWNLOAD
  SERVER: LoadAsync → byte[] in RAM → WriteTransferAsync (type + content)
  CLIENT: ReadHeaderAsync + ReadPayloadAsync → byte[] → BitmapImage
```

**Verdict:** for the 5 MB avatar limit this is correct and safe — the header is validated *before* allocation, so a malicious peer can never force a huge allocation. But `ReadPayloadAsync`/`WriteTransferAsync` materialize the entire payload as one `byte[]`; a future 100 MB attachment would allocate a single 100 MB array on both sides. That violates review item 7.

## 2. Changes Made

### 2.1 Streaming path (PART 1) — `src/Chat.Protocol/FileTransferFraming.cs` (`fbba3c9`)

Added two chunked helpers (wire format **unchanged**; avatars still use the buffered path — smallest safe change):

- `CopyPayloadToStreamAsync(stream, length, target)` — reads a declared payload in fixed 64 KB chunks (`StreamCopyBufferSize`) into any `Stream`. Memory is bounded by 64 KB regardless of payload size. Throws `EndOfStreamException` on peer disconnect mid-transfer.
- `WriteFromStreamAsync(stream, source, length)` — writes header + streams the payload from a source `Stream` in 64 KB chunks.
- `MaxTransferBytes` raised 64 MB → **128 MB** so the framing cap genuinely covers the anticipated 100 MB attachment ceiling with margin.
- `DefaultTransferPort = 5001` constant added (documented fallback, see 2.2).

The 4-byte int32 length header supports payloads up to 2 GB — far beyond 100 MB. M6 attachments can adopt the streaming helpers without any protocol change. **No attachment implementation was added** (per instruction 6).

The 5 MB avatar limit is preserved everywhere: `FileTransferLimits.MaxAvatarBytes` unchanged, enforced by `ReadHeaderAsync` cap (before allocation), `ImageFormatValidator.Validate`, `FileSystemAvatarStorage.SaveAsync`, and the WPF client pre-check.

### 2.2 Transfer endpoint (PART 2)

**As found:** both token handlers hardcoded `transferHost = "127.0.0.1"`, `transferPort = 5001`; the WPF window had a second hardcoded fallback `token.Host ?? "127.0.0.1"`. This breaks any non-loopback deployment.

**Changes:**

| File | Change |
|---|---|
| `src/Chat.Server/Handlers/FileTransferEndpointOptions.cs` (new, `e4d547b`) | Options object: `AdvertisedHost` (nullable) + `Port`. `FromEnvironment()` reads `CHATAPP_TRANSFER_HOST` (optional) and `CHATAPP_TRANSFER_PORT` (optional, validated 1–65535, falls back to default on garbage). |
| `AvatarUploadTokenMessageHandler.cs` (`9881b13`) / `AvatarDownloadTokenMessageHandler.cs` (`3631cb7`) | Constructor takes `FileTransferEndpointOptions` via DI; hardcoded defaults removed. When no host is configured the token result carries `Host = null` — the server does **not** advertise an address. |
| `ServerServiceConfig.cs` (`5f07bea`) | `services.AddSingleton(FileTransferEndpointOptions.FromEnvironment())`. |
| `server.cs` (`37fd8c2`) | Transfer listener port read from `CHATAPP_TRANSFER_PORT` (same value the handlers advertise), default `FileTransferLimits.DefaultTransferPort`. |
| `IChatTransport.cs` (`826f45f`) | `host` parameter now `string?`. |
| `TlsChatConnection.cs` (`417d546`) | Remembers the authenticated chat-connection host (`_connectedHost`). `ResolveTransferHost`: advertised host wins; otherwise the chat host is reused; if neither exists → `InvalidOperationException` (fail-fast, **no hardcoded loopback fallback**). |
| `ProfileWindow.xaml.cs` (`e2aa4b9`) | `?? "127.0.0.1"` fallbacks removed; port falls back to `FileTransferLimits.DefaultTransferPort` only. |

**Security preserved:** TLS 1.2/1.3-only, OS certificate validation, and dev pinning (`DevCertificatePinning`) are unchanged on the transfer connection — the pin is applied to whichever host is actually dialed, so reusing the chat host is validated exactly like an advertised host. No validation bypass was introduced.

## 3. Testing (PART 3)

New/updated coverage (all requirements from the task):

| Requirement | Tests |
|---|---|
| Avatar upload/download regression | Existing 12 loopback tests still green (valid JPEG/PNG/WebP upload, invalid format, download round-trip, etc.) |
| Transfer endpoint selection | `UploadAvatarAsync_NoAdvertisedHost_ReusesChatConnectionHost`, `UploadAvatarAsync_AdvertisedHost_IsUsed`, `UploadAvatarAsync_NoHostAnywhere_FailsFast` (client, real TLS loopback); `UploadToken_NoAdvertisedHost_HostIsNull`, `UploadToken_ConfiguredHost_IsAdvertised`, `DownloadToken_NoAdvertisedHost_HostIsNull`, `FromEnvironment_ParsesHostAndPort` (7-case theory) (server) |
| Invalid transfer size | `ReadHeaderAsync_ZeroLength/NegativeLength/LengthAboveCap_ThrowsInvalidData`, `ReadHeaderAsync_LengthAtCap_IsAccepted` |
| Interrupted transfer cleanup | `CopyPayloadToStreamAsync_PeerDisconnectsMidTransfer_ThrowsEndOfStream` (nothing fabricated beyond truncation) + existing `Upload_InterruptedConnection_LeavesNoPartialFile` |
| Token expiration and reuse | Existing `Redeem_ExpiredToken_ReturnsNull`, `Redeem_ValidToken_AndConsumesIt` (single-use), `Redeem_WrongKind_ReturnsNull` — all still green |
| 100 MB framing capability without 100 MB allocation | `Framing_Supports100MbPayloadLength_WithoutHugeAllocation` (header encodes 100 MB; a >3-buffer slice streams through the chunked path; asserts the copy buffer stays < 1 MB), `Limits_TransferCapSupports100MbAttachments` |

## 4. Build / Test Results

```
dotnet build ChatApp.sln -p:EnableWindowsTargeting=true --nologo -v q
→ Build succeeded. (EXIT=0)
```

| Suite | Result |
|---|---|
| Protocol (`Tests/UnitTests/Chat.Protocol.Tests`) | **Passed! 49/49** (was 30; +19 framing tests) |
| Client (`Tests/UnitTests/Chat.Client.Tests`) | **Passed! 49/49** (was 46; +3 endpoint tests) |
| Server (`Tests/IntegrationTests/Chat.Server.Tests`, with `CHATAPP_TEST_DB`) | **Passed! 276/276** (was 266; +10 endpoint tests) |

## 5. Commits (one file per commit)

| Commit | File |
|---|---|
| `fbba3c9` | src/Chat.Protocol/FileTransferFraming.cs |
| `e4d547b` | src/Chat.Server/Handlers/FileTransferEndpointOptions.cs (new) |
| `9881b13` | src/Chat.Server/Handlers/AvatarUploadTokenMessageHandler.cs |
| `3631cb7` | src/Chat.Server/Handlers/AvatarDownloadTokenMessageHandler.cs |
| `5f07bea` | src/Chat.Server/ServerServiceConfig.cs |
| `37fd8c2` | src/Chat.Server/server.cs |
| `826f45f` | src/Chat.Client.Core/IChatTransport.cs |
| `417d546` | src/Chat.Client.Infrastructure/TlsChatConnection.cs |
| `e2aa4b9` | src/Chat.Client.Wpf/ProfileWindow.xaml.cs |
| `debac63` | Tests/UnitTests/Chat.Protocol.Tests/FileTransferFramingTests.cs (new) |
| `2199791` | Tests/UnitTests/Chat.Client.Tests/FakeChatTransport.cs |
| `5e0970e` | Tests/UnitTests/Chat.Client.Tests/FileTransferLoopbackTests.cs |
| `b1209c8` | Tests/IntegrationTests/Chat.Server.Tests/AvatarFileTransferTests.cs |

## 6. Remaining Risks

1. **Avatar upload/download still fully buffered** (by design, smallest safe change): 5 MB avatars are fine buffered; M6 attachments must switch to the new `CopyPayloadToStreamAsync`/`WriteFromStreamAsync` helpers (and a stream-based `IFileStorage`) when implemented. The helpers are tested but not yet exercised by any production path.
2. **`ServerServiceConfig.FileTransferPort` constant is now unused** by `server.cs` (replaced by env + `DefaultTransferPort`). Left in place for backward compatibility; can be removed in a later cleanup.
3. **Advertised host is global, not per-connection**: if the server is reachable under different names from different networks, a single `CHATAPP_TRANSFER_HOST` cannot express that. The null-host fallback (client reuses chat host) covers the common case.
4. **No disk-quota / malware scanning** (carried over from M3-T4 report) — unchanged.
5. **Untracked scratch files** (logs, `check-*.sql`, etc.) remain uncommitted, as before.
