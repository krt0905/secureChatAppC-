# POST-M6 ROUND 7.2 — RIGHT SIDEBAR SCROLLING & USERNAME PRIVACY

- **Branch:** `debug`
- **Initial HEAD:** `43acd13` ("Document attachment filename color scope")
- **Final HEAD:** `6479b81`
- **Date:** 2026-12-16
- **Mode:** targeted fixes; no full regression (per round instructions)

---

## 1. R7.2-01 — Right sidebar scrolling

### Root cause

`ConversationView.xaml` hosted the right sidebar (`SidebarHost` Border) inside a **vertical `StackPanel`** (Grid.Column="1"). A StackPanel gives its children **unbounded height**, so the 220 px-wide `SidebarHost` Border grew to its content's full height instead of being constrained by the window. `ConversationSidebar.xaml` already had a correct `ScrollViewer` (Grid.Row="1", `VerticalScrollBarVisibility="Auto"`, `HorizontalScrollBarVisibility="Disabled"`) — but its `*` row can only constrain when the host has a bounded height. Result: with many images/files/links the sidebar simply extended past the window and the inner scrollbar never activated.

The "misplaced scrollbar" the user saw was the **pending-attachment bar in the composer** (`MaxHeight="160"` + `ScrollViewer` added in R7.1) — a vertical scrollbar in the composer region, not the sidebar.

### Exact scrolling changes (commit `7eb3379`, `src/Chat.Client.Wpf/ConversationView.xaml`)

1. **Right sidebar column**: `StackPanel` → `Grid` with two rows (`Auto` for the toggle button, `*` for `SidebarHost`). `SidebarHost` is now **height-bounded** to the available workspace height, so the sidebar's existing inner `ScrollViewer` activates exactly when content overflows. Mouse-wheel scrolling works (standard ScrollViewer behavior). Width (220), background, colors, image previews, download buttons and link interactions are untouched.
2. **Composer correction**: removed `MaxHeight="160"` and the wrapping `ScrollViewer` from `PendingAttachmentBar`. The bar now takes only the height it needs (two-column UniformGrid preserved). The `MessageTextBox` keeps its own intentional `VerticalScrollBarVisibility="Auto"` for long messages — untouched. Message-history scrolling (`MessagesList`) — untouched.

No nested conflicting ScrollViewers remain: sidebar = one ScrollViewer (its own), composer = none, history = ListBox's own, left nav = its own (R7-03, untouched).

### Scrolling test checklist (SC01–SC12)

Automated: build + client suite green. **GUI: NOT VERIFIED** — SC01–SC12 require a running desktop session (5/30 images, mouse wheel, small window height, etc.) and remain for manual verification.

## 2. R7.2-02 — Hide usernames

### Root cause

The UI treated `Username` as the primary visible label in five places, even though every server response also carries a stable identity and a Display Name:

- `SearchWindow`: row template bound `Username` (primary) + `DisplayName` (secondary); status/confirmation texts interpolated `row.Username`.
- `ProfileWindow`: showed the immutable-username field and title `Hồ sơ: {username}` for OTHER users too.
- `FriendListWindow`: row template bound `Username` + `DisplayName`; remove-confirmation used `row.Username`.
- `AddGroupMemberWindow`: row template bound `Username` + `DisplayName`; add-status used `row.Username`.
- `GroupCreationWindow`: invite search rows and selected-members list bound `Username`; selection status used `username`.

### Exact changes

| File | Commit | Change |
|---|---|---|
| `SearchWindow.xaml` | `614f5ef` | Row shows `DisplayName` only (single line, ellipsis); Username binding removed; list-level `AutomationProperties.Name="Kết quả tìm kiếm người dùng"` (no per-row username). |
| `SearchWindow.xaml.cs` | `373f493` | `SearchRow.Initial` now derives from **DisplayName** (never the username's first letter); added `DisplayLabel` = DisplayName or neutral `"(không có tên hiển thị)"` fallback — **never** the username; friend-request and block status/confirmation texts use `DisplayLabel`. Username kept on the record for internal calls (`SendFriendRequestAsync`, `BlockUserAsync`, `ProfileWindow`). |
| `ProfileWindow.xaml` | `51e12d3` | Username label + box named (`UsernameLabel`/`UsernameBox`) so they can be collapsed. |
| `ProfileWindow.xaml.cs` | `7249612` | For `isOwnProfile: false`: username row **collapsed entirely**; title is neutral `"Hồ sơ người dùng"` then `"Hồ sơ: {DisplayName}"` after load (neutral fallback when empty — never the username). Own profile keeps the existing immutable-username display. Internal calls (`GetProfileAsync`, avatar token) now use a `_username` field instead of reading the (hidden) textbox. |
| `FriendListWindow.xaml` / `.cs` | `5af44cd` / `16d73e3` | Row shows `DisplayLabel` only; `Initial` from DisplayName; remove-confirmation and status use `DisplayLabel`. |
| `AddGroupMemberWindow.xaml` / `.cs` | `61f67f6` / `795f972` | Row shows `DisplayLabel` only; `Initial` from DisplayName; add-status uses `DisplayLabel`; the `groups.add_member` call still uses `row.Username` (stable identity). |
| `GroupCreationWindow.xaml` / `.cs` | `1557fbe` / `6479b81` | Invite rows and selected-members list show `DisplayLabel` only; selection status uses `DisplayLabel`; duplicate/self checks and the create payload still use **Username** (stable identity — Display Name is never used as an ID). |

### Duplicate Display Names & identity (PR05–PR08)

All server calls (friend request, block, profile navigation, group add, group creation) continue to use the **Username** — the stable unique identifier. Display Name is display-only; duplicates are handled naturally because selection/actions bind to the row's `Username` via `Tag="{Binding}"`, never to the rendered text. Empty Display Names render the neutral `"(không có tên hiển thị)"` placeholder — the username is never used as a visible fallback.

## 3. API-level privacy findings (security review)

| Question | Finding |
|---|---|
| Fields returned by `users.search` | `UsersSearchItem(Username, DisplayName, AvatarPath)` — **Username IS still returned to the client** (`src/Chat.Protocol/Contracts.cs` L111; `UserSearchMessageHandler` projects `p.Username`). |
| Fields returned by `users.profile_result` | `UsersProfileResult(Success, ErrorCode, Message, Username, DisplayName, AvatarPath, Bio)` — **Username IS still returned**. |
| Fields displayed | After this round: DisplayName only (plus avatar). Username is rendered nowhere for other users. |
| Is Username required internally? | **Yes** — it is the stable identifier for friend requests, blocking, profile lookup, group add and group creation. AccountId (long) exists server-side (`UserProfileRecord.UserId`) but is NOT exposed in the client contracts. |
| Stable AccountId exists? | Yes, server-side only. Migrating client contracts to AccountId would be a protocol change. |
| Username exposure still possible? | **Yes, at the protocol level** — a client (or anyone inspecting traffic) can read `Username` from `users.search_result` / `users.profile_result` payloads. Hiding the TextBlock is UI-level privacy only. |

**Documented as a separate security task (NOT done here, per scope):** full API-level username confidentiality requires removing `Username` from `UsersSearchItem`/`UsersProfileResult` and migrating all client→server identity calls to `AccountId` — a breaking protocol migration across `Contracts.cs`, all handlers, `TlsChatConnection` and every call site. This round deliberately does not claim API-level privacy is solved.

## 4. Files changed (11 files, 11 commits — one file per commit)

| Commit | File |
|---|---|
| `7eb3379` | `src/Chat.Client.Wpf/ConversationView.xaml` |
| `614f5ef` | `src/Chat.Client.Wpf/SearchWindow.xaml` |
| `373f493` | `src/Chat.Client.Wpf/SearchWindow.xaml.cs` |
| `51e12d3` | `src/Chat.Client.Wpf/ProfileWindow.xaml` |
| `7249612` | `src/Chat.Client.Wpf/ProfileWindow.xaml.cs` |
| `5af44cd` | `src/Chat.Client.Wpf/FriendListWindow.xaml` |
| `16d73e3` | `src/Chat.Client.Wpf/FriendListWindow.xaml.cs` |
| `61f67f6` | `src/Chat.Client.Wpf/AddGroupMemberWindow.xaml` |
| `795f972` | `src/Chat.Client.Wpf/AddGroupMemberWindow.xaml.cs` |
| `1557fbe` | `src/Chat.Client.Wpf/GroupCreationWindow.xaml` |
| `6479b81` | `src/Chat.Client.Wpf/GroupCreationWindow.xaml.cs` |

## 5. Targeted test results & build

- `dotnet build src/Chat.Client.Wpf/Chat.Client.Wpf.csproj -p:EnableWindowsTargeting=true` — **0 errors** (one earlier run failed only because the app was running and locked the exe; resolved by stopping the processes).
- `dotnet test Tests/UnitTests/Chat.Client.Tests/Chat.Client.Tests.csproj` — **Passed: 103 / 103** (targeted suite; no full regression per round instructions).
- No server/protocol changes were made, so server suites were not re-run.

## 6. GUI verification status: **NOT VERIFIED (automated)**

The WPF GUI was not exercised (no interactive desktop session). Remaining manual checks: SC01–SC12 (sidebar scrolling matrix) and PR01–PR12 (search/profile privacy matrix) as listed in the round instructions.

## 7. Remaining limitations

1. **API-level username confidentiality is NOT solved** — see §3; documented as a separate security task.
2. GUI verification pending (§6).
3. `GroupCreationWindow`'s selected-members list shows DisplayLabel; two members with identical display names are visually indistinguishable there (the underlying selection remains correct and distinct by Username). A future UX task could add a disambiguator without exposing the username.
4. Untracked `build_log.txt` / `server-storage/` remain uncommitted by rule.
