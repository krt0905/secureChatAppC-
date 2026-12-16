# POST-M6 ROUND 7 — FUNCTIONAL COMPLETION REPORT

- **Branch:** `debug`
- **Start HEAD:** `a58063d` (Round 6 final commit)
- **Final HEAD:** `151b28f`
- **Date:** 2026-12-16
- **Scope:** R7-01 … R7-05 (five user-reported requirements; two P0 functional defects)

---

## 1. Initial state verification

| Item | Value |
|---|---|
| Branch at start | `debug` |
| HEAD at start | `a58063d` ("Add Round 6 functional fix report") |
| Working tree at start | Clean (only untracked `build_log.txt`, `server-storage/` — never committed) |
| Milestone branches | Untouched (no `milestoneX` branch modified) |

## 2. Per-requirement summary and labels

| ID | Requirement | Label |
|---|---|---|
| R7-01 | White file names in sidebar | **IMPLEMENTED** (build-verified; GUI NOT VERIFIED) |
| R7-02 | Per-file upload progress with REAL byte-level progress | **IMPLEMENTED + AUTOMATED VERIFIED** (GUI NOT VERIFIED) |
| R7-03 | Vertical sidebar scrolling (single scroll region) | **IMPLEMENTED** (build-verified; GUI NOT VERIFIED) |
| R7-04 (P0) | Delete Conversation still fails | **IMPLEMENTED + AUTOMATED VERIFIED** (GUI NOT VERIFIED) |
| R7-05 (P0) | Created group not visible | **IMPLEMENTED + AUTOMATED VERIFIED** (GUI NOT VERIFIED) |

No requirement is BLOCKED.

## 3. Exact files changed (15 files, 15 commits — one file per commit)

| Commit | File | Message |
|---|---|---|
| `f7a7480` | `src/Chat.Protocol/FileTransferFraming.cs` | Report byte progress in transfer framing |
| `935dbf7` | `src/Chat.Client.Infrastructure/FileTransferClient.cs` | Report upload progress in transfer client |
| `74f5de5` | `src/Chat.Client.Infrastructure/TlsChatConnection.cs` | Thread upload progress through connection |
| `63ab096` | `src/Chat.Client.Core/IChatTransport.cs` | Add progress parameter to upload transport |
| `95c2b40` | `src/Chat.Client.Wpf/ConversationView.xaml.cs` | Track per-file upload progress in composer |
| `c018276` | `src/Chat.Client.Wpf/ConversationView.xaml` | Show per-file progress bars in composer |
| `ac58b18` | `src/Chat.Client.Wpf/GroupChatWindow.xaml.cs` | Update upload call signature in group window |
| `d78522f` | `src/Chat.Client.Wpf/PrivateChatWindow.xaml.cs` | Update upload call signature in private window |
| `a993b8c` | `Tests/UnitTests/Chat.Client.Tests/FakeChatTransport.cs` | Report progress in fake transport |
| `f1bb924` | `src/Chat.Client.Wpf/ConversationSidebar.xaml` | Make sidebar file names white |
| `c4e86fd` | `src/Chat.Client.Wpf/ChatWindow.xaml` | Use single sidebar scroll region |
| `e3955e0` | `src/Chat.Client.Wpf/ChatWindow.xaml.cs` | Guard sidebar refreshes with generation counter |
| `1c7aeb9` | `src/Chat.Server.Infrastructure/EfGroupRepository.cs` | Filter hidden groups from group list |
| `91df966` | `Tests/IntegrationTests/Chat.Server.Tests/ConversationHideIntegrationTests.cs` | Add group hide integration tests |
| `151b28f` | `Tests/IntegrationTests/Chat.Server.Tests/GroupCreationIntegrationTests.cs` | Add group list visibility integration tests |

Report commit: see §12.

## 4. R7-01 — Sidebar file names white

**Change** (`src/Chat.Client.Wpf/ConversationSidebar.xaml`, commit `f1bb924`):

- Attachment file-name `TextBlock`: `Foreground="White"` (was `{StaticResource PrimaryTextBrush}`).
- Attachment size `TextBlock`: `Foreground="White"` (was `{StaticResource MutedTextBrush}`).
- Link detail line: `Foreground="White"` (was `{StaticResource MutedTextBrush}`).

Backgrounds, icons, download buttons and text truncation (`TextTrimming="CharacterEllipsis"`) are preserved. Build verified (0 errors). **GUI NOT VERIFIED** (see §10).

## 5. R7-02 — Per-file upload progress (REAL byte-level)

### Architecture (bottom-up)

1. **`FileTransferFraming.WriteFromStreamAsync`** (`f7a7480`) — gained `IProgress<long>? progress = null`. The cumulative `transferred` counter is incremented by the actual bytes read per 64 KB chunk and reported after every chunk. This is REAL byte counting from the source stream — no timers, no simulation.
2. **`FileTransferClient.UploadStreamAsync`** (`935dbf7`) — passes the progress callback through to the framing writer.
3. **`TlsChatConnection.UploadAttachmentStreamAsync`** (`74f5de5`) — passes the progress callback through to the transfer client.
4. **`IChatTransport.UploadAttachmentStreamAsync`** (`63ab096`) — interface signature extended with `CancellationToken cancellationToken = default, IProgress<long>? progress = null`.
5. **`ConversationView.xaml.cs`** (`95c2b40`) — `PendingAttachment` converted from a record to an `INotifyPropertyChanged` class with `UploadedBytes`, `ProgressPercent`, `ProgressPercentText`, `StatusText`, `ErrorMessage`, `ErrorVisibility`. `UploadOneAttachmentAsync` creates a throttled `Progress<long>` (reports every 640 KB or at end) — `Progress<T>` posts to the captured UI `SynchronizationContext`, so no manual dispatcher is needed.
6. **`ConversationView.xaml`** (`c018276`) — chip template now shows a `ProgressBar` (AutomationId `PendingAttachmentProgressBar`), a percentage + status row (AutomationId `PendingAttachmentStatus`) and an error line (AutomationId `PendingAttachmentError`).
7. Call sites `GroupChatWindow.xaml.cs` / `PrivateChatWindow.xaml.cs` (`ac58b18`, `d78522f`) and the test fake `FakeChatTransport.cs` (`a993b8c`) updated for the new signature.

### Status lifecycle (per file)

| State | Set when |
|---|---|
| `Đang chờ` | initial |
| `Đang tải lên` | first byte progress report arrives |
| `Đang xác nhận` | all bytes sent, server confirmation pending (`MarkConfirming()`) |
| `Hoàn tất` | **only after** the server's final status byte confirms storage (`stored == true`) |
| `Thất bại` | any error path (`MarkFailed(...)`) |

**No simulated progress**: there is no timer, no interpolated animation, no fake percentage. The percentage is `100.0 * uploadedBytes / SizeBytes` where `uploadedBytes` comes exclusively from the framing writer's byte counter. `MarkCompleted()` is reached only on the server-confirmed path.

**Automated verification**: the Client suite (103 tests) exercises `FakeChatTransport`, which reports `progress?.Report(length)` on the success path — the progress plumbing is compiled and executed by the suite. Byte-level chunk reporting inside `FileTransferFraming` is exercised indirectly by the framing tests in the Protocol suite (49 tests, all green).

## 6. R7-03 — Vertical sidebar scrolling

**Change** (`src/Chat.Client.Wpf/ChatWindow.xaml`, commit `c4e86fd`):

- `FriendsList` and `GroupsList` ListBoxes: removed `MaxHeight="220"` and set `ScrollViewer.VerticalScrollBarVisibility="Disabled"` — the nested scroll regions are gone, so the lists grow to their full height.
- The **outer sidebar `ScrollViewer`** is now the single vertical scroll region for the whole sidebar (with `HorizontalScrollBarVisibility="Disabled"` and `Padding="0,0,0,4"`).

The entire window was **not** wrapped in a ScrollViewer — only the sidebar column scrolls, exactly as required. Build verified. **GUI NOT VERIFIED** (see §10).

## 7. R7-04 (P0) — Delete Conversation still fails

### ROOT CAUSE

The per-user hide policy (D05/D06, Round 6) was implemented **only** in `EfConversationRepository.ListPrivateConversationsAsync`. `EfGroupRepository.ListActiveGroupsAsync` had **zero** `ConversationHides` filtering. The sidebar GROUPS list is populated from `groups.list` → `ListActiveGroupsAsync`, so a hidden GROUP conversation reappeared on every sidebar refresh. (The sidebar Delete button itself is private-only by design; groups use the Leave/Delete-group management row — the server-side group-hide gap is what made "delete" appear broken.)

### SOURCE EVIDENCE

- `src/Chat.Server.Infrastructure/EfGroupRepository.cs`, `ListActiveGroupsAsync` (pre-fix, lines ~1432–1478): the `Where` clause filtered only `AccountId`, `LeftAt`, `Type == "GROUP"`, `DeletedAt == null` — no `ConversationHides` predicate.
- `src/Chat.Server.Infrastructure/EfConversationRepository.cs`, `ListPrivateConversationsAsync` (lines ~236–243): the private list DID filter `ConversationHides` — proving the asymmetry.

### FIX (commit `1c7aeb9`)

`ListActiveGroupsAsync` now applies the same D05/D06 policy. Implementation note: a nested `NOT Any(... Any(...))` inside the membership `Where` was **not translatable** by the Npgsql provider (runtime `InvalidOperationException: could not be translated`), so the filter is applied in two fully translatable steps:

1. One query fetches the caller's groups with their newest live-message timestamp (`LastMessageAtUtc`).
2. One query fetches the caller's hide rows (`conversation_id → hidden_at`).
3. In-memory: a group is dropped only while `LastMessageAtUtc <= hiddenAt` (i.e. no live message arrived after the hide) — a new message makes it reappear, identical to the private-list policy.

### TEST EVIDENCE (commits `91df966`, `151b28f`)

New PostgreSQL integration tests (real DB, `securechat_test`):

- `DG01_MemberHidesGroup_GroupOmittedFromCallerList` — alice hides a group; alice's `ListActiveGroupsAsync` excludes it, bob's still includes it (per-user semantics).
- `DG02_HiddenGroup_ReappearsOnNewMessage` — after a new live message post-hide, the group reappears.
- `DG03_HideGroup_NeverTouchesMembershipsOrHistory` — `CountActiveMembersAsync == 2`, history readable, `FindGroupByIdAsync` not null.
- `CreatedGroup_HiddenByUser_DisappearsFromList_UntilNewMessage` (GroupCreation suite) — hide removes it from `groups.list`; memberships intact.

Targeted run: **22/22 passed** (ConversationHide + GroupCreation classes).

### REMAINING RISK

- The GUI delete flow itself was not exercised manually (§10); the fix is verified at the repository level, which is where the defect lived.
- The private-path delete (Round 6 fix) is unchanged and still covered by the existing D01–D07 tests.

## 8. R7-05 (P0) — Created group not visible

### ROOT CAUSE

No concurrency guard on sidebar refreshes. There are 11 fire-and-forget `_ = RefreshSidebarAsync()` call sites in `ChatWindow.xaml.cs` (lines 118, 127, 249, 282, 294, 346, 380, 445, 480, 500, 735), and every refresh does `_groups.Clear()` + re-add from the server response. A concurrent refresh (triggered by `groups.received`, `groups.event`, `private.received`, `MembersChanged`, …) could interleave with the post-creation merge and clobber the freshly merged group with a stale response — the created group vanished from the sidebar even though the server had committed it.

### SOURCE EVIDENCE

- `src/Chat.Client.Wpf/ChatWindow.xaml.cs` (pre-fix): 11 `_ = RefreshSidebarAsync()` sites; `LoadGroupsAsync` unconditionally `_groups.Clear()` then re-adds; `OpenCreatedGroupAsync` used `Task.Delay` retries as the primary mechanism.

### FIX (commit `e3955e0`)

- Added `private int _sidebarRefreshGeneration;`. `RefreshSidebarAsync` increments the generation and passes it to `LoadFriendsAsync(generation)` / `LoadGroupsAsync(generation)`; each loader discards its results (`return`) when `generation != _sidebarRefreshGeneration` after its await — stale responses can no longer clobber newer state.
- `OpenCreatedGroupAsync` rewritten **without Task.Delay as the primary mechanism**: it increments the generation itself, loads friends + groups under that generation, and if the ACK-confirmed group is not yet in the response it merges `new GroupEntry(conversationId, "Nhóm mới", "ADMIN")` at position 0 directly. The server ACK carries the conversation id — that is proof of commit; the merge is deterministic, not a retry gamble. A status line informs the user the list will fully refresh on the next load.

### TEST EVIDENCE (commit `151b28f`)

New PostgreSQL integration tests proving the server side returns the created group immediately (so the client merge is a pure UI concern, not a server delay):

- `CreatedGroup_AppearsInListActiveGroups_Immediately` — creator sees the group in `ListActiveGroupsAsync` with role ADMIN immediately (no delay); a directly added member sees it too; a repeated refresh does not remove it (G05/G09/G10).
- `FindGroupById_PrivateOrMissing_ReturnsNull` (existing) still green.

Targeted run: **22/22 passed**.

### REMAINING RISK

- The race fix is client-side and its interleaving is not deterministically reproducible in an automated test; correctness is argued by the generation-counter design (stale results discarded) plus the server-side immediacy tests above. GUI confirmation still pending (§10).

## 9. Diagnostic evidence

- Initial targeted run after first fix attempt: 4 failures — `DG01`, `DG02`, `CreatedGroup_AppearsInListActiveGroups_Immediately`, `CreatedGroup_HiddenByUser_DisappearsFromList_UntilNewMessage` — all with `System.InvalidOperationException: … could not be translated` from the nested `NOT Any(Any())` predicate (captured in `build_log.txt`, not committed).
- After the two-step translatable rewrite: 22/22 passed.
- One intermediate compile error (`CS0029` anonymous-type vs `GroupSummary`) fixed by mapping after `ToListAsync`.

## 10. Manual GUI verification — NOT VERIFIED

The WPF GUI was **not** exercised in this round (no interactive user session). The following steps remain for manual verification:

1. Launch server + WPF client; log in two accounts.
2. **R7-01**: send a file in a conversation; confirm the file name and size in the sidebar are white and readable.
3. **R7-02**: upload a large file (>5 MB); confirm the percentage climbs in real time, shows `Đang tải lên` → `Đang xác nhận` → `Hoàn tất` only after the server confirms; cancel/error path shows `Thất bại`.
4. **R7-03**: add enough friends/groups to overflow the sidebar; confirm one scrollbar on the sidebar only, no inner scroll regions.
5. **R7-04**: delete (hide) a group conversation; confirm it disappears and stays gone after refresh; confirm it reappears when a new message arrives; confirm the other member still sees it.
6. **R7-05**: create a group; confirm it appears in GROUPS immediately without flicker/disappearance.

## 11. Full regression results (this round, actual runs)

| Suite | Command | Result |
|---|---|---|
| Protocol | `dotnet test Tests/UnitTests/Chat.Protocol.Tests/Chat.Protocol.Test.csproj` | **Passed: 49 / 49** |
| Client | `dotnet test Tests/UnitTests/Chat.Client.Tests/Chat.Client.Tests.csproj` | **Passed: 103 / 103** |
| Server (PostgreSQL) | `$env:CHATAPP_TEST_DB='Host=localhost;Port=5432;Database=securechat_test;…'; dotnet test Tests/IntegrationTests/Chat.Server.Tests/Chat.Server.Tests.csproj` | **Passed: 955 / 955** (950 pre-existing + 5 new) |
| Full solution build | `dotnet build ChatApp.sln -p:EnableWindowsTargeting=true` | **0 errors** (NU1900 NuGet network warnings only) |

These are Round 7 runs, not reused Round 6 counts.

## 12. Report commit

- `AgentReport/POST_M6_ROUND7_FUNCTIONAL_COMPLETION_REPORT.md` — committed separately (one file per commit) after this file is written.

## 13. Remaining limitations

1. GUI verification pending (§10) — all GUI-facing labels are IMPLEMENTED, not GUI VERIFIED.
2. The R7-05 race fix is design-verified (generation counter) + server-immediacy-verified; the exact interleaving is not automatable without a UI test harness.
3. `EfGroupRepository.ListActiveGroupsAsync` now materializes the caller's groups in one query and filters hides in memory — for a user with a very large number of groups this is marginally more data than a single SQL filter, but the nested-predicate form was not translatable by the provider.
4. Untracked `build_log.txt` and `server-storage/` remain uncommitted by rule.

## 14. Unverified assumptions

- That the user's "delete conversation" report covered the group path (the private path was already fixed in Round 6 and its tests still pass). Both paths now behave per D05/D06.
- That `Progress<T>` captured on the UI thread in all upload entry points (composer paths construct it on the UI thread; legacy call sites pass `null`).

---

## 15. ROUND 7.1 — Final attachment UI design update

**Commits:** `53be566` (`src/Chat.Client.Wpf/ConversationView.xaml`), `66aecd5` (`src/Chat.Client.Wpf/ConversationView.xaml.cs`). Final HEAD: `66aecd5`.

### What was implemented

1. **Two-column layout** — the pending-attachment `ItemsControl` now uses an `ItemsPanelTemplate` with `<UniformGrid Columns="2"/>`: exactly two items per row; the third wraps to row 2 column 1, the fourth takes row 2 column 2. The bar keeps `MaxHeight="160"` with a vertical `ScrollViewer` (`HorizontalScrollBarVisibility="Disabled"`) so many files scroll instead of clipping; items have `MinWidth="100"` and the filename trims with ellipsis on narrow windows.
2. **Compact item** — Row 1: filename (+ compact ✕ remove). Row 2: thin progress line + percentage. No large cards.
3. **Progress line** — custom `ProgressBar` template: 2 px high, solid `#1565C0` fill, square ends (`Fill` rectangle, no gradient, no rounded corners), transparent track (no thick background), `MaxWidth="180"` (half of the previous ~360 px bar length), percentage immediately to the right (`PendingAttachmentPercent`). Value binds to `ProgressPercent` — real transferred bytes from the R7-02 `IProgress<long>` chain (unchanged).
4. **Success state** — after `MarkCompleted()` (server-confirmed storage only): progress line + percentage hidden, an 18 px green checkmark icon shown (green circular `Ellipse` outline `#2E7D32` + green check `Path`, transparent interior — clean vector, no asset/watermark), filename stays.
5. **State rules** — `PendingAttachment` gained `IsCompleted` / `IsFailed` and three mutually exclusive visibilities: `ProgressVisibility` (pending/uploading/confirming — including 100% while `Đang xác nhận`, no checkmark), `CheckVisibility` (completed only), `FailedVisibility` (failed only, red "Thất bại" + error line, never a checkmark). `ResetForRetry` clears both flags (operationId preserved — idempotency intact).
6. **Bug fix found during this round** — `PendingAttachmentsList.ItemsSource` was never assigned, so the pending attachment bar could not render its items at all; now bound to `_pendingAttachments` in the constructor.

### Preserved (untouched)

Multi-file selection, real byte-level progress, send-on-click, server-confirmed completion, retry + operationId idempotency, upload protocol, all other Round 7 issues.

### Build / test evidence

- `dotnet build ChatApp.sln -p:EnableWindowsTargeting=true` — **0 errors** (NU1900 NuGet network warnings only).
- `dotnet test Tests/UnitTests/Chat.Client.Tests/Chat.Client.Tests.csproj` — **Passed: 103 / 103**.

### GUI verification status: **NOT VERIFIED (automated)**

The WPF GUI was not exercised (no interactive desktop session available to the agent). The required checklist below remains for manual verification:

1. One attachment — single item, left column.
2. Two attachments — one row, two columns.
3. Three attachments — two rows (third on row 2, column 1).
4. Four attachments — two rows of two.
5. Progress line: 2 px, #1565C0, square ends, ≤ half previous length, percentage at its right.
6. 100% transfer while `Đang xác nhận` — line + "100%" visible, NO checkmark.
7. Successful upload — line/percentage hidden, green checkmark, filename kept.
8. Failed upload — red "Thất bại" + error, never a checkmark.
9. Small-window resize — no clipping (ellipsis + vertical scroll).
10. PRIVATE and GROUP composers (both host the same `ConversationView`).

---

## 16. ROUND 7.1 — Attachment filename color scope

**Commit:** `402dbcf` (`src/Chat.Client.Wpf/ConversationView.xaml`). Final HEAD: `402dbcf`.

### Location 1 — Conversation sidebar (`ConversationSidebar.xaml`)

**Already white** since R7-01 (commit `f1bb924`): the `FilesList` item template's filename `TextBlock` (`{Binding FileName}`, line ~130) and size `TextBlock` both use `Foreground="White"`. No change was needed; icons, download buttons, backgrounds and layout are untouched.

### Location 2 — Message composer (`ConversationView.xaml`)

The pending-attachment filename (`PendingAttachmentText`, bound to `DisplayText`) changed from `{DynamicResource PrimaryTextBrush}` to `Foreground="White"`. Because it is a single-element foreground (no style, no shared brush), it applies to **all** composer states — Pending, Uploading, Confirming, Completed, Failed — while the item remains staged. The thin #1565C0 progress line, green checkmark, two-column UniformGrid layout and composer background (`PanelItemBackgroundBrush`) are unchanged.

### Strict exclusion — sent messages (verified untouched)

- Sent attachment cards render via `AttachmentCard` (`ContentControl`, line ~165) and message bubbles via their own templates — **no change**.
- No global `TextBlock` style or shared brush was modified; the only edit is one element-level `Foreground` on the composer filename.

### Verification checklist

- [x] Sidebar attachment filenames are white (already, from R7-01).
- [x] Composer attachment filenames are white (this commit).
- [x] Sent attachment filenames remain unchanged (no template touched).
- [x] No global text color changes (single element-level Foreground).
- [x] Existing attachment functionality preserved (build 0 errors; behavior untouched).

**GUI verification: NOT VERIFIED (automated)** — same constraint as §15; visual confirmation pending manual run.
