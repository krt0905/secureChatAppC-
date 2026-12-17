# GROUP CHAT UI REDESIGN — Report

## 1. Initial state
- Branch: `debug`
- Initial HEAD: `8a6574b` (GROUP MANAGEMENT UI REFINEMENT complete)
- Working tree already contained the uncommitted single-admin ownership
  implementation (protocol, server handlers, client transport, tests) from the
  previous task; those files were NOT staged in this task's commits except
  `src/Chat.Client.Wpf/ChatWindow.xaml.cs` (see section 12).

## 2. Final state
- Final HEAD: `7d7eab2` (branch `debug`)
- 7 commits, exactly one file per commit.

## 3. Files changed
| File | Change |
|---|---|
| `src/Chat.Client.Wpf/ConversationView.xaml` | Header icons + ManagementRow removed; member-count subtitle added |
| `src/Chat.Client.Wpf/ConversationSidebar.xaml` | New "QUẢN LÝ NHÓM" section (4 actions, vector icons) |
| `src/Chat.Client.Wpf/ConversationSidebar.xaml.cs` | Events + `ShowGroupManagement` / `SetGroupManagementEnabled` |
| `src/Chat.Client.Wpf/ConversationView.xaml.cs` | Sidebar wiring, member count, role re-gating, stale guard |
| `src/Chat.Client.Wpf/GroupMembersWindow.xaml` | Trash icon column on member rows |
| `src/Chat.Client.Wpf/GroupMembersWindow.xaml.cs` | Viewer role, remove-member flow, `CanBeRemoved` |
| `src/Chat.Client.Wpf/ChatWindow.xaml.cs` | Passes `eventType`/`newRole` to the open conversation |

## 4. Header member count (A)
- `MemberCountText` TextBlock below `TitleText` in `ConversationView.xaml`
  (Grid.Row 0, StackPanel). GROUP only; PRIVATE → `Collapsed`.
- Text: `"N thành viên"` — no "Nhóm:" prefix.
- Populated by `RefreshMemberCountAsync()` reusing the existing
  `ListGroupMembersAsync` (`groups.members`) data — no new endpoint, no extra
  request type. Stale-result guarded with `_conversationToken`.
- Refresh triggers: `Configure` (conversation open), `MembersChanged`
  (add/remove from the members window), `groups.event` via
  `HandleGroupMembershipChanged` (member_added / member_removed / member_left /
  role_changed).

## 5. Removed controls (B, D)
- Entire `ManagementRow` Grid (Grid.Row 4) removed from
  `ConversationView.xaml`: TransferAdminButton, RemoveButton, LeaveButton,
  DeleteGroupButton.
- Header icons removed: `ViewMembersButton`, `LeaveGroupHeaderButton`.
- Composer untouched: input, attachment, pending-attachment bar, send, progress
  all preserved.

## 6. Sidebar "QUẢN LÝ NHÓM" section (C)
Added below the Ảnh/Tệp/Liên kết sections in `ConversationSidebar` (GROUP only,
`ShowGroupManagement(isGroup, isAdmin)`):
- **Xem thành viên** — people vector icon 18 px, tooltip "Xem thành viên",
  ADMIN + MEMBER → opens the existing "Thành viên nhóm" window.
- **Đổi Admin** — key vector icon 18 px, tooltip "Đổi Admin", ADMIN only →
  reuses `TransferAdminButton_Click` (SuccessorSelectionWindow +
  `groups.transfer_admin`).
- **Rời nhóm** — exit/door vector icon 18 px, tooltip "Rời nhóm", ADMIN +
  MEMBER → reuses `LeaveButton_Click` (sole-ADMIN transfer-and-leave /
  dissolve dialog preserved).
- **Xóa nhóm** — text button, ADMIN only → reuses `DeleteGroupButton_Click`
  (confirmation + `groups.delete`).
- NO Add Member icon in the sidebar (add-member stays in the members window).
- All actions relay through events (`ViewMembersRequested`,
  `ChangeAdminRequested`, `LeaveGroupRequested`, `DeleteGroupRequested`) to the
  EXISTING handlers — no duplicated server-call logic. Double submits prevented
  by `SetGroupManagementEnabled` (existing `RunManagementActionAsync` disable
  path now targets the sidebar buttons).

## 7. Icon design
- 18 px vector `Path` geometries (people / key / door-exit), stroke or fill
  bound to `SecondaryButtonForegroundBrush` (theme-aware), round caps/joins,
  Vietnamese tooltips + `AutomationProperties.Name` (keyboard accessible).

## 8. Group Members window changes (E)
- `GroupMembersWindow` constructor gained `viewerRole` parameter (passed from
  `ConversationView` as `_myRole`).
- `GroupMemberRow` gained `CanBeRemoved` (ADMIN viewer AND row role != ADMIN
  AND row username != viewer) and `RemoveVisibility`.
- Trash icon (red #D32F2F, 14 px) at the FAR RIGHT (new column 4) of eligible
  MEMBER rows only; ADMIN row and own row never show it.
- `RemoveMemberButton_Click`: Vietnamese confirmation → existing
  `RemoveGroupMemberAsync` (`groups.remove_member`) → refresh list →
  `MembersChanged` (host refreshes count/sidebar). Errors mapped to Vietnamese.
- "Thêm thành viên" button unchanged, bottom-right, available to all members.

## 9. Role-based visibility (F)
- ADMIN: all four sidebar actions. MEMBER: Xem thành viên + Rời nhóm only.
- Re-gated live: `HandleGroupMembershipChanged(eventType, newRole)` updates
  `_myRole` on `role_changed` and re-applies `ShowGroupManagement` — after
  transferring ownership the former ADMIN immediately loses Đổi Admin / Xóa
  nhóm.

## 10. PRIVATE safety (G)
- `ShowGroupManagement(false, …)` collapses the whole section for private
  chats; `MemberCountText` collapsed; sidebar scrolling (star-row host +
  inner ScrollViewer) untouched; existing TÙY CHỌN CUỘC TRÒ CHUYỆN section
  (Block/Delete) unchanged.

## 11. Build result
- `dotnet build src\Chat.Client.Wpf\Chat.Client.Wpf.csproj -c Debug --nologo`
  → **Build succeeded, 0 Warning(s), 0 Error(s)**.
- `dotnet build ChatApp.sln -c Debug --nologo` → **Build succeeded,
  10 Warning(s), 0 Error(s)** — all warnings are pre-existing NU1900 NuGet
  index noise (no network), verified by inspection.
- Running `Chat.Server`/`Chat.Client.Wpf` processes were stopped before
  building (DLL lock prevention).

## 12. GUI NOT VERIFIED
The user will perform manual GUI testing. No GUI verification is claimed.

## 13. Risks / notes
- `ChatWindow.xaml.cs` had pre-existing uncommitted single-admin changes
  (`ShowConversation` myRole parameter, `RenderGroupEventNotification`,
  `MembersChanged` wiring) that the current build depends on; they were
  included in commit `7d7eab2` (56 insertions / 3 deletions — the redesign
  delta plus those required lines).
- `RefreshMemberCountAsync` issues one `groups.members` request per
  membership event per open conversation — same endpoint the members window
  already uses; no new server surface.
- `PromptForUsername` in `ConversationView.xaml.cs` is now unused by the
  remove flow (removal moved into the members window) but remains for
  compatibility; it can be removed in a later cleanup.
- Unrelated modified files (ChatApp.sln, SearchWindow.xaml,
  EfUserProfileRepository.cs, server/test files from the single-admin task,
  temp_*.sql, logs, exports) were left unstaged.

## 14. Commit hashes
| Commit | File |
|---|---|
| `232260d` | `src/Chat.Client.Wpf/ConversationView.xaml` |
| `403095c` | `src/Chat.Client.Wpf/ConversationSidebar.xaml` |
| `3d8a623` | `src/Chat.Client.Wpf/ConversationSidebar.xaml.cs` |
| `851b3c1` | `src/Chat.Client.Wpf/ConversationView.xaml.cs` |
| `0299190` | `src/Chat.Client.Wpf/GroupMembersWindow.xaml` |
| `4863a22` | `src/Chat.Client.Wpf/GroupMembersWindow.xaml.cs` |
| `7d7eab2` | `src/Chat.Client.Wpf/ChatWindow.xaml.cs` |
| (this commit) | `AgentReport/GROUP_CHAT_UI_REDESIGN.md` |

## 15. Scope confirmation
UI-only change. No server authorization, protocol contract, DB schema or
ownership logic modified. No merge, no push. Full regression not run (per task
instruction).
