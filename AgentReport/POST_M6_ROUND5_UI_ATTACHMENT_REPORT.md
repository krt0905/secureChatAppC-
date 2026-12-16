# POST-M6 Round 5 — UI Fixes + Attachment Composer Report

- **Branch:** `debug` (no merge into any milestone/final branch; nothing pushed)
- **Starting HEAD:** `de06097` (Round 4 approved state)
- **Final HEAD:** `c4b6fdc`
- **Scope:** Five issues found during manual testing of Round 4:
  1. Friends list must show ALL accepted friends (online + offline) and refresh after add/remove.
  2. Group creation redesign — single "Tạo nhóm" window, create-on-click, atomic server-side creation.
  3. Attachment composer staging — select → pending chip → Send → real upload → committed message.
  4. Right sidebar lighter theme-aware background + download buttons for files and images.
  5. Block User + Delete Conversation moved from the header into the sidebar "TÙY CHỌN CUỘC TRÒ CHUYỆN" section.

---

## 1. Starting point

Round 4 was completed and approved at commit `de06097`. All Round 5 work below was done incrementally on `debug`, one file per commit, with builds/tests run before the final commits.

## 2. Issue 1 — Friends list completeness + refresh — **COMPLETE**

**Root cause:** the friends list itself was already complete (`friends.list` returns all ACTIVE friendships, no online filter, no `Take()` limit, caller excluded server-side). The real defect was that the sidebar never refreshed after the user added/removed a friend in a dialog window — there is no `friends.event` push in P0, so the list stayed stale until restart.

**Fix:**
- `src/Chat.Client.Wpf/ChatWindow.xaml.cs` — after `SearchUsersButton_Click`, `FriendRequestsButton_Click`, `FriendListButton_Click` and `BlockedListButton_Click` close their dialogs, `_ = RefreshSidebarAsync();` re-fetches `friends.list` and repopulates the friends/requests/blocked lists.
- `src/Chat.Client.Wpf/ChatWindow.xaml` — `FriendsList` and `GroupsList` got `MaxHeight="220"` + `ScrollViewer.VerticalScrollBarVisibility="Auto"` so long lists scroll inside the sidebar instead of stretching the window.

## 3. Issue 2 — Group creation workflow — **COMPLETE**

**Client (`src/Chat.Client.Wpf/GroupCreationWindow.xaml` + `.xaml.cs`):** the old multi-step invite/approve wizard was replaced by ONE form:
- "Tên nhóm" (`GroupNameBox`, MaxLength 100), "Thêm thành viên" search box + "Tìm" button, per-result "Thêm" row buttons, "Thành viên đã chọn" list with "✕" remove buttons, status text, and a single "Tạo nhóm" button.
- The group is created ONLY when "Tạo nhóm" is clicked (`CreateGroupButton_Click` → `CreateGroupWithMembersAsync`). Cancel/Hủy/✕ never creates anything. Self-add and duplicates are rejected client-side; the button is disabled while the request is in flight; all error codes map to Vietnamese.

**Transport (`src/Chat.Client.Core/IChatTransport.cs`, `TlsChatConnection.cs`):** new `CreateGroupWithMembersAsync(name, memberUsernames)` sends `GroupsCreateRequest(name, members)` over the pinned TLS connection.

**Server (`src/Chat.Server/Handlers/GroupsCreateHandler.cs`):** validates members (empty / self / duplicates / count+1 > `GroupRules.MaxMembers` → `invalid_members`; unknown username → `member_not_found`), then calls the repository. On success with members it publishes ONE `MemberAdded` group event (fire-safe, try/catch). Legacy invitation endpoints remain registered (no breaking protocol change).

## 4. Issue 2 — Atomic server-side creation — **COMPLETE**

- `src/Chat.Server.Core/IGroupRepository.cs` — new contract `CreateGroupWithMembersAsync(creatorAccountId, name, memberAccountIds)`.
- `src/Chat.Server.Infrastructure/EfGroupRepository.cs` — `CreateGroupWithMembersAsync` performs name re-normalization, member-count check (`members + 1 > MaxMembers` → failed), then in ONE EF transaction: insert conversation, insert creator as ADMIN (`HistoryAccessFrom = null`), insert each selected member as MEMBER (`HistoryAccessFrom = now`), single `SaveChanges` + commit. FK violation → `CreatorNotFound`; any other failure → rollback + `Failed`. No invitation/approval rows are created.

## 5. Issue 3 — Attachment composer staging — **COMPLETE**

**Root cause of the old behavior:** `AttachButton_Click` ran dialog → token → upload in one call, so the file was uploaded immediately on selection, and the "Đã gửi tệp đính kèm" text was status-bar only — the sender never saw the attachment because the server skips pushing uploads back to the sender (a false "the ACK already updated their UI" assumption) and the client never reloaded history.

**Fix (`src/Chat.Client.Wpf/ConversationView.xaml` + `.xaml.cs`):**
- Selecting a file now only STAGES it: `_pendingAttachment` (path, name, size) is validated (extension whitelist, size limit) and shown as a removable pending chip (`RemovePendingAttachmentButton`) above the composer. Nothing is uploaded on selection.
- `SendMessageAsync` starts with `if (_sending) return;` and, when an attachment is staged, delegates to `SendPendingAttachmentAsync()` — the upload happens ONLY on Send.
- `SendPendingAttachmentAsync` re-validates the file (exists, size), disables duplicate sends (`_sending`), shows "Đang gửi: <file>", requests a token, streams the upload over TLS, and on `stored == true` (committed) clears the chip, resets `_pendingOperationId`, shows success and calls `LoadHistoryAsync(older: false)` so the sender's own list now shows the committed attachment message.
- On failure the chip and `_pendingOperationId` are kept so the user can retry with the same operation id (idempotency preserved); `Configure` clears the staged attachment when switching conversations.

## 6. Issue 3 — Progress and error handling — **COMPLETE**

- Progress: status line shows "Đang gửi: <filename>" while uploading (indeterminate — no byte-level progress bar in P0; see risks).
- Errors: every failure path (token denied, stream error, server rejection, file deleted/changed between staging and send) maps to a Vietnamese status message and keeps the staged chip for retry. Duplicate concurrent sends are blocked by `_sending`.

## 7. Issue 4 — Sidebar appearance — **COMPLETE**

`src/Chat.Client.Wpf/ConversationSidebar.xaml` — the sidebar now uses the `ListBackgroundBrush` family (the same background family as the conversation workspace) instead of the heavy `PanelBackgroundBrush`, so it is lighter and theme-aware in both Dark and Light themes.

## 8. Issue 4 — File and image downloads — **COMPLETE**

- `src/Chat.Client.Wpf/ConversationSidebar.xaml` — file rows are a 3-column grid (icon, name+size, download icon right-aligned, `SidebarFileDownloadButton`); image rows show a thumbnail with a small semi-transparent download overlay in the TOP-RIGHT corner (`SidebarImageDownloadButton`, tooltip "Tải xuống").
- `src/Chat.Client.Wpf/ConversationSidebar.xaml.cs` — rows carry the attachment `MessageId`; both download buttons call the host's authorized save flow.
- `src/Chat.Client.Wpf/ConversationView.xaml.cs` — `DownloadAttachmentToDiskAsync(messageId, suggestedName)`: token → `SaveFileDialog` (pre-filled with the original file name) → authorized TLS stream → disk, with Vietnamese success/error messages. Server storage paths are never exposed; authorization is never bypassed.

## 9. Issue 5 — Block/Delete relocation — **COMPLETE**

- `src/Chat.Client.Wpf/ConversationView.xaml` — the header now holds only Title + View Members + Leave Group (3 columns). The Block and Delete buttons were REMOVED from the header.
- `src/Chat.Client.Wpf/ConversationSidebar.xaml` — new "TÙY CHỌN CUỘC TRÒ CHUYỆN" section at the bottom with "Chặn người dùng" (`SidebarBlockButton`) and "Xóa cuộc trò chuyện" (`SidebarDeleteButton`), collapsed by default.
- `src/Chat.Client.Wpf/ConversationSidebar.xaml.cs` — `ShowConversationOptions(bool isPrivate)` shows the section for PRIVATE conversations only (a GROUP never shows Block — the whole section is hidden), `SetOptionsEnabled(bool)` prevents double submits, `Clear()` hides the section, and `BlockRequested`/`DeleteRequested` events let the sidebar stay action-free.
- `src/Chat.Client.Wpf/ConversationView.xaml.cs` — `Configure` calls `_sidebar.ShowConversationOptions(isPrivate)`; the events relay to the EXISTING `BlockButton_Click` / `DeleteConversationButton_Click` flows, so the confirmation dialogs ("Bạn có chắc muốn chặn…", "Bạn có chắc chắn muốn xóa cuộc trò chuyện này?") and server calls are unchanged.

## 10. Files changed (Round 5 session)

| File | Change |
|---|---|
| `src/Chat.Client.Wpf/ChatWindow.xaml.cs` | Refresh sidebar after friend dialogs |
| `src/Chat.Client.Wpf/ChatWindow.xaml` | Bounded scrolling for friends/groups lists |
| `src/Chat.Protocol/Contracts.cs` | `GroupsCreateRequest` optional Members; `member_not_found`/`invalid_members` statuses |
| `src/Chat.Server.Core/IGroupRepository.cs` | `CreateGroupWithMembersAsync` contract |
| `src/Chat.Server.Infrastructure/EfGroupRepository.cs` | Atomic create-with-members |
| `src/Chat.Server/Handlers/GroupsCreateHandler.cs` | Member validation + event publish |
| `src/Chat.Client.Core/IChatTransport.cs` | Transport method |
| `src/Chat.Client.Infrastructure/TlsChatConnection.cs` | TLS transport implementation |
| `Tests/UnitTests/Chat.Client.Tests/FakeChatTransport.cs` | Fake transport stub |
| `Tests/IntegrationTests/Chat.Server.Tests/FakeAuthGroupRepository.cs` | Stub update |
| `Tests/IntegrationTests/Chat.Server.Tests/FakeEventGroupRepository.cs` | Stub update |
| `Tests/IntegrationTests/Chat.Server.Tests/FakeGroupMessagingGroupRepository.cs` | Stub update |
| `Tests/IntegrationTests/Chat.Server.Tests/FakeGroupRepository.cs` | Stub update |
| `Tests/IntegrationTests/Chat.Server.Tests/Round3UiHandlerTests.cs` | Stub update |
| `src/Chat.Client.Wpf/GroupCreationWindow.xaml` | Single-form group creation UI |
| `src/Chat.Client.Wpf/GroupCreationWindow.xaml.cs` | Create-on-click logic |
| `src/Chat.Client.Wpf/ConversationView.xaml` | Pending chip + header cleanup |
| `src/Chat.Client.Wpf/ConversationView.xaml.cs` | Staging/send logic + downloads + sidebar wiring |
| `src/Chat.Client.Wpf/ConversationSidebar.xaml` | Lighter theme + download buttons + options section |
| `src/Chat.Client.Wpf/ConversationSidebar.xaml.cs` | Download handlers + options API/events |
| `Tests/IntegrationTests/Chat.Server.Tests/GroupsCreateHandlerTests.cs` | Register `GroupEventPublisher` in test DI |

## 11. Commits (this session, in order — one file per commit)

| Hash | File | Message |
|---|---|---|
| `818ccf1` | `src/Chat.Client.Wpf/ChatWindow.xaml.cs` | Refresh sidebar after friend windows |
| `922fe45` | `src/Chat.Client.Wpf/ChatWindow.xaml` | Bound friends/groups list height |
| `3cbc0c9` | `src/Chat.Protocol/Contracts.cs` | Add members to groups.create contract |
| `cb1c1b0` | `src/Chat.Server.Core/IGroupRepository.cs` | Add create-with-members contract |
| `46164f2` | `src/Chat.Server.Infrastructure/EfGroupRepository.cs` | Atomic group creation |
| `8f5332e` | `src/Chat.Server/Handlers/GroupsCreateHandler.cs` | Validate members, publish event |
| `4b969c0` | `src/Chat.Client.Core/IChatTransport.cs` | Add transport method |
| `9aeda50` | `src/Chat.Client.Infrastructure/TlsChatConnection.cs` | Implement TLS transport method |
| `85fd562` | `Tests/IntegrationTests/Chat.Server.Tests/FakeAuthGroupRepository.cs` | Stub new member |
| `ad62f16` | `Tests/IntegrationTests/Chat.Server.Tests/FakeEventGroupRepository.cs` | Stub new member |
| `e53460d` | `Tests/IntegrationTests/Chat.Server.Tests/FakeGroupMessagingGroupRepository.cs` | Stub new member |
| `0ddbe0a` | `Tests/IntegrationTests/Chat.Server.Tests/FakeGroupRepository.cs` | Stub new member |
| `06634f1` | `Tests/IntegrationTests/Chat.Server.Tests/Round3UiHandlerTests.cs` | Stub new member |
| `0aeec0b` | `Tests/UnitTests/Chat.Client.Tests/FakeChatTransport.cs` | Stub new member |
| `f448150` | `src/Chat.Client.Wpf/GroupCreationWindow.xaml` | Single-form group creation UI |
| `29ca5ba` | `src/Chat.Client.Wpf/GroupCreationWindow.xaml.cs` | Create-on-click wiring |
| `f676b35` | `src/Chat.Client.Wpf/ConversationView.xaml` | Pending attachment chip |
| `7a31579` | `src/Chat.Client.Wpf/ConversationView.xaml.cs` | Staging + send-on-Send logic |
| `e5788fa` | `src/Chat.Client.Wpf/ConversationSidebar.xaml` | Lighter background + download buttons |
| `28960ce` | `src/Chat.Client.Wpf/ConversationSidebar.xaml.cs` | Download handlers with message ids |
| `5593e23` | `src/Chat.Client.Wpf/ConversationView.xaml.cs` | Authorized save flow |
| `5854afe` | `src/Chat.Client.Wpf/ConversationView.xaml` | Move block/delete out of header |
| `c5db10d` | `src/Chat.Client.Wpf/ConversationView.xaml.cs` | Relay sidebar options to existing flows |
| `f9153c6` | `src/Chat.Client.Wpf/ConversationSidebar.xaml` | Add options section |
| `fd56fd1` | `src/Chat.Client.Wpf/ConversationSidebar.xaml.cs` | Options visibility + events |
| `c4b6fdc` | `Tests/IntegrationTests/Chat.Server.Tests/GroupsCreateHandlerTests.cs` | Register event publisher in test DI |

Untracked and never committed: `build_log.txt`, `server-storage/` (build artifacts / runtime storage).

## 12. Targeted tests

- `dotnet test …Chat.Server.Tests.csproj --filter "FullyQualifiedName~GroupsCreateHandlerTests"` → **20/20 passed** (after registering `GroupEventPublisher` + `SessionManager` + `GroupDeliveryCoordinator` in the test DI container — the handler now requires the publisher).
- `dotnet test …Chat.Server.Tests.csproj --filter "FullyQualifiedName~Round4GroupUiHandlerTests|FullyQualifiedName~GroupEventPublisherTests"` → **27/27 passed**.

## 13. Full regression (run once, after all commits)

| Suite | Command | Result |
|---|---|---|
| Protocol | `dotnet test Tests/UnitTests/Chat.Protocol.Tests/Chat.Protocol.Test.csproj` | **49/49 passed** |
| Client | `dotnet test Tests/UnitTests/Chat.Client.Tests/Chat.Client.Tests.csproj` | **103/103 passed** |
| Server integration | `$env:CHATAPP_TEST_DB='Host=localhost;Port=5432;Database=securechat_test;…'; dotnet test Tests/IntegrationTests/Chat.Server.Tests/Chat.Server.Tests.csproj` | **943/943 passed** |
| WPF build | `dotnet build src/Chat.Client.Wpf/Chat.Client.Wpf.csproj -p:EnableWindowsTargeting=true` | **0 errors** (pre-existing CS8603 warnings only) |

No production database, connection string or schema was modified; no DB reset was performed.

## 14. Manual GUI verification checklist (NOT claimed passed — for the user to run)

1. Start server + client, log in as user A.
2. Add a friend via search → close the search window → friends list updates without restart.
3. Remove a friend from the friends list window → close → list updates.
4. Friends list shows BOTH online and offline accepted friends.
5. With many friends, the list scrolls inside its bounded area.
6. Click "Tạo nhóm" → single window opens with name + member search + selected members + Create.
7. Search a username → result appears with "Thêm" button.
8. Click "Thêm" → user moves to "Thành viên đã chọn".
9. Try adding yourself → rejected.
10. Try adding the same user twice → rejected.
11. Remove a selected member with "✕" → removed.
12. Click "Tạo nhóm" with an empty name → Vietnamese validation error, nothing created.
13. Click "Tạo nhóm" with a valid name + members → group appears in the groups list; selected members see it immediately (MemberAdded push).
14. Cancel/Hủy the window → no group is created.
15. Open a private chat → click the attach (📎) button → pick a file → a pending chip appears; NO upload happens yet (verify server storage unchanged).
16. Remove the chip with "✕" → chip disappears, nothing uploaded.
17. Click Send with the chip staged → status shows "Đang gửi: <file>" → after completion the chip clears and the attachment message appears in the sender's own history.
18. Send an image attachment → the sender sees the image message after Send.
19. Kill the connection mid-upload (or send while disconnected) → Vietnamese error, chip retained, retry works.
20. Open the right sidebar (Chi tiết cuộc trò chuyện) → background is lighter and matches the workspace in Dark AND Light themes.
21. In a conversation with files → each file row shows a right-aligned download icon; clicking it opens SaveFileDialog pre-filled with the file name; saving produces a correct file.
22. In a conversation with images → each thumbnail has a top-right download overlay with "Tải xuống" tooltip; saving works.
23. In a PRIVATE conversation → the sidebar shows "TÙY CHỌN CUỘC TRÒ CHUYỆN" with "Chặn người dùng" and "Xóa cuộc trò chuyện"; the header no longer has block/delete icons.
24. Click "Chặn người dùng" → confirmation dialog → confirm → block succeeds; both users can no longer message each other.
25. Click "Xóa cuộc trò chuyện" → confirmation dialog → confirm → conversation disappears from the list.
26. Open a GROUP conversation → the sidebar shows NO "TÙY CHỌN CUỘC TRÒ CHUYỆN" section (no Block for groups); header still shows View Members + Leave Group.

## 15. Remaining risks

- **Upload progress is indeterminate** ("Đang gửi: …" text only) — no byte-level progress bar or cancel button in P0.
- **Idempotency limitation:** `_pendingOperationId` is preserved across retries of the same staged attachment, but a full app restart mid-upload loses it; a retried upload after restart could theoretically duplicate the attachment if the server accepted the first attempt without the client seeing the ACK.
- **No push refresh for group creation on the creator's other sessions** — the creator's groups list refreshes on window interaction, not via event (P0 has no groups.list push).
- **Sidebar options section is hidden entirely for groups** — group deletion currently has no per-user UI entry point (matches P0 scope; group leave/delete flows remain in the management window).
- **Manual GUI verification (item 14) has NOT been executed by the agent** — all 26 steps require human interaction with the running WPF app.

## 16. Compliance notes

- All work on `debug`; no merge into any milestone branch; nothing pushed; no amend/rebase/history rewrite.
- One file per commit; explicit `git add <path>`; `git diff --cached --stat` verified = 1 file before every commit.
- No secrets, certificates, `bin/`, `obj/` or build artifacts committed.
- Rounds 1–4 behavior preserved (legacy invitation endpoints still registered; `MaxMembers=50`, `MaxActiveAdmins=3`, `MinActiveAdmins=1` untouched).
