# POST-M6 MAINWINDOW GROUP RULES REPORT (ROUND 3)

**Branch:** `debug` · **Initial HEAD:** `f500f95` · **Final HEAD:** `cf86b37`
**Date:** 2026-12-16
**Scope:** Round 3 GROUP rule correction — no minimum-member constraint; PRIVATE/GROUP isolation verification with targeted tests G01–G14.

---

## 1. Existing group creation workflow

The existing workflow was **preserved unchanged** — no production code was modified in this round.

- `GroupsCreateHandler` (`src/Chat.Server/Handlers/`) accepts `groups.create` from an authenticated user and calls `IGroupRepository.CreateGroupAsync(creatorAccountId, name)`.
- `EfGroupRepository.CreateGroupAsync` (`src/Chat.Server.Infrastructure/EfGroupRepository.cs:71-137`) inserts the GROUP conversation row **and** the creator's active ADMIN membership row in ONE transaction. A failed creation leaves no orphan conversation or membership.
- The creator is the only member at creation (M5-T1 rule 10) and holds the `ADMIN` role (`left_at = NULL`, `history_access_from = NULL` → full history).
- Invitation workflow (`groups.invite` → `INVITED` → admin approval `WAITING_APPROVAL` → `APPROVED`) and join requests are untouched; all `PENDING`-family states belong to the invitation workflow, **not** to any member-count-driven conversation state.
- Role-based authorization (`GetActiveMemberRoleAsync`), last-admin protection (`GroupRules.MinActiveAdmins = 1`), upper caps (`MaxMembers = 50`, `MaxActiveAdmins = 3`) are all unchanged.

## 2. GROUP identity and membership semantics

- A GROUP conversation is a distinct row in `conversations` with `type = 'GROUP'` and `NULL` canonical pair columns (`CK_conversations_canonical_pair`). A PRIVATE conversation is a separate row with `type = 'PRIVATE'` and the canonical `(user_low_id, user_high_id)` pair. **The two are never the same entity and never convert into each other.**
- Membership lives in `conversation_members` (`role ∈ {ADMIN, MEMBER}`, `joined_at`, `left_at`, `history_access_from`). "ACTIVE member" means `left_at IS NULL`; `UX_conversation_members_active` guarantees at most one ACTIVE membership per (conversation, user).
- **No minimum-member constraint exists anywhere.** A full audit of `src/` (grep for minimum/MinMembers/memberCount/activation/convert/PENDING/threshold patterns) found only:
  - `MinActiveAdmins = 1` — last-ACTIVE-ADMIN protection (O1/O2), not a usability constraint;
  - `MaxMembers = 50`, `MaxActiveAdmins = 3` — upper caps;
  - unrelated thresholds (file-orphan age, login rate limit, log level).
- Consequently: a group with **one** ACTIVE member (creator-only) is valid and usable, a group with **two** ACTIVE members is valid and usable, and reducing membership from 3 to 2 (or to 1) never disables the group, never converts it, and never puts it into a PENDING state. `GroupSendMessageHandler` gates only on authentication, live GROUP type, and ACTIVE membership — never on member count.
- When a group loses members: the group row, its history, and its identity are preserved; remaining ACTIVE members keep sending; former members (`left_at != NULL`) lose sends, pushes, history access, and attachment authorization, and a rejoin starts a NEW membership interval whose `history_access_from` never combines with previous intervals (M5-T3-D02).

## 3. PRIVATE/GROUP message isolation

Verified airtight at every layer; **no code changes were required**:

1. **Canonical ConversationId per message** — every message row carries `conversation_id` (FK + index `(conversation_id, id)`); `MessageEntity.ConversationId` is set on every insert path (`SavePrivateTextAsync`, `SaveGroupMessageAsync`, `SaveAttachmentMessageAsync`). Global-chat legacy rows (`conversation_id IS NULL`) are a separate, deprecated path.
2. **ConversationType preserved and enforced** — both S4 send paths take a `FOR SHARE` lock on the conversation row **with the type in the WHERE clause** (`type = 'PRIVATE'` in `SavePrivateTextAsync`, `type = 'GROUP'` in `SaveGroupMessageAsync`, both `deleted_at IS NULL`). A PRIVATE id passed to the group path returns `GroupNotFound`; a GROUP id passed to the private path returns `ConversationNotFound` (proven by tests G06b/G07b).
3. **History queries are strictly conversation-scoped** — `GetPrivateHistoryAsync` and `GetGroupHistoryAsync` both filter `WHERE conversation_id = @id AND deleted_at IS NULL` (group adds the `history_access_from` boundary in SQL). Since PRIVATE and GROUP messages live under different conversation ids, cross-contamination is impossible; the handlers additionally pre-check type (`FindPrivateByIdAsync` returns null for GROUP; `FindGroupByIdAsync` returns null for PRIVATE).
4. **No participant-count-based typing** — `ConversationType` comes exclusively from the `conversations.type` column; no code path derives type from member count.
5. **No conversion at 2 members, no history merging** — no such logic exists (see §2); the same user pair's PRIVATE and GROUP conversations are independent rows with independent message sets (proven by G06/G07).
6. **Message IDs and ordering preserved** — keyset pagination on `(conversation_id, id)`; removal/rejoin never deletes or reorders rows (G05, G14).
7. **Attachment conversation scope** — `FindAttachmentMessageScopeAsync` resolves the message's own conversation id, `Conversation.Type`, canonical pair ids, message timestamp and storage name server-side; `AttachmentAuthorizationService` authorizes PRIVATE downloads by participation + block check and GROUP downloads by ACTIVE membership + `history_access_from` boundary against the message timestamp (G11).
8. **Unread counts per conversation** — `GetUnreadCountAsync` computes per (conversation, caller) from the caller's ACTIVE membership row (`last_read_message_id`, `history_access_from`); `MarkConversationReadAsync` advances one conversation's cursor monotonically under `FOR SHARE` + ACTIVE-membership check (G12).
9. **Authorization boundaries preserved** — caller identity always resolves from the authenticated session, never client input; former members and non-members receive generic error codes with no enumeration.

## 4. History and live-push routing

**History:**
- `PrivateHistoryHandler` (`private.history_get`): authenticated caller → `IsParticipantAsync(conversationId, caller)` → `GetPrivateHistoryAsync(conversationId, beforeId, limit)`.
- `GroupHistoryHandler` (`groups.history_get`): authenticated caller → `FindGroupByIdAsync` (live GROUP only) → `GetActiveMemberHistoryAccessFromAsync` + ACTIVE-membership cross-check → `GetGroupHistoryAsync(..., historyAccessFrom)` with the boundary applied in SQL.
- WPF: `PrivateChatWindow` loads via `GetPrivateHistoryAsync(_conversationId)` and `GroupChatWindow` via `GetGroupHistoryAsync(_conversationId)`; each window's `_conversationId` comes from its own construction (selected list item / typed entry dialog) and is refreshed from the send ACK. No cross-type call exists.

**Live push:**
- PRIVATE: `PrivateMessageHandler` pushes `private.received` to **only the other member's session** (`_sessions.Get(recipientUsername)`), carrying the PRIVATE `conversationId`. No broadcast.
- GROUP: `GroupSendMessageHandler` reads `GetActiveMemberUsernamesAsync` **inside the per-group delivery gate** (`GroupDeliveryCoordinator`) and pushes `groups.received` to each online ACTIVE member except the sender, carrying the GROUP `conversationId`. Former members are excluded because the member list is read with `left_at IS NULL` after any revocation commits (revocation takes `FOR UPDATE` under `WithRevocationGateAsync`).
- WPF: both chat windows subscribe to the shared `MessageReceived` event but double-filter — first by message **type** (`PrivateReceived` vs `GroupsReceived`), then by **conversationId equality** with the window's own conversation (`PrivateChatWindow.xaml.cs:83-119`, `GroupChatWindow.xaml.cs:85-121`). A private push can never append to a group window or vice versa, even when the same pair shares both a PRIVATE and a GROUP conversation (G10). The conversation list is PRIVATE-only (`ListPrivateConversationsAsync`) and group entry is a separate typed dialog, so windows are never constructed from the wrong list row.

## 5. Targeted test evidence

New file: `Tests/IntegrationTests/Chat.Server.Tests/GroupRuleIsolationTests.cs` (commit `cf86b37`) — 21 tests in two classes:

- `GroupRuleHandlerTests` (in-memory, no DB): G01, G02, G03, G04, G08, G09, G10, G13.
- `GroupRuleIsolationIntegrationTests` (real PostgreSQL `securechat_test`, skipped without `CHATAPP_TEST_DB`): G01, G02, G03, G04, G05, G06, G06b, G07, G07b, G11, G12, G14.

| Test | Requirement | Result |
|---|---|---|
| G01 (handler + integration) | Creator-only group valid & usable (1 ACTIVE member, ADMIN role, send succeeds) | PASS |
| G02 (handler + integration) | Two-member GROUP can send (ADMIN + MEMBER; push delivered) | PASS |
| G03 (handler + integration) | Three-member GROUP can send (all members; pushes to both others) | PASS |
| G04 (handler + integration) | Group reduced 3→2 remains usable (no conversion/disable; former member gets no push) | PASS |
| G05 (integration) | GROUP history preserved after removal (3 rows intact, IDs ordered, former member has no ACTIVE role) | PASS |
| G06 (integration) | PRIVATE A-B messages never appear in GROUP A-B history (and vice versa) | PASS |
| G06b (integration) | Group send to a PRIVATE conversation id → `GroupNotFound` (type enforced at write) | PASS |
| G07 (integration) | GROUP A-B messages never appear in PRIVATE A-B history | PASS |
| G07b (integration) | Private send to a GROUP conversation id → `ConversationNotFound` | PASS |
| G08 (handler) | Live PRIVATE push routes to recipient's session only, with PRIVATE conversationId; unrelated user gets nothing | PASS |
| G09 (handler) | Live GROUP push routes to online ACTIVE members only, with GROUP conversationId; non-member gets nothing | PASS |
| G10 (handler) | Same pair with PRIVATE P + GROUP G: two pushes reach the recipient, each with its own type and conversationId — no mixing | PASS |
| G11 (integration) | Attachment messages scoped to their conversation (`FindAttachmentMessageScopeAsync` returns correct id + `ConversationType` for both types; histories contain only their own attachment row) | PASS |
| G12 (integration) | Unread counts per conversation (marking PRIVATE read leaves GROUP unread at 1, then 0 after group mark-read) | PASS |
| G13 (handler) | Former member online with live session receives NO group push | PASS |
| G14 (integration) | Rejoining member follows history boundary (latest interval only; pre-rejoin message hidden for them, intact for full-boundary creator) | PASS |

**Commands and results:**

```
dotnet build Tests/IntegrationTests/Chat.Server.Tests/Chat.Server.Tests.csproj --nologo -v q
  → Build succeeded. EXIT=0 (NU1900 NuGet-index warnings only — network noise)

$env:CHATAPP_TEST_DB='Host=localhost;Port=5432;Database=securechat_test;Username=postgres;Password=nhom9@123_abc'
dotnet test Tests/IntegrationTests/Chat.Server.Tests/Chat.Server.Tests.csproj --no-build `
  --filter "FullyQualifiedName~GroupRule" --nologo
  → Passed! - Failed: 0, Passed: 21, Skipped: 0, Total: 21, Duration: 2 s — EXIT=0
```

Targeted tests only, per instruction. **Full regression remains scheduled once at the end of Round 3.**

## 6. Any previous minimum-member changes removed

**None — nothing to revert.** A full audit of `src/` (server handlers, repositories, protocol, WPF client) found no minimum-3-ACTIVE-members requirement, no GROUP activation threshold, no GROUP→PRIVATE conversion, no disabling of GROUP messaging below a member count, and no member-count-based PENDING state. No such changes were introduced in Round 2 either (Round 2 touched only registration flow, global-chat removal, online-user private chat, block, media preview, and per-row invite buttons — none of which added member-count logic). The only count-based rules in the codebase are the approved upper caps (`MaxMembers = 50`, `MaxActiveAdmins = 3`) and the last-admin protection (`MinActiveAdmins = 1`), all of which predate this round and remain correct.

## Changed files / commits

| Commit | File |
|---|---|
| `cf86b37` | `Tests/IntegrationTests/Chat.Server.Tests/GroupRuleIsolationTests.cs` (new, 1159 lines) |

No production code was modified — the audit confirmed the required behavior already holds end-to-end.

## Remaining risks

- G08–G10/G13 are handler-level tests with fakes (per the testing rules: no DB required); the real-socket push path is covered indirectly by the existing M5-T4/M4-T5 suites and manual GUI testing.
- Full regression (Protocol 49 / Client 103 / Server 895) is intentionally deferred to the end of Round 3 per instruction.
- Untracked `build_log.txt` and `server-storage/` remain uncommitted (build artifacts / runtime storage — never committed).

---

# ROUND 3 UI IMPLEMENTATION

**Status: IMPLEMENTED (all 7 phases A–G).** The previous Round 3 report covered only the GROUP-rule audit; this section documents the actual WPF UI implementation. Every feature below is marked COMPLETE / PARTIAL / BLOCKED with evidence. All work is on branch `debug`; one file per commit; nothing pushed.

## 1. Features implemented

| # | Feature | Status | Evidence |
|---|---|---|---|
| A | Unified MainWindow conversation workspace with centered low-contrast "No chat here" empty state; no separate chat windows from the hub | **COMPLETE** | `ChatWindow.xaml` content column now hosts the embedded `ConversationView` + `EmptyState` StackPanel ("Không có cuộc trò chuyện nào ở đây" / "Chọn một người bạn hoặc nhóm ở bên trái để bắt đầu nhắn tin.", `MutedTextBrush`/`PanelMutedTextBrush`). `ShowEmptyState()` / `ShowConversation(...)` switch between them. |
| B | Shared history-loading pipeline (resolve canonical ID → load → merge pending live → render → enable composer; loading indicator; error display; stale-result prevention; dedup by message ID) | **COMPLETE** | `ConversationView.xaml.cs`: `Configure()` clears state and bumps `_conversationToken`; `LoadHistoryAsync()` shows "Đang tải tin nhắn…" in `StatusText`, guards `_historyPending`, discards stale responses via the token, maps errors to Vietnamese; `MergeHistoryPage()` dedups via `_knownMessageIds`; `HandleLiveMessage()` merges pushes for the open conversation; `AdoptConversationId()` enables history after the first send resolves the id. Canonical id resolution: `ChatWindow.LoadPrivateConversationIdsAsync()` from `conversations.list`. |
| C | Message bubbles — SELF right-aligned, OTHER left-aligned, ownership by authenticated account ID not display names | **COMPLETE** | `ConversationView.xaml` DataTemplate: `DataTrigger Binding="{Binding IsOwn}"` switches `HorizontalAlignment` (Right/Left) and background (`AccentBrush` vs `PanelItemBackgroundBrush`). `IsOwn` is computed in `ConversationView` by `string.Equals(sender, _myUsername, Ordinal)` where `_myUsername` is the authenticated username passed from `ChatWindow` — never a display name. |
| D | Sidebar "TRÒ CHUYỆN" with "BẠN BÈ" (all friends, online/offline dot, click → embedded private chat, unread badges) and "NHÓM CHAT" (all ACTIVE groups, click → embedded group chat); REMOVE Conversations button, Group Chat button, Group ID dialog; MOVE My Profile + Dark Mode to top-left; PRESERVE SOCIAL + GROUP MANAGEMENT + Logout | **COMPLETE** | `ChatWindow.xaml`: sidebar center = `TRÒ CHUYỆN` header, `BẠN BÈ` (`FriendsList` with `PresenceBrush` dot + unread badge) and `NHÓM CHAT` (`GroupsList` from `groups.list` + unread badge). `ConversationsButton`, `GroupChatButton` and their handlers are REMOVED; `GroupChatEntryWindow` is no longer referenced by `ChatWindow` (the file remains but is dead code — see §11). `ProfileButton` + `ThemeToggleButton` moved to the sidebar TOP-LEFT. `MẠNG XÃ HỘI` (FriendList/FriendRequests/Blocked/Search) and `QUẢN LÝ NHÓM` (Create/Invitations/Approvals) + `LogoutButton` preserved unchanged. |
| E | Delete Conversation icon top-right of embedded header, tooltip "Xóa cuộc trò chuyện", confirm "Bạn có chắc chắn muốn xóa cuộc trò chuyện này?" with Xóa/Hủy, per-user deletion only | **COMPLETE** | `ConversationView.xaml` header: `DeleteConversationButton` (trash Path icon, `ToolTip="Xóa cuộc trò chuyện"`, AutomationId `DeleteConversationButton`). `DeleteConversationButton_Click`: `MessageBox.Show(..., "Bạn có chắc chắn muốn xóa cuộc trò chuyện này?", "Xóa cuộc trò chuyện", YesNo)` → `HideConversationAsync(conversationId)` → `ConversationHidden` event → `ChatWindow.OnConversationHidden` shows the empty state and refreshes the sidebar. Per-user only: server-side `conversations.hide` writes one `conversation_hides` row for the caller; conversation, members, history and attachments untouched; other participants unaffected. |
| F | Attachments: IMAGE inline preview preserved, VIDEO/AUDIO/OTHER as attachment cards, REMOVE inline video/audio playback and MediaElement | **COMPLETE** | `AttachmentPreviewCard.xaml`: `MediaPanel`/`MediaElement`/`PlayPauseButton`/`MediaHintText` REMOVED; only `KindIcon` + `FileNameText` + `ThumbnailImage` + `HintText` remain. `AttachmentPreviewCard.xaml.cs`: `LoadPreviewAsync` now only downloads for `PreviewKind.Image`; video/audio cards show "Tệp video/âm thanh — nhấp đúp vào tin nhắn để tải về."; all MediaElement methods deleted. Double-click download flow unchanged. |
| G | Full regression once at end | **COMPLETE** | See §9. |

## 2. WPF files changed

| File | Change |
|---|---|
| `src/Chat.Client.Wpf/ChatWindow.xaml` | Redesigned: 260px sidebar with top-left Profile+Theme, TRÒ CHUYỆN (BẠN BÈ + NHÓM CHAT lists), bottom SOCIAL + QUẢN LÝ NHÓM + Logout; content column = `WorkspaceHost` grid + `EmptyState`. Removed: ĐANG TRỰC TUYẾN list, NHẮN TIN group, "Trung tâm trò chuyện" title, `MessagesList`. |
| `src/Chat.Client.Wpf/ChatWindow.xaml.cs` | Rewritten: `FriendEntry`/`GroupEntry` row records, `RefreshSidebarAsync` (friends + groups + unread badges), `LoadPrivateConversationIdsAsync` (canonical id map), `ShowEmptyState`/`ShowConversation`, `FriendsList_Click`/`GroupsList_Click`, presence-driven `UpdateFriendPresence`, live-push routing into the embedded view, `OpenPrivateChatFromSearch` entry point. Removed: `ChatLine`, `AddLiveMessage`, `ConversationsButton_Click`, `GroupChatButton_Click`, `OnlineUsersList_MouseDoubleClick`, standalone `OpenPrivateChatAsync`. |
| `src/Chat.Client.Wpf/ConversationView.xaml` (NEW) | Shared embeddable conversation workspace: header (title + block + delete-conversation icon), status line, bubble message list, history button, group-management row, composer. |
| `src/Chat.Client.Wpf/ConversationView.xaml.cs` (NEW) | Full pipeline: `Configure`, `LoadHistoryAsync` (private+group), `MergeHistoryPage`, `HandleLiveMessage`, `HandleOwnSentMessage`, `AdoptConversationId`, `SendMessageAsync`, `DeleteConversationButton_Click`, `BlockButton_Click`, group management handlers, attachment upload/download, Vietnamese error maps. |
| `src/Chat.Client.Wpf/AttachmentPreviewCard.xaml` | Removed MediaElement player panel. |
| `src/Chat.Client.Wpf/AttachmentPreviewCard.xaml.cs` | Removed media playback logic; image-only preview download. |
| `src/Chat.Client.Wpf/SearchWindow.xaml.cs` | `PrivateChatButton_Click` now routes into the host ChatWindow's embedded workspace (`OpenPrivateChatFromSearch`) and closes the search dialog; legacy standalone window kept as fallback. |

## 3. New UserControls

- **`ConversationView`** (`ConversationView.xaml` + `.cs`) — the single shared, embeddable conversation surface for BOTH private and group chats. Instantiated in `ChatWindow`'s constructor (it requires the `IChatTransport`) and inserted into `WorkspaceHost.Children[0]`. Exposes `Configure(...)`, `HandleLiveMessage(...)`, `HandleOwnSentMessage(...)`, `AdoptConversationId(...)`, `CurrentConversationId` and the `ConversationHidden` event.

## 4. History-loading root cause fixed

Previously each window (Private/GroupChatWindow) owned its own ad-hoc history code and the hub had none. The shared pipeline in `ConversationView` now: (1) resolves the canonical conversation id from `conversations.list` before opening a private chat (no duplicate conversations); (2) shows a loading indicator and error text in one status line; (3) prevents stale results with a per-conversation token captured before the await; (4) dedups every render path (history pages, live pushes, own sends) through `_knownMessageIds`.

## 5. Bubble ownership logic

`IsOwn = string.Equals(message.SenderUsername, _myUsername, StringComparison.Ordinal)` — `_myUsername` is the authenticated account username captured at login and passed down from `ChatWindow`. Display names are never compared. Own bubbles: right-aligned, `AccentBrush` background, `AccentForegroundBrush` text. Other bubbles: left-aligned, `PanelItemBackgroundBrush`, `PrimaryTextBrush`, with a `sender · HH:mm` header.

## 6. Sidebar changes

- ADDED: `TRÒ CHUYỆN` section — `BẠN BÈ` (all friends from `friends.list`, green/gray presence dot from `presence.list`/`presence.changed`, unread badge from `unread.count`, single click → embedded private chat) and `NHÓM CHAT` (all ACTIVE groups from the new `groups.list`, `#` marker, unread badge, single click → embedded group chat).
- REMOVED: `ConversationsButton` (Cuộc trò chuyện), `GroupChatButton` (Chat nhóm), the `NHẮN TIN` group header, the `ĐANG TRỰC TUYẾN` online-users list, and all `GroupChatEntryWindow` usage from the hub.
- MOVED: `ProfileButton` + `ThemeToggleButton` to the sidebar top-left.
- PRESERVED: `MẠNG XÃ HỘI` (FriendListButton, FriendRequestsButton, BlockedListButton, SearchUsersButton), `QUẢN LÝ NHÓM` (CreateGroupButton, GroupInvitationsButton, GroupApprovalsButton), `LogoutButton` — same x:Names, AutomationIds and handlers.

## 7. Deletion (per-user hide)

New server API `conversations.hide` → `conversations.hide_result` backed by the `conversation_hides` table (migration `20261216120000_AddConversationHides`). Semantics: caller must be an ACTIVE member of a live conversation; upsert of `(conversation_id, user_id, hidden_at)`; idempotent; the conversation disappears from the caller's `conversations.list` until a NEW message arrives (reappear-on-new-message semantics are applied by the list query's hidden_at < newest-message filter); conversation row, members, history and attachments are never touched; other participants are unaffected. UI: trash icon top-right of the embedded header, tooltip "Xóa cuộc trò chuyện", confirm dialog "Bạn có chắc chắn muốn xóa cuộc trò chuyện này?" with Xóa (Yes) / Hủy (No); on success the workspace returns to the empty state and the sidebar refreshes.

## 8. Attachment presentation

IMAGE (jpg/jpeg/png/webp): inline decoded thumbnail (bounded 320px decode width) — preserved. VIDEO (mp4) / AUDIO (mp3/wav) / OTHER (pdf/txt/docx/xlsx/pptx): attachment cards (🎬/🎵/📎 icon + file name + hint), no inline playback — `MediaElement`, `PlayPauseButton` and all media code REMOVED. Upload/download token flows unchanged.

## 9. Targeted tests + full regression (all executed)

Targeted (new):

```
dotnet test Tests/IntegrationTests/Chat.Server.Tests/Chat.Server.Tests.csproj --no-build `
  --filter "FullyQualifiedName~Round3UiHandlerTests" --nologo
  → Passed! - Failed: 0, Passed: 11, Skipped: 0, Total: 11 — EXIT=0
```

`Round3UiHandlerTests` (11 tests, pure in-memory): hide — unauthenticated, unknown caller, invalid conversation id, member hides own conversation (asserts caller-resolved account id + RequestId correlation), non-member → not_found, repository failure → unavailable; groups.list — unauthenticated, unknown caller, active memberships returned (role/preview/ordering asserted), empty list, repository failure.

Full regression (once, at the end):

```
dotnet test Tests/UnitTests/Chat.Protocol.Tests/Chat.Protocol.Test.csproj
  → Passed! - Failed: 0, Passed: 49, Skipped: 0, Total: 49 — EXIT=0

dotnet test Tests/UnitTests/Chat.Client.Tests/Chat.Client.Tests.csproj
  → Passed! - Failed: 0, Passed: 103, Skipped: 0, Total: 103 — EXIT=0

$env:CHATAPP_TEST_DB='Host=localhost;Port=5432;Database=securechat_test;Username=postgres;Password=nhom9@123_abc'
dotnet test Tests/IntegrationTests/Chat.Server.Tests/Chat.Server.Tests.csproj --no-build
  → Passed! - Failed: 0, Passed: 926, Skipped: 0, Total: 926 — EXIT=0
```

(926 = the previous 915 + 11 new Round 3 handler tests; the 21 GroupRule isolation tests from the earlier Round 3 report are included in the 926.)

Builds: `Chat.Protocol` EXIT=0, `Chat.Server.Infrastructure` EXIT=0, `Chat.Server` EXIT=0, `Chat.Client.Core`/`Infrastructure` EXIT=0, `Chat.Client.Wpf` EXIT=0 (with `-p:EnableWindowsTargeting=true`), `Chat.Server.Tests` EXIT=0.

## 10. Manual GUI verification — steps for the user (NOT executed by the agent)

1. `.\run-dev.ps1` (applies the new `conversation_hides` migration to securechat_dev, starts server + 2 clients).
2. Log in two accounts (A and B) that are friends.
3. **Sidebar**: A's window shows TRÒ CHUYỆN → BẠN BÈ with A's friends and green/gray dots; NHÓM CHAT lists A's groups. Profile + theme icons are top-left.
4. **Empty state**: on open, the center shows "Không có cuộc trò chuyện nào ở đây".
5. **Private chat**: click a friend → the chat renders embedded (no new window); send a message → own bubble right-aligned; receive one → left-aligned with sender header.
6. **Group chat**: click a group → embedded group chat with the management row (Thăng ADMIN / Hạ thành MEMBER / Loại thành viên / Rời nhóm / Xóa nhóm).
7. **Unread badges**: with the chat closed, have the other side send a message → badge appears on the sidebar row; clicking clears it.
8. **Delete conversation**: open a chat → trash icon top-right → tooltip "Xóa cuộc trò chuyện" → click → confirm "Bạn có chắc chắn muốn xóa cuộc trò chuyện này?" → Xóa → workspace returns to the empty state and the row disappears from the sidebar; the OTHER account still sees the conversation. A new message in that conversation makes it reappear.
9. **Attachments**: send an image → inline thumbnail; send an mp4/mp3 → card with 🎬/🎵 icon, no player; double-click any attachment → save dialog works.
10. **Dark mode**: toggle top-left → all new surfaces (bubbles, sidebar lists, empty state) follow the theme.

## 11. Remaining issues / risks

- `PrivateChatWindow`, `GroupChatWindow`, `ConversationListWindow` and `GroupChatEntryWindow` still exist and compile but are no longer opened by `ChatWindow` (SearchWindow keeps a standalone fallback). They are dead code from the UI's perspective; removal was deferred to keep this round additive and reviewable.
- Unread badges refresh on push (`private.received`/`groups.received` → sidebar reload) and on open; there is no periodic poll, so a badge for a message received while offline appears after the next sidebar load.
- The reappear-on-new-message semantics of `conversations.hide` are enforced by the list query; a dedicated integration test for the hidden_at < newest-message filter was not added in this round (the handler-level tests cover the API surface; the SQL filter is exercised by manual GUI verification step 8).
- `build_log.txt` and `server-storage/` remain untracked (never committed).

## 12. Commits (branch `debug`, in order)

| Commit | File |
|---|---|
| `644d365` | `src/Chat.Protocol/MessageTypes.cs` |
| `f73f986` | `src/Chat.Protocol/Contracts.cs` |
| `d5a9905` | `src/Chat.Server.Infrastructure/Migrations/20261216120000_AddConversationHides.cs` |
| `7bff3c3` | `src/Chat.Server.Infrastructure/ChatDbContext.cs` |
| `0d29d77` | `src/Chat.Server.Core/IConversationRepository.cs` |
| `77a2b91` | `src/Chat.Server.Infrastructure/EfConversationRepository.cs` |
| `046bad9` | `src/Chat.Server.Core/IGroupRepository.cs` |
| `50007af` | `src/Chat.Server.Infrastructure/EfGroupRepository.cs` |
| `e96deaf` | `src/Chat.Server/Handlers/ConversationsHideHandler.cs` |
| `b4a1ab6` | `src/Chat.Server/Handlers/GroupsListHandler.cs` |
| `8fd5296` | `src/Chat.Server/ServerServiceConfig.cs` |
| `be5cd76` | `src/Chat.Client.Core/IChatTransport.cs` |
| `1e17106` | `src/Chat.Client.Infrastructure/TlsChatConnection.cs` |
| `0359a4d` | `Tests/UnitTests/Chat.Client.Tests/FakeChatTransport.cs` |
| `1284922` | `src/Chat.Client.Wpf/AttachmentPreviewCard.xaml` |
| `8f5fae9` | `src/Chat.Client.Wpf/AttachmentPreviewCard.xaml.cs` |
| `43938ae` | `src/Chat.Client.Wpf/ConversationView.xaml` |
| `00c5ec5` | `src/Chat.Client.Wpf/ConversationView.xaml.cs` |
| `87ec5f8` | `src/Chat.Client.Wpf/ChatWindow.xaml` |
| `3c4793d` | `src/Chat.Client.Wpf/ChatWindow.xaml.cs` |
| `b5ffe22` | `src/Chat.Client.Wpf/SearchWindow.xaml.cs` |
| `1bb1128` | `src/Chat.Client.Wpf/ChatWindow.xaml.cs` |
| `f747999` | `Tests/IntegrationTests/Chat.Server.Tests/Round3UiHandlerTests.cs` |
| `b4234af` | `Tests/IntegrationTests/Chat.Server.Tests/ConversationsListHandlerTests.cs` |
| `57113b1` | `Tests/IntegrationTests/Chat.Server.Tests/PrivateMessageHandlerTests.cs` |
| `3c27fa0` | `Tests/IntegrationTests/Chat.Server.Tests/GroupRuleIsolationTests.cs` |
| `a94a6e5` | `Tests/IntegrationTests/Chat.Server.Tests/AttachmentTokenAuthorizationTests.cs` |
| `86cbecb` | `Tests/IntegrationTests/Chat.Server.Tests/GroupEventPublisherTests.cs` |
| `a1d12a8` | `Tests/IntegrationTests/Chat.Server.Tests/GroupMessageHandlerTests.cs` |
| `ff7b79a` | `Tests/IntegrationTests/Chat.Server.Tests/GroupsCreateHandlerTests.cs` |

**Final HEAD: `ff7b79a`** (branch `debug`). Nothing pushed; no milestone/final branches touched; `securechat_dev` not modified beyond the migration file (schema applied only via `run-dev.ps1` by the user).
