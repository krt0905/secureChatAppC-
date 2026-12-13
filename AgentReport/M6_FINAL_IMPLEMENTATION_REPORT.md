# M6 Final Implementation Report

Milestone: M6 (Separate TLS file channel, streaming attachments, avatars, unread, in-app notifications)
Branch: `userGUIdev` — **M6 NOT frozen** (per standing instruction; awaiting user review).

## 1. Scope delivered

| Phase | Task | Status |
|-------|------|--------|
| A | M6-T2d-2 upload persistence (server) | COMPLETE (prior session) |
| B | M6-T2d-3 download loopback tests | COMPLETE — commit `9f6372a` |
| C | M6-T2d-4 real-PG lifecycle tests | COMPLETE — commit `6baffa3` |
| D | M6-T2e WPF attachment UI | COMPLETE — commits `94a65a6`…`b7dd9c0` |
| E | Notifications (approved scope) | ASSESSED — see §5 |
| F | Full regression + this report | COMPLETE |

## 2. Phase D — WPF attachment UI (M6-T2e)

### Changed files (one commit per file)

| Commit | File | Change |
|--------|------|--------|
| `94a65a6` | `src/Chat.Client.Core/IChatTransport.cs` | Added `UploadAttachmentStreamAsync` / `DownloadAttachmentStreamAsync` (additive interface methods, doc-comments mirror avatar methods). |
| `2cbaa53` | `src/Chat.Client.Infrastructure/TlsChatConnection.cs` | Implemented both methods: dedicated TLS transfer connection via `FileTransferClient(_pinnedFingerprint)`, `ResolveTransferHost` rule (advertised host wins, else connected host, never hardcoded fallback). |
| `3652fa7` | `Tests/UnitTests/Chat.Client.Tests/FakeChatTransport.cs` | Stub implementations + `FailAttachmentTransfer` / `AttachmentContentType` knobs (required by additive interface change). |
| `6f068e4` | `src/Chat.Client.Wpf/PrivateChatWindow.xaml` | Added `📎 Đính kèm` button (`PrivateAttachButton`) in a new Auto column before Send. |
| `3cccc41` | `src/Chat.Client.Wpf/PrivateChatWindow.xaml.cs` | Upload flow (OpenFileDialog → client-side validation → token request → streamed upload) + download flow (double-click line → token request → SaveFileDialog → streamed download) + `FileTokenErrorToVietnamese` mapping. |
| `f2de091` | `src/Chat.Client.Wpf/GroupChatWindow.xaml` | Same attach button (`GroupAttachButton`). |
| `b7dd9c0` | `src/Chat.Client.Wpf/GroupChatWindow.xaml.cs` | Same upload/download flow for group conversations. |

### Implementation notes

- **Streaming, non-blocking (NFR-PERF-05)**: upload reads the file with `FileStream` and streams 64 KB chunks via `FileTransferClient.UploadStreamAsync`; the whole file is never buffered in memory. Download streams into the save target. All I/O is async; Attach/Send buttons are disabled during transfer; StatusText shows progress and result.
- **Client-side pre-validation** mirrors the server `AttachmentTypePolicy`: extension allowlist (.jpg .jpeg .png .webp .pdf .txt .docx .xlsx .pptx), size 1..104857600 bytes via `FileInfo.Length` (no file read).
- **Download affordance**: double-click a message line → `RequestAttachmentDownloadTokenAsync(messageId)` → SaveFileDialog (suggested name extracted from the line text) → streamed download. Non-attachment messages are rejected by the server with `attachment_not_found` → "Tệp đính kèm không tồn tại hoặc đã bị xóa."
- **Security**: transfer tokens and storage names are never logged or displayed; the transfer connection uses the same certificate-pinning policy as the main connection; no TLS validation bypass.
- **Known wire limitation (documented, not changed)**: the upload ACK carries no message id and history/receive payloads carry no message-type discriminator, so attachment messages render as normal lines showing the original file name. No protocol change was made (would be breaking).

## 3. Phase E — notifications (approved scope only)

Assessed against SRS §3.9, AC-SYS-11/12, SDD-017, DECISION_OVERRIDES O3:

- **NOTI-01 (online/offline, P0)**: ALREADY IMPLEMENTED. Server sends `presence.list` on login and `presence.changed` on connect/disconnect (`AuthMessageHandler`, `LogoutMessageHandler`, `server.cs`); ChatWindow renders the online-user list (`OnlineUsersList`) and updates it live.
- **NOTI-03 (in-app new message notification, P0)**: ALREADY IMPLEMENTED. ChatWindow displays `[RIÊNG] {sender}: {text}` and `[NHÓM {name}] {sender}: {text}` notification lines for private/group messages received outside the focused conversation window.
- **NOTI-04 (unread count, P0)**: **BLOCKED — needs approval.** SDD-017 derives unread from a `last_read_message_id` cursor per membership, but the cursor column does not exist in the schema, there is no mark-read wire message, and no unread-count API. Implementing it requires a schema migration + new protocol messages (breaking-scope change) — reported for user decision instead of invented.
- **O3 group-management push events** (deferred from M5-T6 to M6): **BLOCKED — needs approval.** No approved wire design exists for group-management events; implementing would require new protocol message types. Reported for user decision.

## 4. Verification evidence

| Suite | Command | Result |
|-------|---------|--------|
| Build | `dotnet build ChatApp.sln -p:EnableWindowsTargeting=true --nologo -v q` | **Build succeeded** |
| Protocol | `dotnet test Tests/UnitTests/Chat.Protocol.Tests/Chat.Protocol.Test.csproj --no-build` | **49/49 passed** |
| Client | `dotnet test Tests/UnitTests/Chat.Client.Tests/Chat.Client.Tests.csproj --no-build` | **99/99 passed** (was 63 before M6; growth from M6 attachment/avatar suites) |
| Server (real PG) | `$env:CHATAPP_TEST_DB='…securechat_test…'; dotnet test Tests/IntegrationTests/Chat.Server.Tests/Chat.Server.Tests.csproj --no-build` | **857/857 passed, 0 skipped** |
| Attachment lifecycle (subset) | `--filter "FullyQualifiedName~AttachmentLifecycle"` | **8/8 passed** |
| Download loopback (subset) | `--filter "FullyQualifiedName~AttachmentDownloadLoopback"` | **7/7 passed** |

## 5. Commit list (this session)

| Commit | File |
|--------|------|
| `458a651` | `AgentReport/M6_REMAINING_IMPLEMENTATION_REPORT.md` |
| `9f6372a` | `Tests/UnitTests/Chat.Client.Tests/AttachmentDownloadLoopbackTests.cs` |
| `6baffa3` | `Tests/IntegrationTests/Chat.Server.Tests/AttachmentLifecycleTests.cs` |
| `94a65a6` | `src/Chat.Client.Core/IChatTransport.cs` |
| `2cbaa53` | `src/Chat.Client.Infrastructure/TlsChatConnection.cs` |
| `3652fa7` | `Tests/UnitTests/Chat.Client.Tests/FakeChatTransport.cs` |
| `6f068e4` | `src/Chat.Client.Wpf/PrivateChatWindow.xaml` |
| `3cccc41` | `src/Chat.Client.Wpf/PrivateChatWindow.xaml.cs` |
| `f2de091` | `src/Chat.Client.Wpf/GroupChatWindow.xaml` |
| `b7dd9c0` | `src/Chat.Client.Wpf/GroupChatWindow.xaml.cs` |
| (this commit) | `AgentReport/M6_FINAL_IMPLEMENTATION_REPORT.md` |

## 6. Known issues / remaining risks

1. **No message id in upload ACK** (wire limitation §17): the sender's own attachment line appears only via delivery/history, not a local echo.
2. **Attachment display ambiguity**: history/receive payloads carry no message-type flag; attachment messages render as filename text. Download on a non-attachment line fails gracefully with `attachment_not_found` → Vietnamese feedback.
3. **Ambiguous-commit file retention**: stored file retained until orphan sweep removes it if unreferenced (mitigated by the reconciler from Finding 2 of the remaining-implementation report).
4. **NOTI-04 and O3 group events blocked** pending user approval (schema migration + new protocol messages required).
5. **Block-race** (Finding 3 of the remaining-implementation report): documented, awaiting user decision.
6. **Milestone freeze**: NOT performed; M6 remains open on `userGUIdev` per standing instruction.
