# POST-M6 GROUP UI IMPROVEMENTS — ROUND 4 REPORT

- **Branch:** `debug`
- **Initial HEAD:** `a32e169`
- **Final HEAD:** `651bfb3`
- **Date:** 2026 session (post-M6, round 4)
- **Scope:** 4 requested features (unified bubble colors, simplified group
  creation + direct member addition, remove exhausted-history button,
  collapsible right sidebar)

---

## 1. Executive summary

| # | Feature | Status |
|---|---------|--------|
| 1 | Unified message bubble colors (both sides same accent) | **COMPLETE** |
| 2 | Simplified group creation + DIRECT member addition (no invitation/approval) | **COMPLETE** |
| 3 | Hide exhausted-history button (no disabled "Đã tải hết lịch sử") | **COMPLETE** |
| 4 | Collapsible right sidebar (Ảnh / Tệp / Liên kết) | **COMPLETE** |

Build: green (WPF EXIT=0). Tests: Protocol 49/49, Client 103/103,
Server integration 943/943 (926 existing + 17 new Round 4 handler tests),
all exit 0. `securechat_dev` untouched; no DB resets.

Membership policy implemented as specified: the group creator and existing
ACTIVE members add other users DIRECTLY — no invitation, no join request, no
admin approval. MaxMembers=50, MaxActiveAdmins=3, MinActiveAdmins=1
preserved. New members get the MEMBER role.

---

## 2. Requirement IDs and touchpoints

- **F1 (bubble colors):** MSG-01 UI surface; `ConversationView` bubble
  DataTriggers.
- **F2 (group creation + direct add):** GROUP-01 lifecycle (M5-T1 create,
  M5-T2 invitation flow retired at the UI layer, M6-T3 group management);
  new `groups.add_member` + `groups.members` protocol operations.
- **F3 (history button):** MSG-03 keyset history pagination (M2) UI surface.
- **F4 (right sidebar):** MEDIA-01/02 attachment surfaces; link extraction
  from TEXT messages.

Existing-code touchpoints: `ConversationView.xaml(.cs)`, `ChatWindow.xaml(.cs)`,
`Chat.Protocol` (MessageTypes/Contracts), `IGroupRepository` /
`EfGroupRepository`, `ServerServiceConfig`, `IChatTransport` /
`TlsChatConnection`.

---

## 3. Feature 1 — Unified message bubble colors (COMPLETE)

- Both bubble sides (own and other) now use the same `AccentBrush` background
  and `AccentForegroundBrush` text; the DataTrigger that previously switched
  colors per side now changes **alignment only** (HorizontalContentAlignment
  / flow direction of the row), not colors.
- Commit: `df6658b` (ConversationView.xaml).

## 4. Feature 2 — Simplified group creation + direct member addition (COMPLETE)

### 4.1 Group appears immediately after creation (root-cause fix)

- Root cause: `ChatWindow.CreateGroupButton_Click` showed the creation dialog
  but never refreshed the group list afterward, even though
  `GroupCreationWindow` already exposes `CreatedConversationId`.
- Fix: after the dialog closes with a created id, the client calls
  `RefreshSidebarAsync()` (fresh `groups.list`) and then opens the new group
  from the refreshed list (`OpenCreatedGroupAsync`). The group appears in
  NHÓM CHAT immediately and is opened automatically.
- The success ACK ordering is unchanged: the server ACKs only after the DB
  commit (existing `GroupsCreateHandler` behavior).
- Commit: `0181309` (ChatWindow.xaml.cs).

### 4.2 Direct member addition — server side

- New protocol op `groups.add_member`
  (`MessageTypes.GroupsAddMember` / `GroupsAddMemberResult`, commit `cc6076a`)
  with `GroupsAddMemberRequest(ConversationId, TargetUsername)` and
  `GroupsAddMemberResult(Success, ErrorCode, Message, ConversationId,
  TargetUsername)` plus `GroupAddMemberStatus` codes
  (`Ok/Unauthorized/GroupNotFound/NotMember/TargetNotFound/SelfAdd/
  AlreadyMember/GroupFull/InvalidRequest/Unavailable`) — commit `7803c4d`.
- `IGroupRepository.AddMemberAsync(conversationId, callerAccountId,
  targetAccountId)` — commit `8502092`.
- `EfGroupRepository.AddMemberAsync` — commit `983506f`:
  - self-add rejected (`NotActiveMember` mapping → `SelfAdd` at handler);
  - `WithRevocationGateAsync` wrapper + `LockLiveGroupAsync`
    (`SELECT ... FOR UPDATE` on the conversations row) — same concurrency
    pattern as all M6 membership mutations;
  - caller must be ACTIVE; target must exist and not already be ACTIVE;
  - live GROUP + not soft-deleted enforced;
  - MaxMembers=50 enforced by count check with the
    `UX_conversation_members_active` unique-index 23505 backstop;
  - **history_access_from semantics:** if the creator's own membership has
    `HistoryAccessFrom == null` (creator shares all history), the new member
    gets `HistoryAccessFrom = group.CreatedAt`; otherwise the new member gets
    `now()` — **no old-interval reuse**, a former member rejoining gets a NEW
    interval;
  - atomic insert + commit; PG constraints are the final backstop.
- `GroupsAddMemberHandler` — commit `e37893e`: auth check → caller resolved
  via `IAccountRepository.FindByUsernameAsync(AuthenticatedUsername)` (never
  client-supplied ids) → server-side target resolution → repository call →
  outcome mapping (`NotActiveMember→AlreadyMember`,
  `AdminLimitReached→GroupFull`, `Failed→Unavailable`) → ACK with RequestId →
  `MemberAdded` push via `GroupEventPublisher` (post-commit, authorized
  recipients only, no membership leak). No DB internals in any error text.
- DI registration in both handler lists — commit `ce92d33`.

### 4.3 Direct member addition — client side

- `IChatTransport.AddGroupMemberAsync` — commit `d8cee9f`;
  `TlsChatConnection` implementation via the existing request/response
  correlation — commit `7be3f28`.

### 4.4 Member listing (View Members support)

- `groups.members` op: `MessageTypes` (`bd4eb7a`), contracts
  `GroupsMembersRequest/Result` + `GroupMemberItem(Username, DisplayName,
  Role, Online)` (`3dbdd9e`), `IGroupRepository.ListActiveMemberDetailsAsync`
  + `GroupMemberDetail` (`bdd56f8`), `EfGroupRepository` implementation with
  ADMIN-first ordering and display names resolved from `user_profiles` via a
  correlated subquery (`db5edc0`), `GroupsMembersHandler` with online
  presence via `SessionManager` and public-data-only responses (`43269de`),
  DI (`f93d780`), transport (`160e62c`, `9af7cbc`).

### 4.5 Retired invitation/approval UI (records preserved)

- REMOVED from `ChatWindow` NHÓM CHAT section: "Mời vào nhóm" button and the
  approval (duyệt) icon/button, with their click handlers
  (`083019c`, `64ea019`). The section now contains only "Tạo nhóm".
- Historical invitation/approval records are NOT deleted; the legacy
  `groups.invite` / `groups.approvals` endpoints remain registered in
  `ServerServiceConfig` with full authorization — nothing bypasses it. Only
  the UI entry points are gone.

### 4.6 Group header + View Members + Add Member windows

- Header: GROUP conversations show name + "Xem thành viên" icon
  (AutomationId `GroupViewMembersButton`) + "Rời nhóm" icon
  (`GroupLeaveHeaderButton`, reuses `LeaveButton_Click`); NO Block icon for
  groups. PRIVATE conversations keep name + Block + Delete. Vietnamese
  tooltips throughout — commit `fa154bc`, wiring `2de1a5f`.
- `GroupMembersWindow` ("Thành viên nhóm"): group name at top, scrollable
  ACTIVE member list (avatar initial, `username · Đang hoạt động/Ngoại tuyến`,
  role ADMIN/Thành viên, presence dot), bottom "+" button (tooltip
  "Thêm thành viên") opening the Add Member window; reloads and raises
  `MembersChanged` after a successful add — commits `5a0c88e`, `8d7ac24`.
- `AddGroupMemberWindow` ("Thêm thành viên"): search box + results, per-row
  "Thêm" button far right, self/existing rows disabled ("Bạn" / "Đã trong
  nhóm"), row-level feedback, list refresh after success — commits
  `690b6b3`, `10bd663`.
- `ChatWindow` relays `Conversation.MembersChanged` → `RefreshSidebarAsync`
  so the group list stays consistent — commit `1024d8d`.

## 5. Feature 3 — Hide exhausted-history button (COMPLETE)

- When keyset pagination reports no more history, the history button is
  **hidden** (collapsed), not shown disabled with "Đã tải hết lịch sử".
- `MergeHistoryPage` in `ConversationView.xaml.cs` hides the button when the
  returned page is exhausted; duplicate/in-flight history requests are
  guarded so no double-fetch occurs. Keyset pagination itself is unchanged.
- Commit: `4939334` (ConversationView.xaml.cs).

## 6. Feature 4 — Collapsible right sidebar (COMPLETE)

- `ConversationView` outer grid gained a right column with a toggle button
  (AutomationId `SidebarToggleButton`) and a 220 px `SidebarHost` border
  (collapsed by default) — commits `a2dea08` (XAML), `2b2e312` (wiring).
- New `ConversationSidebar` UserControl (`098def9`, `9805196`) with three
  sections:
  - **Ảnh:** image attachments (`.jpg/.jpeg/.png/.webp`) rendered as lazy
    thumbnails (`DecodePixelWidth=160`, frozen bitmaps) downloaded through the
    authorized token flow; a generation token discards stale populate work
    when the chat switches;
  - **Tệp:** all other attachments as file entries;
  - **Liên kết:** URLs extracted from TEXT messages — `http://` / `https://`
    only; `javascript:` / `file:` and other schemes rejected; entries are
    never auto-opened.
- `Populate(_messages)` is called from `MergeHistoryPage` and
  `HandleLiveMessage`; `Clear()` on chat switch prevents stale data.

## 7. Changed files

| File | Change |
|------|--------|
| `src/Chat.Client.Wpf/ConversationView.xaml` | Unified bubble colors; header icons; sidebar host |
| `src/Chat.Client.Wpf/ConversationView.xaml.cs` | History-button hide; members window wiring; sidebar wiring |
| `src/Chat.Client.Wpf/ConversationSidebar.xaml` | NEW — right sidebar XAML |
| `src/Chat.Client.Wpf/ConversationSidebar.xaml.cs` | NEW — sidebar logic (thumbnails, files, links) |
| `src/Chat.Client.Wpf/GroupMembersWindow.xaml` | NEW — View Members window XAML |
| `src/Chat.Client.Wpf/GroupMembersWindow.xaml.cs` | NEW — members list logic |
| `src/Chat.Client.Wpf/AddGroupMemberWindow.xaml` | NEW — Add Member window XAML |
| `src/Chat.Client.Wpf/AddGroupMemberWindow.xaml.cs` | NEW — search + per-row add logic |
| `src/Chat.Client.Wpf/ChatWindow.xaml` | Invitation/approval buttons removed |
| `src/Chat.Client.Wpf/ChatWindow.xaml.cs` | Post-creation refresh + open; handlers removed; MembersChanged relay |
| `src/Chat.Protocol/MessageTypes.cs` | `groups.add_member`, `groups.members` types |
| `src/Chat.Protocol/Contracts.cs` | Add-member + members contracts and status codes |
| `src/Chat.Client.Core/IChatTransport.cs` | `AddGroupMemberAsync`, `ListGroupMembersAsync` |
| `src/Chat.Client.Infrastructure/TlsChatConnection.cs` | Both transport methods implemented |
| `src/Chat.Server.Infrastructure/EfGroupRepository.cs` | `AddMemberAsync`, `ListActiveMemberDetailsAsync` |
| `src/Chat.Server.Core/.../IGroupRepository.cs` | Contract additions + `GroupMemberDetail` |
| `src/Chat.Server/Handlers/GroupsAddMemberHandler.cs` | NEW — direct-add handler |
| `src/Chat.Server/Handlers/GroupsMembersHandler.cs` | NEW — member listing handler |
| `src/Chat.Server/ServerServiceConfig.cs` | DI registration (2 commits) |
| Test fakes (6 files) | `IGroupRepository` stubs; Round 4 handler tests; client transport fakes |

## 8. Commits (this round, in order)

| Commit | File | Message |
|--------|------|---------|
| `df6658b` | ConversationView.xaml | Unify message bubble colors on both sides |
| `4939334` | ConversationView.xaml.cs | Hide history button when history is exhausted |
| `cc6076a` | MessageTypes.cs | Add groups.add_member message types |
| `7803c4d` | Contracts.cs | Add groups.add_member contracts and status codes |
| `8502092` | IGroupRepository.cs | Add AddMemberAsync to group repository contract |
| `983506f` | EfGroupRepository.cs | Implement direct member addition in group repository |
| `e37893e` | GroupsAddMemberHandler.cs | Add groups.add_member handler |
| `ce92d33` | ServerServiceConfig.cs | Register groups.add_member handler in DI |
| `bd4eb7a` | MessageTypes.cs | Add groups.members message types |
| `3dbdd9e` | Contracts.cs | Add groups.members contracts |
| `bdd56f8` | IGroupRepository.cs | Add member listing to group repository contract |
| `db5edc0` | EfGroupRepository.cs | Implement active member listing in group repository |
| `43269de` | GroupsMembersHandler.cs | Add groups.members handler |
| `f93d780` | ServerServiceConfig.cs | Register groups.members handler in DI |
| `d8cee9f` | IChatTransport.cs | Add AddGroupMemberAsync to client transport contract |
| `7be3f28` | TlsChatConnection.cs | Implement AddGroupMemberAsync in TLS connection |
| `160e62c` | IChatTransport.cs | Add ListGroupMembersAsync to client transport contract |
| `9af7cbc` | TlsChatConnection.cs | Implement ListGroupMembersAsync in TLS connection |
| `0181309` | ChatWindow.xaml.cs | Refresh sidebar and open group after creation |
| `083019c` | ChatWindow.xaml | Remove invitation and approval buttons from sidebar |
| `64ea019` | ChatWindow.xaml.cs | Remove invitation and approval click handlers |
| `fa154bc` | ConversationView.xaml | Add View Members and Leave Group header icons |
| `2de1a5f` | ConversationView.xaml.cs | Wire View Members window into conversation header |
| `5a0c88e` | GroupMembersWindow.xaml | Add View Members window XAML |
| `8d7ac24` | GroupMembersWindow.xaml.cs | Add View Members window logic |
| `690b6b3` | AddGroupMemberWindow.xaml | Add Add Member window XAML |
| `10bd663` | AddGroupMemberWindow.xaml.cs | Add Add Member window logic |
| `1024d8d` | ChatWindow.xaml.cs | Refresh sidebar when group members change |
| `098def9` | ConversationSidebar.xaml | Add conversation sidebar XAML |
| `9805196` | ConversationSidebar.xaml.cs | Add conversation sidebar logic |
| `a2dea08` | ConversationView.xaml | Host collapsible sidebar in conversation view |
| `2b2e312` | ConversationView.xaml.cs | Wire sidebar population and toggle in conversation view |
| `3cdba33` | Round3UiHandlerTests.cs | Extend Round3GroupFake for Round 4 handler tests |
| `52d8c79` | GroupMessageHandlerTests.cs | Add IGroupRepository stubs to FakeGroupMessagingGroupRepository |
| `4e9a52d` | GroupsCreateHandlerTests.cs | Add IGroupRepository stubs to GroupsCreateHandlerTests fake |
| `3883ecb` | AttachmentTokenAuthorizationTests.cs | Add IGroupRepository stubs to FakeAuthGroupRepository |
| `7844c22` | GroupEventPublisherTests.cs | Add IGroupRepository stubs to FakeEventGroupRepository |
| `8efd362` | Round4GroupUiHandlerTests.cs | Add Round 4 group UI handler tests (17 tests) |
| `651bfb3` | FakeChatTransport.cs | Add Round 4 group member fakes to FakeChatTransport |

Every commit contains exactly one changed file (verified with
`git diff --cached --stat` before each commit). No push, no amend, no rebase.

## 9. Build evidence

Command (after `Stop-Process -Name Chat.Server,Chat.Client.Wpf`):

```
dotnet build src/Chat.Client.Wpf/Chat.Client.Wpf.csproj -p:EnableWindowsTargeting=true --nologo -v q
```

Result: **EXIT=0**. Only pre-existing NU1900 (nuget index offline) warnings.

## 10. Test evidence

| Suite | Command | Result |
|-------|---------|--------|
| Protocol | `dotnet test Tests/UnitTests/Chat.Protocol.Tests/Chat.Protocol.Test.csproj --nologo` | **49/49 passed** |
| Client | `dotnet test Tests/UnitTests/Chat.Client.Tests/Chat.Client.Tests.csproj --nologo` | **103/103 passed** |
| Server integration | `$env:CHATAPP_TEST_DB='Host=localhost;Port=5432;Database=securechat_test;Username=postgres;Password=nhom9@123_abc'; dotnet test Tests/IntegrationTests/Chat.Server.Tests/Chat.Server.Tests.csproj --nologo` | **943/943 passed** (926 existing + 17 new) |
| Targeted (during dev) | `dotnet test ... --filter "FullyQualifiedName~Round4GroupUiHandlerTests"` | **17/17 passed** |

New tests (`Round4GroupUiHandlerTests`, pure in-memory — no TCP/TLS/DB):
unauthenticated + unknown-caller rejection, invalid conversation id / empty
username, target-not-found, self-add rejection, success path verifying the
repository receives RESOLVED account ids and RequestId correlation, full
outcome mapping (NotMember / GroupNotFound / AlreadyMember / GroupFull /
Unavailable), member-listing authorization (non-member gets `NotMember` with
no enumeration), public-data-only success response, repository-failure
mapping. Existing fakes were extended (not behavior-changed) to satisfy the
new `IGroupRepository` members.

`securechat_dev` was not modified; no databases were reset; production config
untouched.

## 11. Manual GUI verification steps (NOT performed by the agent)

To be self-tested by the user:

- G1: Send messages in a private chat — both bubble sides use the same
  accent color; only alignment differs.
- G2: Create a group → it appears immediately under NHÓM CHAT and opens.
- G3: Open a group → header shows name + "Xem thành viên" + "Rời nhóm"
  (no Block icon); private chats keep Block + Delete.
- G4: "Xem thành viên" → "Thành viên nhóm" window lists ACTIVE members with
  role and online status.
- G5: "+" → "Thêm thành viên" → search → "Thêm" → member added without any
  invitation/approval step; duplicate/self rows disabled.
- G6: No "Mời vào nhóm" or approval buttons remain in NHÓM CHAT.
- G7: Scroll a long history to the end → the history button disappears (no
  disabled "Đã tải hết lịch sử").
- G8: Toggle the right sidebar → Ảnh thumbnails, Tệp entries, Liên kết
  (http/https only) appear; switching chats clears stale content.

## 12. Remaining risks

1. **Manual GUI verification pending** — all visual behavior (colors, icons,
   windows, sidebar) needs the user's self-testing (§11).
2. **PostgreSQL-level concurrency for AddMemberAsync** is enforced by the
   same proven pattern as M6 (`FOR UPDATE` + revocation gate + unique-index
   backstop) but was not exercised by a new dedicated integration test in
   this round; the existing M6 concurrency suite still passes (943/943).
3. **Sidebar thumbnails** download each image once per populate; repeated
   toggling re-downloads (no cache) — acceptable for P0, could be cached later.
4. **Link extraction** is token-based (whitespace-delimited); URLs embedded
   mid-word without surrounding whitespace are not detected.
5. Pre-existing warnings (NU1900 etc.) were not addressed — out of scope.

## 13. Git discipline statement

- Branch: `debug` only. No milestone/final branches touched; **debug was NOT
  merged into final**.
- One file per commit; explicit `git add <path>`; `git diff --cached --stat`
  verified = 1 file before every commit.
- No `git add .` / `-A` / `commit -am`; no push; no amend/rebase/history
  rewrite.
- Untracked `build_log.txt` and `server-storage/` left unstaged (not
  committed).
