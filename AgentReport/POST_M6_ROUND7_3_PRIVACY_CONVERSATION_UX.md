# POST-M6 ROUND 7.3 — PRIVACY & CONVERSATION UX REPORT

## 1. Scope

Round 7.3 (fast development) implemented exactly four requirements:

| Requirement | Title | Priority |
|---|---|---|
| R7.3-01 | Protect login usernames from disclosure | P0 |
| R7.3-02 | Make chat notifications clearly readable (BOLD) | P1 |
| R7.3-03 | Block/Unblock button with blocked-state awareness | P1 |
| R7.3-04 | Delete conversation confirmation text | P1 |

Explicit non-goals honored: no reimplementation of the conversation hide
feature (only confirmation text updated), no protocol/contract changes,
no E2EE/MLS/mobile/web, no database schema changes.

## 2. Initial state

- Branch: `debug`
- Initial HEAD: `f1d91e3` ("Add delete conversation root cause fix report")
- Working tree: clean (except permanent untracked `build_log.txt`,
  `server-storage/`)
- Baseline tests: 109 client unit tests, 49 protocol tests passing.

## 3. Final state

- Branch: `debug`
- Final HEAD: `a67d9e2`
- Working tree: clean (except permanent untracked `build_log.txt`,
  `server-storage/`)

## 4. Files changed (13)

1. `src/Chat.Client.Wpf/ChatWindow.xaml.cs`
2. `src/Chat.Client.Wpf/SearchWindow.xaml.cs`
3. `src/Chat.Client.Wpf/PrivateChatWindow.xaml.cs`
4. `src/Chat.Client.Wpf/ConversationListWindow.xaml.cs`
5. `src/Chat.Client.Wpf/BlockedListWindow.xaml.cs`
6. `src/Chat.Client.Wpf/BlockedListWindow.xaml`
7. `src/Chat.Client.Wpf/GroupMembersWindow.xaml.cs`
8. `src/Chat.Client.Wpf/AddGroupMemberWindow.xaml.cs`
9. `src/Chat.Client.Wpf/ConversationView.xaml.cs`
10. `src/Chat.Client.Wpf/ConversationView.xaml`
11. `src/Chat.Client.Wpf/ChatWindow.xaml`
12. `src/Chat.Client.Wpf/ConversationSidebar.xaml.cs`
13. `src/Chat.Client.Wpf/ConversationSidebar.xaml`

## 5. Commits (one file per commit)

| Commit | File | Message |
|---|---|---|
| `3679244` | ChatWindow.xaml.cs | Show display name in private chat titles |
| `cdf2a60` | SearchWindow.xaml.cs | Carry display name from search to chat title |
| `804f168` | PrivateChatWindow.xaml.cs | Use display name in private chat window title |
| `5d50002` | ConversationListWindow.xaml.cs | Pass display name to private chat window |
| `6844b3b` | BlockedListWindow.xaml.cs | Hide usernames in blocked list window |
| `4029d78` | BlockedListWindow.xaml | Render display label in blocked list rows |
| `72453fb` | GroupMembersWindow.xaml.cs | Remove usernames from group member details |
| `e9fb76a` | AddGroupMemberWindow.xaml.cs | Use neutral fallback for member display names |
| `9b38298` | ConversationView.xaml.cs | Add unblock flow and hide usernames in dialogs |
| `c6430a1` | ConversationView.xaml | Bold the conversation status line |
| `8ac1aff` | ChatWindow.xaml | Bold sidebar status texts |
| `ca0e1e1` | ConversationSidebar.xaml.cs | Add blocked state to conversation sidebar |
| `a67d9e2` | ConversationSidebar.xaml | Name block button text for state swap |

## 6. R7.3-01 — Protect login usernames from disclosure

### Root cause (chat title)

`ChatWindow.OpenPrivateChat(string username)` built the title as
`$"Trò chuyện với {username}"` using the LOGIN username. The Display
Name was available (`FriendEntry.DisplayName`,
`ConversationListItem.OtherDisplayName`, `UsersSearchItem.DisplayName`)
but never carried to the title.

### Fix

- `OpenPrivateChat(string username, string? displayName = null)` — the
  title now uses the Display Name; `otherUsername: username` is kept
  for routing (Username is never used as a display value but remains
  the identity/routing key — Display Name is never used as a database
  key, authentication identity or authorization key).
- New helper `ChatWindow.ResolveDisplayName(string?)`: returns the
  trimmed Display Name, or the neutral placeholder `"Người dùng"` when
  missing — never the username.
- New `_privateDisplayNames` map filled from `conversations.list`
  (`OtherDisplayName`) so titles resolve correctly even when opened
  from search before the friends list loads.
- `FriendsList_Click` passes `entry.DisplayName`.
- `LoadFriendsAsync` fallback changed from `f.Username` to
  `ResolveDisplayName(f.DisplayName)` ("Người dùng").
- `OpenPrivateChatFromSearch(username, displayName)` and
  `SearchWindow.PrivateChatButton_Click` carry `row.DisplayName`.
- `PrivateChatWindow` gained a `displayName` parameter; its title uses
  Display Name with the `"Người dùng"` fallback.
  `ConversationListWindow.OpenConversation` passes `row.DisplayName`
  (from `OtherDisplayName`).

### Other username-exposure points fixed

- `BlockedListWindow`: rows rendered `{Binding Username}` — now
  `{Binding DisplayLabel}` (Display Name, neutral fallback); avatar
  initial derived from Display Name; confirm/status messages no longer
  interpolate the username.
- `GroupMembersWindow`: `DetailLine` was `"{Username} · Đang hoạt
  động"` — now presence text only; avatar initial derived from
  Display Name.
- `AddGroupMemberWindow`: DisplayName fallback changed from
  `u.Username` to `"(không có tên hiển thị)"`.
- `ConversationView.BlockButton_Click`: confirm dialog and success
  status no longer interpolate `_otherUsername`.

### Already compliant (verified, no change needed)

`SearchWindow` (SearchRow), `FriendListWindow` (FriendRow),
`GroupCreationWindow` (InviteSearchRow / SelectedMemberRow) already
implemented the R7.2-02 DisplayLabel pattern.

### API-level privacy findings (documented, NOT changed)

The following protocol contracts expose `Username` to other clients;
this is protocol-level exposure that cannot be fixed client-side
without a breaking protocol change (out of scope this round):

- `UsersSearchItem(Username, DisplayName, AvatarPath)` — Contracts.cs:111
- `FriendsListItem(Username, DisplayName, AvatarPath)` — Contracts.cs:193
- `ConversationListItem(OtherUsername, OtherDisplayName, ...)` — Contracts.cs:449
- `GroupMemberItem(Username, DisplayName, Role, Online)` — Contracts.cs:676
- `BlocksResult.Blocked` items (Username, DisplayName, AvatarPath)

**Required follow-up** (breaking protocol change, needs approval):
server-side suppression/obfuscation of usernames in cross-user
payloads, or opaque user handles replacing usernames in public
contracts. Until then, full username confidentiality CANNOT be claimed
— only that the WPF client no longer renders usernames.

## 7. R7.3-02 — Bold notifications

- `ConversationView.xaml`: `StatusText` (upload/send/block/delete/
  history status line) → `FontWeight="Bold"`.
- `ChatWindow.xaml`: `FriendsStatusText` and `GroupsStatusText`
  (sidebar status lines) → `FontWeight="Bold"`.
- Message bubbles and global styles untouched.

## 8. R7.3-03 — Block/Unblock button

- `ConversationSidebar`: new `SetBlockedState(bool)` swaps the button
  label between "Chặn người dùng" and "Bỏ chặn" (with matching
  tooltip and automation name); new `UnblockRequested` event;
  `SidebarBlockButton_Click` routes to Block or Unblock based on
  state; new `IsBlocked` property.
- `ConversationView`:
  - New `UnblockButton_Click`: confirmation dialog with the approved
    wording (title "Bỏ chặn người dùng?", message "Bạn có chắc chắn
    muốn bỏ chặn người dùng này?", Yes/No) →
    `_connection.UnblockUserAsync(_otherUsername)` → on success
    `SetBlockedState(false)` + success status; on failure the blocked
    state is KEPT and the error shown.
  - `Configure` resets blocked state and launches
    `RefreshBlockedStateAsync(otherUsername)` which resolves the state
    from `blocks.list` (`ListBlockedUsersAsync`) — non-fatal on error.
  - Block success now calls `SetBlockedState(true)`.
  - Double submits prevented by the existing `SetOptionsEnabled`.

## 9. R7.3-04 — Delete confirmation text

`ConversationView.DeleteConversationButton_Click` confirmation updated
to the approved wording:

- Title: "Xóa cuộc trò chuyện?"
- Message: "Cuộc trò chuyện sẽ được ẩn khỏi danh sách của bạn. Lịch sử
  trò chuyện của người còn lại không bị ảnh hưởng."

**Deviation (documented)**: WPF `MessageBox` cannot custom-label its
buttons, so the standard Yes/No pair is used instead of
"Hủy"/"Xóa cuộc trò chuyện". A custom dialog would be required for
exact button labels; this was not implemented to avoid broadening
scope and to preserve the working hide flow. The hide feature itself
was NOT modified — only the confirmation text.

## 10. Targeted verification during development

- `dotnet build src/Chat.Client.Wpf/Chat.Client.Wpf.csproj
  -p:EnableWindowsTargeting=true` — Build succeeded (after fixing one
  accidentally commented-out method declaration introduced mid-edit;
  caught by the build, fixed, rebuilt clean).

## 11. Full regression (run once, actual results)

| Suite | Command | Result |
|---|---|---|
| Protocol | `dotnet test Tests/UnitTests/Chat.Protocol.Tests/Chat.Protocol.Test.csproj` | 49/49 passed, 0 failed |
| Client unit | `dotnet test Tests/UnitTests/Chat.Client.Tests/Chat.Client.Tests.csproj` | 109/109 passed, 0 failed |
| Server integration | `$env:CHATAPP_TEST_DB='Host=localhost;Port=5432;Database=securechat_test;Username=postgres;Password=nhom9@123_abc'; dotnet test Tests/IntegrationTests/Chat.Server.Tests/Chat.Server.Tests.csproj` | 955/955 passed, 0 failed |
| WPF build | `dotnet build src/Chat.Client.Wpf/Chat.Client.Wpf.csproj -p:EnableWindowsTargeting=true` | Build succeeded, 0 errors |

NU1900 warnings (NuGet vulnerability feed unreachable) are
environmental, pre-existing, and unrelated.

## 12. GUI status

**NOT VERIFIED** — no WPF application was launched and no manual GUI
interaction was performed in this round. All verification is
build + automated tests only. Per round rules, no GUI verification is
claimed.

## 13. Database privacy findings

No database access was added or changed in this round. The Display
Name resolution is purely client-side from existing protocol payloads
(`friends.list_result`, `conversations.list_result`). Usernames remain
the database/authorization identity by design; Display Name is never
used as a key.

## 14. Remaining risks

1. **Protocol-level username exposure** (see §6): all cross-user
   contracts still carry `Username`. Client UI no longer renders it,
   but a protocol inspector or future non-WPF client could read it.
   Follow-up requires a breaking protocol change with approval.
2. **Delete confirmation button labels**: standard Yes/No instead of
   "Hủy"/"Xóa cuộc trò chuyện" (WPF MessageBox limitation, §9).
3. **Blocked-state lookup is eventual**: `Configure` resets to
   "Chặn người dùng" and corrects asynchronously from `blocks.list`;
   a slow/failed lookup briefly shows the default label.
4. **GUI behavior unverified** (§12): button label swap, dialog
   wordings and bold styling need manual WPF verification.
5. `PrivateChatWindow` callers other than the two updated
   (SearchWindow, ConversationListWindow) — none exist in the codebase
   (verified by grep), but the parameter is optional so a future
   caller omitting it gets the "Người dùng" fallback, never a username.

## 15. Per-requirement status

| Requirement | Status |
|---|---|
| R7.3-01 Protect login usernames | **IMPLEMENTED** / AUTOMATED VERIFIED (build + 1113 tests) / GUI **NOT VERIFIED** |
| R7.3-02 Bold notifications | **IMPLEMENTED** / AUTOMATED VERIFIED (build) / GUI **NOT VERIFIED** |
| R7.3-03 Block/Unblock button | **IMPLEMENTED** / AUTOMATED VERIFIED (build + tests) / GUI **NOT VERIFIED** |
| R7.3-04 Delete confirmation text | **IMPLEMENTED** / AUTOMATED VERIFIED (build) / GUI **NOT VERIFIED** (button labels deviate — §9) |

## 16. Conclusion

All four Round 7.3 requirements are implemented with zero test
regressions (1113 automated tests passing across three suites) and a
clean build. The working Delete Conversation functionality from the
previous fix is preserved (its correlation fix and tests are untouched;
only the confirmation text changed). Protocol-level username exposure
is documented as the main remaining risk with a concrete follow-up
path.
