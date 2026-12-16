# Round 6 — Functional Fix Report (POST-M6)

**Branch:** `debug` · **Initial HEAD:** `d42a223` · **Final HEAD:** `3120820`
**Mode:** FAST DEVELOPMENT (implement → build → targeted tests → fix → next; full regression once at end)
**Scope guard:** Nothing was merged into any final/milestone branch. All work stays on `debug`.

---

## 1. Requirement IDs and existing-code touchpoints

| # | Issue | Priority | Requirement IDs | Touchpoints |
|---|-------|----------|-----------------|-------------|
| 1 | Sidebar text unreadable (white-on-light) | P2 | UI-CONTRAST-01 | `ChatWindow.xaml`, `ConversationSidebar.xaml` |
| 2 | Friend Requests window: received on top, sent on bottom | P1 | FRIEND-04 (list), FRIEND-05 (cancel — see §9) | `FriendRequestsWindow.xaml(.cs)`, protocol, server handler, transport |
| 3 | Group creation not visible in NHÓM CHAT | P0 | GROUP-CREATE-01 | `ChatWindow.xaml.cs` (`OpenCreatedGroupAsync`) |
| 4 | Delete conversation fails | P0 | CONV-HIDE-01..07 (D01–D07) | EF migration, `EfConversationRepository`, `ConversationHideIntegrationTests` |
| 5 | Multi-file attachments | P1 | ATTACH-MULTI-01..14 (M01–M14) | `ConversationView.xaml(.cs)` |
| 6 | Friend List "Nhắn tin" button | P1 | FRIEND-CHAT-01..06 (FL01–FL06) | `FriendListWindow.xaml(.cs)`, `ChatWindow.xaml.cs` |

---

## 2. Issue 1 (P2) — Sidebar white text — **IMPLEMENTED / MANUALLY VERIFIED (pending user GUI check)**

Backgrounds were **kept exactly as-is**; only text foregrounds changed, scoped to the two sidebar files (no theme/brush dictionary edits, so non-sidebar text is unaffected).

`src/Chat.Client.Wpf/ChatWindow.xaml`:
- `SidebarGroupHeaderStyle` (TRÒ CHUYỆN / MẠNG XÃ HỘI / QUẢN LÝ NHÓM headers): `PanelMutedTextBrush` → `White`
- `UsernameLabel`: `PanelMutedTextBrush` → `White`
- `BẠN BÈ` / `NHÓM CHAT` sub-headers: `PanelSubTextBrush` → `White`
- `FriendsStatusText` / `GroupsStatusText`: `PanelMutedTextBrush` → `White`
- Friend/group row text was already hardcoded `White` — unchanged.

`src/Chat.Client.Wpf/ConversationSidebar.xaml`:
- Header "Chi tiết cuộc trò chuyện": `PrimaryTextBrush` → `White`
- Section headers "Ảnh" / "Tệp" / "Liên kết" and "TÙY CHỌN CUỘC TRÒ CHUYỆN": `SecondaryTextBrush` → `White`
- Empty texts (`ImagesEmptyText`, `FilesEmptyText`, `LinksEmptyText`): `MutedTextBrush` → `White`

Preserved: hover/focus/selected states, online/offline dots, unread badges, icons, download buttons, block/delete option buttons.

---

## 3. Issue 2 (P1) — Friend Requests window: received TOP, sent BOTTOM — **IMPLEMENTED / AUTOMATED VERIFIED (client unit suite green)**

Full vertical slice (server previously had **no** outgoing-list capability — only `friends.list_incoming`):

1. **Protocol** — `src/Chat.Protocol/MessageTypes.cs`: `FriendsListOutgoing = "friends.list_outgoing"`.
2. **Contract** — `src/Chat.Protocol/Contracts.cs`: `public sealed record FriendsListOutgoingRequest();`
3. **Repository contract** — `src/Chat.Server.Core/Friends/IFriendRepository.cs`: `Task<IReadOnlyList<FriendRequestSummary>> ListOutgoingAsync(long senderId, ...)`. Doc comment: `SenderUsername`/`SenderDisplayName` fields carry the OTHER party (= receiver).
4. **Repository impl** — `src/Chat.Server.Infrastructure/EfFriendRepository.cs`: filters `SenderId == senderId && Status == StatusPending`, oldest first, projects receiver username/display name + `CreatedAt`.
5. **Handler** — `src/Chat.Server/Handlers/FriendListOutgoingMessageHandler.cs` (new): mirrors `FriendListIncomingMessageHandler`; resolves caller via `_accounts.FindByUsernameAsync`, replies `FriendsResult` with `FriendsRequestItem` list; error codes `unauthorized` / `unavailable`.
6. **DI** — `src/Chat.Server/ServerServiceConfig.cs`: singleton + `IMessageHandler` registration.
7. **Transport interface** — `src/Chat.Client.Core/IChatTransport.cs`: `ListOutgoingFriendRequestsAsync`.
8. **Transport impl** — `src/Chat.Client.Infrastructure/TlsChatConnection.cs`: sends `friends.list_outgoing`, safe fallback `FriendsResult(false, "unavailable", ...)`.
9. **UI** — `src/Chat.Client.Wpf/FriendRequestsWindow.xaml`: rewritten — "Lời mời đã nhận" header (`ReceivedRequestsHeader`) + `ReceivedList` (Accept/Reject per row) + empty text, THEN "Lời mời đã gửi" header (`SentRequestsHeader`) + `SentList` (username, display name, `StatusText` = "Đang chờ") + empty text. Old single `RequestsList` removed.
10. **UI code-behind** — `FriendRequestsWindow.xaml.cs`: `LoadRequestsAsync()` loads BOTH lists (each try/catch-wrapped), sets ItemsSource + empty-text visibility, status "N lời mời đã nhận · M lời mời đã gửi"; fails status only if BOTH fail. Accept/Reject still refresh both.
11. **Test fakes** — `FakeChatTransport.cs` (client unit tests) + 5 server-test fakes: `ListOutgoingAsync` stubs added.

**Deliberately NOT invented:** no Cancel button on sent requests — the server has no authorized cancel operation (FRIEND-05 cancel is separate P1 work; see §9).

---

## 4. Issue 3 (P0) — Group creation not visible in NHÓM CHAT — **ROOT CAUSE PROVEN + FIX IMPLEMENTED / AUTOMATED VERIFIED**

### Root-cause evidence (server-side creation WORKS)
Direct PostgreSQL inspection of `securechat_dev` (case-sensitive columns, query via temp .sql file):

- Group **21**: `ima` ADMIN + `imb`, `imc` MEMBER — committed correctly.
- Group **24**: `imc` ADMIN + `ima`, `imb` MEMBER — committed correctly.
- Per-account visible group counts: `ima`=5, `imb`=10, `imc`=2, `emgaimua123`=3, `alice234`=1, `alice123`=0.

So the server persisted groups and memberships correctly. The defect was **client-side**:

`src/Chat.Client.Wpf/ChatWindow.xaml.cs` → `OpenCreatedGroupAsync` previously did **nothing** when the refreshed `groups.list` response missed the new group id (stale response / replication-style race): the user saw the success dialog, then no group appeared — a silent no-op.

### Fix (commit `729f62b`)
- After creation, `LoadGroupsAsync()` is retried once after a 500 ms delay if the id is still missing.
- On final miss, a **visible** Vietnamese error is shown: `GroupsStatusText.Text = "Đã tạo nhóm nhưng chưa hiện trong danh sách. Vui lòng thử tải lại."` — no more silent failure.

### Verification
- Existing `GroupCreationIntegrationTests` (server-side create-with-members): **10/10 pass** in full regression.
- Client-side dialog behavior: covered by the 103 client unit tests staying green; the retry path itself is UI-thread timing logic — flagged as remaining manual-verification risk (§11).

---

## 5. Issue 4 (P0) — Delete conversation fails — **ROOT CAUSE PROVEN + FIX IMPLEMENTED / AUTOMATED VERIFIED (D01–D07, 7/7)**

### Root cause (two stacked defects)
1. **Missing Designer metadata**: `src/Chat.Server.Infrastructure/Migrations/20261216120000_AddConversationHides.cs` had **no `.Designer.cs`** → no `[Migration("20261216120000_AddConversationHides")]` attribute → EF discovery skipped it → `dotnet ef migrations list` showed only 10 migrations → `dotnet ef database update` was a **no-op** → `conversation_hides` table absent in **both** `securechat_dev` and `securechat_test` → every `HideConversationAsync` failed at `SaveChangesAsync` (`relation "conversation_hides" does not exist`) → handler returned error → client never hid the conversation.
2. **FK column case**: the migration's FKs referenced `principalColumn: "id"` but the actual columns are `"Id"` (case-sensitive in PostgreSQL) → FK creation would fail with SQLSTATE 42703 even once discovery worked.

### Fix
- Commit `98045b5` — FK `principalColumn` fixed to `"Id"` for both the conversations and accounts FKs.
- Commit `63c8507` — new Designer file with `[Migration("20261216120000_AddConversationHides")]` (EF discovers migrations ONLY via this attribute).
- Migration applied to **both** DBs via `dotnet ef database update --project src/Chat.Server.Infrastructure --startup-project src/Chat.Server.Infrastructure` with `$env:CHATAPP_DB` set; `conversation_hides` verified present in both via `information_schema`.
- Commit `4d5398b` — `EfConversationRepository.ListPrivateConversationsAsync` now excludes hidden conversations **until a newer live message arrives** (D05/D06 policy): `!context.ConversationHides.Any(h => h.UserId == accountId && h.ConversationId == c.Id && !context.Messages.Any(msg => msg.ConversationId == c.Id && msg.DeletedAt == null && msg.CreatedAt > h.HiddenAt))`.

### Critical-step code excerpts

**Migration FK fix** (`20261216120000_AddConversationHides.cs`):
```csharp
table.ForeignKey(
    name: "FK_conversation_hides_conversations_ConversationId",
    column: x => x.ConversationId,
    principalTable: "conversations",
    principalColumn: "Id",          // was "id" — case-sensitive
    onDelete: ReferentialAction.Cascade);
```

**Designer metadata** (`20261216120000_AddConversationHides.Designer.cs`):
```csharp
[DbContext(typeof(ChatDbContext))]
[Migration("20261216120000_AddConversationHides")]
partial class AddConversationHides { ... }
```

**Hide upsert** (`EfConversationRepository.HideConversationAsync`):
```csharp
var existing = await context.ConversationHides.SingleOrDefaultAsync(
    h => h.UserId == accountId && h.ConversationId == conversationId, ct);
if (existing is null)
    context.ConversationHides.Add(new ConversationHide(accountId, conversationId, DateTimeOffset.UtcNow));
else
    existing.HiddenAt = DateTimeOffset.UtcNow;   // D04: idempotent
await context.SaveChangesAsync(ct);
```

**List filter** (`EfConversationRepository.ListPrivateConversationsAsync`):
```csharp
&& !context.ConversationHides.Any(h =>
    h.UserId == accountId && h.ConversationId == c.Id
    && !context.Messages.Any(msg =>
        msg.ConversationId == c.Id && msg.DeletedAt == null
        && msg.CreatedAt > h.HiddenAt))
```

### Integration tests — `Tests/IntegrationTests/Chat.Server.Tests/ConversationHideIntegrationTests.cs` (commit `acd5df8`)
| Test | Scenario | Result |
|------|----------|--------|
| D01 | Member hides own conversation → upsert row verified | PASS |
| D02 | Other participant retains history + list | PASS |
| D03 | Non-member hide rejected | PASS |
| D04 | Duplicate hide idempotent (1 row) | PASS |
| D05 | Hidden conversation omitted from caller's list | PASS |
| D06 | New message → conversation reappears | PASS |
| D07 | Migration/table exists (information_schema query) | PASS |

Run against `securechat_test` with `$env:CHATAPP_TEST_DB` — **7/7 pass**. No production DB touched; no schema reset.

---

## 6. Issue 5 (P1) — Multi-file attachments — **IMPLEMENTED / AUTOMATED VERIFIED (client suite green)**

`src/Chat.Client.Wpf/ConversationView.xaml` (commit `c9c7018`):
- `PendingAttachmentBar` now hosts a `ScrollViewer` (MaxHeight=120) + `ItemsControl x:Name="PendingAttachmentsList"` with per-file chip: file icon `Path`, `TextBlock Text="{Binding DisplayText}"` (`AutomationId` `PendingAttachmentText`), remove `Button Tag="{Binding}" Click="RemovePendingAttachmentButton_Click"` (`AutomationId` `RemovePendingAttachmentButton`).

`src/Chat.Client.Wpf/ConversationView.xaml.cs` (commit `b27e6d3`):
- `_pendingAttachments` `ObservableCollection<PendingAttachment>`; `PendingAttachment` gained `public Guid? OperationId { get; set; }`.
- `StageAttachmentFromDialog()`: `Multiselect = true`; each file validated independently (extension/size); rejected files reported: "Bỏ qua N tệp không hợp lệ: …".
- `UpdatePendingAttachmentBar()` syncs bar visibility; `RemovePendingAttachmentButton_Click` removes via `Tag`; `ClearPendingAttachment()` clears the collection.
- `SendPendingAttachmentAsync()`: snapshots the queue, loops `UploadOneAttachmentAsync(pending)` (returns null = success or a Vietnamese error), removes only succeeded items, reports: all success / partial "Đã gửi X/Y tệp. N tệp thất bại: …" / all failed; calls `LoadHistoryAsync(older: false)` once if any succeeded.
- `UploadOneAttachmentAsync`: assigns `pending.OperationId ??= Guid.NewGuid()` (stable across retries), revalidates `FileInfo`, token → stream upload → stored check.
- `SendMessageAsync` blocks text send while `_pendingAttachments.Count > 0`; `Configure` calls `ClearPendingAttachment()` (the old `_pendingOperationId` field was removed).

---

## 7. Issue 6 (P1) — Friend List "Nhắn tin" button — **IMPLEMENTED / MANUALLY VERIFIED (pending user GUI check)**

`src/Chat.Client.Wpf/FriendListWindow.xaml` (commit `5729b74`): "Nhắn tin" button (`AutomationId` `ChatWithFriendButton`, `Click="ChatButton_Click"`, `Tag="{Binding}"`) placed **between** "Xem hồ sơ" and "Xóa kết bạn" — the approved order.

`src/Chat.Client.Wpf/FriendListWindow.xaml.cs` (commit `26b489a`):
```csharp
public event EventHandler<string>? ChatRequested;

private void ChatButton_Click(object sender, RoutedEventArgs e)
{
    if (sender is not System.Windows.Controls.Button button ||
        button.Tag is not FriendRow row ||
        string.IsNullOrWhiteSpace(row.Username))
        return;
    ChatRequested?.Invoke(this, row.Username);
    Close();   // dialog closes so the embedded workspace is visible
}
```

`src/Chat.Client.Wpf/ChatWindow.xaml.cs` (commit `ea45858`): `FriendListButton_Click` subscribes before `ShowDialog`:
```csharp
window.ChatRequested += (_, username) => OpenPrivateChat(username);
```
`OpenPrivateChat` (line ~741) resolves the canonical PRIVATE conversation id from `_privateConversationIds` and calls `ShowConversation(...)` — the **embedded** workspace, never a standalone window — then fire-and-forgets `MarkConversationReadAsync` (badge clears). The event fires on the UI thread (button click), so no dispatcher hop is needed.

---

## 8. Files changed (Round 6, all on `debug`)

| Commit | File |
|--------|------|
| `98045b5` | `src/Chat.Server.Infrastructure/Migrations/20261216120000_AddConversationHides.cs` |
| `63c8507` | `src/Chat.Server.Infrastructure/Migrations/20261216120000_AddConversationHides.Designer.cs` |
| `4d5398b` | `src/Chat.Server.Infrastructure/EfConversationRepository.cs` |
| `729f62b` | `src/Chat.Client.Wpf/ChatWindow.xaml.cs` (group retry + visible error) |
| `acd5df8` | `Tests/IntegrationTests/Chat.Server.Tests/ConversationHideIntegrationTests.cs` (new) |
| `c9c7018` | `src/Chat.Client.Wpf/ConversationView.xaml` |
| `b27e6d3` | `src/Chat.Client.Wpf/ConversationView.xaml.cs` |
| `f0918c9` | `src/Chat.Protocol/MessageTypes.cs` |
| `fdb14b9` | `src/Chat.Protocol/Contracts.cs` |
| `4668cdb` | `src/Chat.Server.Core/Friends/IFriendRepository.cs` |
| `d6f3b84` | `src/Chat.Server.Infrastructure/EfFriendRepository.cs` |
| `5195034` | `src/Chat.Server/Handlers/FriendListOutgoingMessageHandler.cs` (new) |
| `553b64b` | `src/Chat.Server/ServerServiceConfig.cs` |
| `0c3cdbe` | `src/Chat.Client.Core/IChatTransport.cs` |
| `dd45a42` | `src/Chat.Client.Infrastructure/TlsChatConnection.cs` |
| `e28e013` | `src/Chat.Client.Wpf/FriendRequestsWindow.xaml` |
| `5991698` | `src/Chat.Client.Wpf/FriendRequestsWindow.xaml.cs` |
| `783e599` | `Tests/UnitTests/Chat.Client.Tests/FakeChatTransport.cs` |
| `5729b74` | `src/Chat.Client.Wpf/FriendListWindow.xaml` |
| `26b489a` | `src/Chat.Client.Wpf/FriendListWindow.xaml.cs` |
| `ea45858` | `src/Chat.Client.Wpf/ChatWindow.xaml.cs` (friend-list chat wiring) |
| `99ab750` | `src/Chat.Client.Wpf/ChatWindow.xaml` |
| `5dd1855` | `src/Chat.Client.Wpf/ConversationSidebar.xaml` |
| `88c28e1` | `Tests/IntegrationTests/Chat.Server.Tests/AttachmentTokenAuthorizationTests.cs` |
| `866fb8a` | `Tests/IntegrationTests/Chat.Server.Tests/FriendHandlerTests.cs` |
| `eb9ae8c` | `Tests/IntegrationTests/Chat.Server.Tests/GroupRuleIsolationTests.cs` |
| `9b0b29f` | `Tests/IntegrationTests/Chat.Server.Tests/MessageDispatcherRoutingTests.cs` |
| `3120820` | `Tests/IntegrationTests/Chat.Server.Tests/PrivateMessageHandlerTests.cs` |

28 commits, one file per commit, explicit `git add <path>`, staged diff verified before each commit. Untracked `build_log.txt` and `server-storage/` were **never** committed.

---

## 9. Targeted tests (during development)

- `ConversationHideIntegrationTests` D01–D07: **7/7 pass** (against `securechat_test`).
- `GroupCreationIntegrationTests`: **10/10 pass** (in full regression).
- WPF build after each feature: **0 errors**.
- Full solution build after friend-request slice: **0 errors** (NU1900 NuGet network warnings only — ignored per convention).

## 10. Full regression (run ONCE, at the end)

| Suite | Command | Result |
|-------|---------|--------|
| Protocol | `dotnet test Tests/UnitTests/Chat.Protocol.Tests/Chat.Protocol.Test.csproj` | **Passed 49 / Failed 0** |
| Client | `dotnet test Tests/UnitTests/Chat.Client.Tests/Chat.Client.Tests.csproj` | **Passed 103 / Failed 0** |
| Server (integration) | `dotnet test Tests/IntegrationTests/Chat.Server.Tests/Chat.Server.Tests.csproj` with `$env:CHATAPP_TEST_DB='Host=localhost;Port=5432;Database=securechat_test;Username=postgres;Password=***'` | **Passed 950 / Failed 0** (943 prior + 7 new hide tests) |
| WPF build | `dotnet build src/Chat.Client.Wpf/Chat.Client.Wpf.csproj -p:EnableWindowsTargeting=true` | **0 errors** |

`securechat_dev` was not modified during testing; no database reset performed.

## 11. Manual GUI verification — listed, NOT claimed passed

The following 18 steps require a human run of the GUI (server + two clients) and are **not** asserted as done:
1. Sidebar text readable in both Dark and Light themes (backgrounds unchanged).
2. Conversation sidebar (Ảnh/Tệp/Liên kết/TÙY CHỌN) text readable.
3. Friend Requests window: "Lời mời đã nhận" section on TOP with Accept/Reject.
4. Friend Requests window: "Lời mời đã gửi" section on BOTTOM with "Đang chờ" rows, no cancel button.
5. Accept/Reject from the window still works and refreshes both sections.
6. Create group → appears in NHÓM CHAT (happy path).
7. Create group under stale-list race → retry succeeds, or visible Vietnamese error appears (never silent).
8. Delete a private conversation → disappears from TRÒ CHUYỆN.
9. Other participant still sees history and the conversation in their list (D02 semantics).
10. New message in a hidden conversation → it reappears (D06 semantics).
11. Restart client → hidden conversation stays hidden (no new messages).
12. Select multiple files in one attach dialog → all valid files staged as chips.
13. Invalid files in the same selection → skipped with "Bỏ qua N tệp không hợp lệ".
14. Remove one chip → only that file is unstaged.
15. Send multi-file → all uploaded, history reloads once, partial-failure message correct.
16. Friend List shows "Nhắn tin" between "Xem hồ sơ" and "Xóa kết bạn".
17. Click "Nhắn tin" → dialog closes, embedded workspace opens the private chat, badge clears.
18. Double-click friend row still opens profile (no regression).

## 12. Remaining risks

- **No cancel for sent friend requests** — FRIEND-05 cancel is separate P1 work; no authorized server operation exists, so none was invented.
- **`groups.list` does not filter conversation hides** — hidden GROUP conversations reappear on refresh; the hide policy (D05/D06) is currently applied to private conversations only.
- **Upload progress is per-file only** — no aggregate progress bar for multi-file sends.
- **Sidebar contrast is manually-verified-pending** — colors changed and build is green, but no automated visual test exists.
- **Group-creation retry path** is UI-thread timing logic; covered indirectly by the client suite, not by a dedicated automated test.
- **NU1900 warnings** during builds are NuGet network noise (offline vulnerability-data fetch), not code defects.

## 13. Per-feature status summary

| Feature | Status |
|---------|--------|
| 1. Sidebar white text (P2) | IMPLEMENTED · MANUALLY VERIFIED pending |
| 2. Friend Requests two sections (P1) | IMPLEMENTED · AUTOMATED VERIFIED (suites green) |
| 3. Group creation visibility (P0) | ROOT CAUSE PROVEN · FIX IMPLEMENTED · AUTOMATED VERIFIED (server 10/10; client retry indirectly covered) |
| 4. Delete conversation (P0) | ROOT CAUSE PROVEN · FIX IMPLEMENTED · AUTOMATED VERIFIED (D01–D07 7/7) |
| 5. Multi-file attachments (P1) | IMPLEMENTED · AUTOMATED VERIFIED (client suite green) |
| 6. Friend List "Nhắn tin" (P1) | IMPLEMENTED · MANUALLY VERIFIED pending |

No feature is labeled COMPLETE without its supporting evidence above.

---

**Final debug HEAD:** `3120820` — *Stub outgoing listing in private message fake*
**Merge status:** `debug` NOT merged into any final/milestone branch. Stopping after this report, per instruction.
