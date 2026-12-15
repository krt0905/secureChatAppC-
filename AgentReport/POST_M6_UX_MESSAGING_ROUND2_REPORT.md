# POST-M6 UX & MESSAGING IMPROVEMENTS — ROUND 2 REPORT

- **Branch:** `debug`
- **Initial HEAD:** `fd2258c`
- **Final HEAD:** `f386d4f`
- **Date:** 2026 session (post-M6, round 2)
- **Scope:** 6 requested features (numbered per user request; feature 5 was not in the request list)

---

## 1. Executive summary

| # | Feature | Status |
|---|---------|--------|
| 1 | Registration must not auto-login | **COMPLETE** |
| 2 | Remove global chat area | **COMPLETE** |
| 3 | Online user double-click opens private chat | **COMPLETE** |
| 3b | Per-user "Xóa cuộc trò chuyện" + "Chặn người dùng" in private chat | **PARTIAL** (Block complete; Delete blocked on server API) |
| 4 | Media preview (image/video/audio/file cards) with .mp4/.mp3/.wav allowlist | **COMPLETE** (server-side rendering unverified — see §9) |
| 6 | Group invite search with per-row "Mời vào" buttons | **COMPLETE** |

Build: green. Tests: Protocol 49/49, Client 103/103, Server integration 895/895 (exit 0 on all three suites).

---

## 2. Requirement IDs and touchpoints

- **F1 (registration):** AUTH-01 flow; `RegisterWindow` / `ChatWindow` navigation.
- **F2 (global chat removal):** MSG-01/02 UI surface in `ChatWindow`.
- **F3 (online user → private chat):** MSG-01, presence list UX in `ChatWindow`.
- **F3b (delete conversation / block user):** MSG-01 conversation lifecycle; block reuses BLOCK-01 (`block_user` protocol).
- **F4 (media preview):** MEDIA-01/02 attachment policy (M6-T2a/M6-T2e/M6-T3 Phase D surfaces).
- **F6 (per-row invite):** GROUP-01 invite flow (M5-T1/M5-T2 + POST-M6 Bug 4 partial search).

Existing-code touchpoints: `ChatWindow.xaml(.cs)`, `PrivateChatWindow.xaml(.cs)`,
`GroupChatWindow.xaml(.cs)`, `GroupCreationWindow.xaml(.cs)`,
`src/Chat.Server.Core/Files/AttachmentTypePolicy.cs`.

---

## 3. Feature 1 — Registration without auto-login (COMPLETE)

- After successful registration the client returns to the login form instead of
  opening the main chat window; no session is created for the new account.
- Commit: `bace647` "Return to login after registration without auto-login".
- Files: registration window code-behind (see commit for exact path).

## 4. Feature 2 — Global chat removal (COMPLETE)

- The global chat area (shared room) was removed from `ChatWindow`: no
  `chat.receive` / `history.result` handling, no Send/History methods for the
  global area; history-paging fields removed.
- Notification handling (presence, `chat.system`, `private.received`,
  `groups.received`, `groups.event`, `error`) is preserved.
- Commits: `b73cc7e` (ChatWindow.xaml), `b2f781d` (ChatWindow.xaml.cs).

## 5. Feature 3 — Online user click opens private chat (COMPLETE)

- Double-clicking an online user in the sidebar opens
  `new PrivateChatWindow(_connection, _username, username)`; the tooltip was
  updated to reflect the new behavior.
- `internal string OwnedUsername` was added to `ChatWindow` so other windows
  can resolve the logged-in username.
- Commits: `b2f781d`, `701ce67` (tooltip).

## 6. Feature 3b — Delete conversation + block user (PARTIAL)

### 6.1 Block user — COMPLETE (client-only)

- `PrivateChatWindow` header now has a **"Chặn người dùng"** button.
- Flow: MessageBox confirmation (Vietnamese, warns both sides lose messaging)
  → `_connection.BlockUserAsync(_recipientUsername)` → success/error feedback
  via `StatusText` with `BlockErrorToVietnamese` mapping
  (`unauthorized` / `invalid_username` / `self_block` / `not_found` /
  `unavailable`) — same server API and error set as `SearchWindow`.
- Commits: `28c6217` (XAML), `ffc9ef5` (code-behind).

### 6.2 Delete conversation — BLOCKED (policy + server API decision needed)

**Blocker:** the server has **no per-user conversation-hide/delete API**.
Research findings:

- `ConversationEntity.DeletedAt` exists but is a *whole-conversation* soft
  delete ("reserved for a later milestone") — using it would hide the
  conversation for **both** participants, violating the spec constraint
  "never delete other participant's history".
- The closest existing precedent is `MessageDeletionEntity`
  (`message_deletions` table, composite PK `MessageId+UserId`, per-user
  per-message hide from M2-T5) — per-*conversation* hide does not exist.
- `IConversationRepository` has no hide/delete-per-user method;
  `ServerServiceConfig` registers no conversation-delete handler.

**Proposed smallest migration (NOT implemented — awaiting approval):**

1. New table `conversation_hides`:
   ```sql
   CREATE TABLE "conversation_hides" (
       "conversation_id" BIGINT NOT NULL REFERENCES "conversations"("id") ON DELETE CASCADE,
       "user_id"         BIGINT NOT NULL REFERENCES "users"("id") ON DELETE CASCADE,
       "hidden_at"       TIMESTAMPTZ NOT NULL DEFAULT NOW(),
       PRIMARY KEY ("conversation_id", "user_id")
   );
   ```
2. New protocol message `conversation.hide` + handler: validates the requester
   is a participant, inserts (or ignores) the hide row.
3. `ListPrivateConversationsAsync` (and the conversations.list handler) filters
   out hidden rows for the requesting user.
4. **New-message-after-delete behavior (proposed):** when the other participant
   sends a new message, the conversation reappears for the hider (the hide row
   is kept; the list query only hides conversations whose latest message is
   older than `hidden_at`). This preserves the other participant's history and
   matches common messenger behavior. Alternative (hide forever until unhidden)
   requires an unhide path — flagged as a policy decision for approval.

Per the task spec ("if policy decision needed, report blocker and continue
other work"), this was reported and the remaining features were implemented.

## 7. Feature 4 — Media preview (COMPLETE, with verification caveat)

### 7.1 Allowlist extension (server + both clients)

- `src/Chat.Server.Core/Files/AttachmentTypePolicy.cs`: added `.mp4`, `.mp3`,
  `.wav` to `AllowedExtensions` and canonical content types
  (`video/mp4`, `audio/mpeg`, `audio/wav`). The 100 MiB cap
  (`MaxAttachmentBytes`) is unchanged and still enforced by the upload-token
  handler.
- `PrivateChatWindow.xaml.cs` and `GroupChatWindow.xaml.cs`: `AllowedExtensions`
  and `AttachmentDialogFilter` extended with `*.mp4;*.mp3;*.wav`.
- Commits: `c3fd6f0`, `db0218b`, `5fec63f`.

### 7.2 Inline preview rendering

- New `AttachmentPreviewCard` UserControl (`AttachmentPreviewCard.xaml/.cs`):
  - Kind detection by extension: image (`.jpg/.jpeg/.png/.webp`) → thumbnail;
    `.mp4` → video; `.mp3/.wav` → audio; everything else → plain file card.
  - **Images:** decoded via `BitmapDecoder` + `BitmapImage` with
    `DecodePixelWidth` bounded to 320 px (no full-size allocation), frozen
    bitmap, rendered inline.
  - **Video/audio:** `MediaElement` with `LoadedBehavior="Manual"`
    (**no autoplay**), Play/Pause button, `MediaEnded` resets position,
    `MediaFailed` degrades gracefully to a "download instead" hint
    (codec-missing fallback).
  - MediaElement requires a seekable stream, so video/audio previews download
    the authorized content to a **temp file**
    (`%TEMP%\ChatAppPreview\{messageId}_{guid}{ext}`) via the same authorized
    token flow as double-click download
    (`RequestAttachmentDownloadTokenAsync` → `DownloadAttachmentStreamAsync`).
    Temp files are deleted on card unload (`CleanupTempFile`); the temp path is
    built from message id + random GUID, never from user-supplied names.
  - File cards show icon + name + "double-click to download" hint; the existing
    double-click download (SaveFileDialog) is unchanged.
  - A `_previewLoaded` guard prevents duplicate downloads when list
    virtualization reloads the card; all work is async (no UI-thread blocking);
    streams are disposed via `await using`.
- `PrivateLine` / `GroupLine` records gained `AttachmentCard` property;
  history and live-message paths create cards for ATTACHMENT messages;
  `MessagesList` switched from `DisplayMemberPath="Text"` to an `ItemTemplate`
  (text line + `ContentControl` hosting the card) in both windows.
- Commits: `3e36dee`, `0631d65`, `6a7103c`, `f68083a`, `1ec6968`, `f386d4f`.

**Caveat:** WPF rendering (thumbnails, MediaElement playback) cannot be
verified by unit/integration tests — manual GUI verification is required
(see §13).

## 8. Feature 6 — Per-row invite buttons (COMPLETE)

- `GroupCreationWindow` search results now render a **"Mời vào"** button per
  row (DataTemplate, `Tag="{Binding}"` pattern from `SearchWindow`).
- `InviteRowButton_Click` guards `sender is Button && Tag is InviteSearchRow`,
  invites `row.Username` directly via
  `InviteToGroupAsync(CreatedConversationId.Value, row.Username)` — no
  selection + shared-button round trip.
- Only the clicked row's button is disabled while pending; other rows stay
  usable; feedback via `StatusText` + `InvitationErrorToVietnamese`.
- The shared bottom `InviteButton` and `InviteUsernameBox_KeyDown`
  (Enter-submit) were removed; the search box + "Tìm" button and
  selection-fills-box behavior are kept. `InvitePanel` stays collapsed until a
  group is created.
- Commits: `2daf9ab` (XAML), `8025033` (code-behind).

## 9. Changed files

| File | Change |
|------|--------|
| `src/Chat.Client.Wpf/PrivateChatWindow.xaml` | Block button in header; ItemTemplate with preview card |
| `src/Chat.Client.Wpf/PrivateChatWindow.xaml.cs` | Block handler + error map; media allowlist; preview wiring + temp download |
| `src/Chat.Client.Wpf/GroupChatWindow.xaml` | ItemTemplate with preview card |
| `src/Chat.Client.Wpf/GroupChatWindow.xaml.cs` | Media allowlist; preview wiring + temp download |
| `src/Chat.Client.Wpf/GroupCreationWindow.xaml` | Per-row "Mời vào" button; shared InviteButton removed |
| `src/Chat.Client.Wpf/GroupCreationWindow.xaml.cs` | `InviteRowButton_Click`; shared invite handler/Enter-submit removed |
| `src/Chat.Client.Wpf/AttachmentPreviewCard.xaml` | NEW — preview card control |
| `src/Chat.Client.Wpf/AttachmentPreviewCard.xaml.cs` | NEW — preview logic (image decode, MediaElement, temp cleanup) |
| `src/Chat.Server.Core/Files/AttachmentTypePolicy.cs` | `.mp4/.mp3/.wav` allowlist + content types |

(F1/F2/F3 files from earlier commits are listed in §3–§5.)

## 10. Commits (this round, in order)

| Commit | File(s) | Message |
|--------|---------|---------|
| `bace647` | registration code-behind | Return to login after registration without auto-login |
| `b73cc7e` | ChatWindow.xaml | Remove global chat area from main window |
| `b2f781d` | ChatWindow.xaml.cs | Make online user click open private chat |
| `701ce67` | ChatWindow.xaml | Update online users tooltip for private chat |
| `28c6217` | PrivateChatWindow.xaml | Add block user button to private chat header |
| `ffc9ef5` | PrivateChatWindow.xaml.cs | Add block user handler to private chat window |
| `2daf9ab` | GroupCreationWindow.xaml | Add per-row invite buttons to group creation search results |
| `8025033` | GroupCreationWindow.xaml.cs | Wire per-row invite handler in group creation window |
| `c3fd6f0` | AttachmentTypePolicy.cs | Allow mp4 mp3 wav attachments in type policy |
| `db0218b` | PrivateChatWindow.xaml.cs | Allow media attachments in private chat |
| `5fec63f` | GroupChatWindow.xaml.cs | Allow media attachments in group chat |
| `3e36dee` | AttachmentPreviewCard.xaml | Add attachment preview card control |
| `0631d65` | AttachmentPreviewCard.xaml.cs | Add attachment preview card logic |
| `6a7103c` | PrivateChatWindow.xaml | Render attachment previews in private chat list |
| `f68083a` | PrivateChatWindow.xaml.cs | Wire attachment preview in private chat window |
| `1ec6968` | GroupChatWindow.xaml | Render attachment previews in group chat list |
| `f386d4f` | GroupChatWindow.xaml.cs | Wire attachment preview in group chat window |

Every commit contains exactly one changed file (verified with
`git diff --cached --stat` before each commit). No push, no amend, no rebase.

## 11. Build evidence

Command (per iteration, after `Stop-Process -Name Chat.Server,Chat.Client.Wpf`):

```
dotnet build src/Chat.Client.Wpf/Chat.Client.Wpf.csproj -p:EnableWindowsTargeting=true --nologo -v q
dotnet build src/Chat.Server.Core/Chat.Server.Core.csproj --nologo -v q
```

Result: **EXIT=0** for both. Only pre-existing warnings (CS8603 in
`TlsChatConnection.cs`, CS0105/CS8600/CS8602 in server handlers, NU1900
nuget index offline). No new warnings introduced.

## 12. Test evidence

| Suite | Command | Result |
|-------|---------|--------|
| Protocol | `dotnet test Tests/UnitTests/Chat.Protocol.Tests/Chat.Protocol.Test.csproj --nologo -v q` | **EXIT=0** (49/49) |
| Client | `dotnet test Tests/UnitTests/Chat.Client.Tests/Chat.Client.Tests.csproj --nologo -v q` | **EXIT=0** (103/103) |
| Server integration | `$env:CHATAPP_TEST_DB='Host=localhost;Port=5432;Database=securechat_test;Username=postgres;Password=nhom9@123_abc'; dotnet test Tests/IntegrationTests/Chat.Server.Tests/Chat.Server.Tests.csproj --nologo -v q` | **EXIT=0** (895/895) |

No unit test requires a running database except the integration suite, which
uses the dedicated `securechat_test` database via env var (production
config untouched).

## 13. Manual smoke results (user self-testing)

**NOT PERFORMED by the agent** — per workflow, manual GUI testing is done by
the user. Suggested checks:

- S1: Register → returns to login, no auto-login.
- S2: No global chat area in main window.
- S3: Double-click online user → private chat opens.
- S4: "Chặn người dùng" in private chat → confirm → success message; blocked
  user cannot message.
- S5: Send .mp4/.mp3/.wav attachment (private + group) → accepted.
- S6: Image attachment shows thumbnail; video/audio show player (no autoplay);
  play/pause works; missing-codec file degrades gracefully.
- S7: Double-click attachment still downloads via SaveFileDialog.
- S8: Group creation → search → per-row "Mời vào" invites the right user;
  duplicate invite shows Vietnamese error; other rows stay enabled.

## 14. Remaining risks

1. **Delete conversation (F3b) not implemented** — needs approval of the
   `conversation_hides` migration + reappear-on-new-message policy (§6.2).
2. **Media rendering unverified in automated tests** — WPF visuals need manual
   verification; codec availability on the test machine affects video/audio.
3. **Preview downloads** add a second download of the same file when the user
   both previews and double-click-downloads; acceptable for P0 UX, could be
   cached later.
4. **Temp files** are deleted on unload; if the app crashes, orphans remain in
   `%TEMP%\ChatAppPreview` until OS cleanup.
5. Pre-existing warnings (CS8603 etc.) were not addressed — out of scope.

## 15. Git discipline statement

- Branch: `debug` only. No milestone/final branches touched.
- One file per commit; explicit `git add <path>`; `git diff --cached --stat`
  verified = 1 file before every commit.
- No `git add .` / `-A` / `commit -am`; no push; no amend/rebase/history
  rewrite.
- Untracked `build_log.txt` and `server-storage/` left unstaged (not committed).
