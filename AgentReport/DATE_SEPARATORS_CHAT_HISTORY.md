# Report — Date Separators in Chat History

- **Branch:** `debug` (base: `ba25fdb` "Add group history policy C and ban report")
- **Scope:** Presentation-only date separators in the chat timeline, identical for PRIVATE and GROUP conversations. No server, protocol, database, history-access, deletion-boundary or ordering changes.

## Changed files (one commit each)

| Commit | File |
|--------|------|
| `6d21acb` | `src/Chat.Client.Wpf/ConversationView.xaml.cs` |
| `b191a37` | `src/Chat.Client.Wpf/ConversationView.xaml` |

`ConversationView` is the single active view for BOTH private and group chats (hosted inline by `ChatWindow`), so one change covers both modes.

## Implementation

- **Row model:** `ConversationLine` gained `CreatedUtc` (the stored UTC timestamp), `LocalDate` (the display-zone calendar day) and `IsDateSeparator`. Separator rows carry `Id = 0` (never a real message id), never enter `_knownMessageIds` (dedup set), never reach `_sidebar.Populate` (they are inserted after the sidebar call in live paths; in `MergeHistoryPage` the sidebar is populated from `_messages` but the sidebar only consumes `IsAttachment`/TEXT rows — separator rows have `IsAttachment = false` and empty text, so no gallery/file/link extraction occurs), never match `Sidebar_ImagePreviewRequested`'s id lookup, and fail the `line.IsAttachment` check in `MessagesList_MouseDoubleClick` (no download actions).
- **XAML:** a new `DataTrigger` on `IsDateSeparator` in the existing `ContentControl` style renders a centered, muted (`#9E9E9E`, 11px, semi-bold) label with no bubble. The existing centered gray system-event style (`IsSystem` trigger, `#808080`) is unchanged. `AutomationId=ConversationDateSeparator`.
- **Label rule:** "Hôm nay" for the current local day, otherwise `dd/MM/yyyy` (e.g. "17/12/2026"). No "Hôm qua" label. Formatted at row-construction time and re-stamped on rollover (below).

## Time-zone source

The existing message timestamps render via `DateTimeOffset.ToLocalTime().ToString("HH:mm")` — the **local system time zone**. Date grouping uses the exact same conversion: `Created.ToLocalTime().Date` for history rows, `DateTimeOffset.Now.ToLocalTime().Date` for live/own-sent rows (the same source the live `HH:mm` headers already use). No UTC-date grouping.

## Insertion points

1. **Initial load / reopening** (`MergeHistoryPage`, newer page): each inserted row checks the previous rendered item's `LocalDate`; a label is inserted directly above the first item of each day. An empty history produces no label. A `NormalizeDateSeparators()` rebuild pass guarantees exactly one label per day even when out-of-order rows (older-than-live reload rows) shift a day boundary.
2. **Older-history pagination** (`MergeHistoryPage`, older page): rows are prepended at index 0 exactly as before (no scroll reset — the existing behavior of growing the list at the top is preserved), then `NormalizeDateSeparators()` merges an overlapping first-visible-day into its existing label (no duplicate) and labels each new day the page introduced. Pagination cursor (`_oldestMessageId`), `HasMore` handling and the history button logic are untouched — separator rows have `Id = 0` and are excluded from the `page.Min(m => m.Id)` cursor computation (computed from the server page, not `_messages`).
3. **Live updates** (`HandleLiveMessage`, `HandleOwnSentMessage`): before scrolling, `InsertSeparatorIfNeeded` reuses the existing label when the last rendered item is already that day and adds a new label only when the timeline gains an item from a different day (or the list was empty).
4. **Midnight rollover:** a 30 s background `DispatcherTimer` calls `RefreshDateSeparatorLabels()`, which re-stamps every separator label against the current local day — the previous "Hôm nay" becomes its formatted date and the row starting the new day becomes "Hôm nay", even with no incoming message. Additionally, the hosting `Window`'s `Activated` event and `SystemEvents.PowerModeChanged` (Resume) trigger the same refresh, covering a machine suspended across midnight; the refresh is a cheap no-op unless the local day actually changed.

## Guard rails (unchanged behavior)

- No separator is ever stored as a message or sent to the server.
- Sender names and message times are unchanged (`HeaderText` logic untouched; own-sent header now uses the same `ownCreated` value it already displayed).
- Oldest-to-newest order and the id-based tie-breaker in the chronological insert are unchanged.
- Unread counts live in the sidebar/host and are unaffected (separators never reach them).
- Attachment galleries: `BuildGalleryLines` (background sweep) never creates separators; `ConversationSidebar.Populate` ignores separator rows (not attachments, no URLs in an empty-text row).

## Build

```
dotnet build src/Chat.Client.Wpf/Chat.Client.Wpf.csproj -p:EnableWindowsTargeting=true --nologo -v q
```

First attempt: 1 error (CS0246 `PowerModeChangedEventArgs` — missing `Microsoft.Win32` using). Fixed by adding `using Microsoft.Win32;`. Final result: **Build succeeded. 0 Warning(s), 0 Error(s)**.

Build passed; GUI not verified.
