# M7-02 Report: Circular multi-message selection indicators

## Task
M7-02 UI follow-up: the multi-message selection mode lacked a clear visual indicator. Added circular selection indicators (Admin-transfer RadioButton look) beside every eligible message while selection mode is active — WPF UI only.

## Initial state
- Branch: `milestone7`, HEAD at task start: `d0f9519` (after the delete-dialog redesign report).

## Changed files
| File | Change | Commit |
|---|---|---|
| `src/Chat.Client.Wpf/ConversationView.xaml` | +70 / −2 — indicator column in the message row template | `33a7c3a` |
| `src/Chat.Client.Wpf/ConversationView.xaml.cs` | +107 / −14 — `IsSelected` mirror + refreshed `RefreshSelectionVisuals` | `eda8e2f` |

## Implementation approach
- **Indicator control**: a `CheckBox` (independent toggle — deliberately NOT a RadioButton, which would enforce mutual exclusion) with a custom circular `ControlTemplate` copied from the Admin transfer picker's circular RadioButton style (`SuccessorSelectionWindow.xaml`): 20×20 DIP outer `Ellipse` with a neutral `SecondaryTextBrush` border when unselected; blue `AccentBrush` border + solid 10 DIP blue inner dot when checked. Theme resources (`DynamicResource`) keep Light/Dark modes correct.
- **Placement**: the message row's inner `Grid` became a horizontal `StackPanel`: indicator + bubble side by side. The sizing `Border`'s existing `IsOwn` alignment flip places the indicator OUTSIDE the bubble edge automatically (incoming → left of bubble, own → right). `Margin="8,0"` gives the ~8 DIP gap; `VerticalAlignment="Center"` centers it on the bubble. The 20 DIP width is always reserved (no row shift when entering/leaving selection mode).
- **State binding**: `ConversationLine.IsSelected` (new init-only property) is the per-row mirror of the authoritative `_selectedMessageIds` set — no separate selection state. `RefreshSelectionVisuals()` now walks the collection, replaces each line (`with { IsSelected = … }`) so WPF re-renders, then `Items.Refresh()`. Ineligible rows (date separators, SYSTEM notifications, recalled placeholders, Id ≤ 0) always get `IsSelected=false`.
- **Toggle behavior**: unchanged single code path — `MessagesList_PreviewMouseLeftButtonUp` (preview/tunneling) resolves the row under the mouse, toggles the id in `_selectedMessageIds` exactly once, and sets `e.Handled = true`, which swallows the click before it can bubble to the indicator's own toggle logic or the bubble — no double-toggle. Clicking the indicator OR the bubble both route through this one handler.
- **Counter/deletion**: `UpdateSelectionCount()` and the bulk dialog still read `_selectedMessageIds` directly — the counter always matches, and only ids with indicators can enter the deletion request (ineligible rows are filtered in both the toggle handler and the dialog's snapshot).
- **Exit paths**: `ExitSelectionMode()` (Hủy button, dialog cancel, conversation switch via `Configure`) clears the set and calls `RefreshSelectionVisuals()` — with `_selectionMode=false` every row's mirror becomes false, so the indicators' dot disappears; the 20 DIP space stays reserved (no layout jump). Successful deletion exits via the existing `onDeleted: ExitSelectionMode` callback. Failed/cancelled deletion keeps selection mode and the selection intact (unchanged behavior).
- **Preserved**: bubble colors/alignment, reaction badge placement, attachment suppression in selection mode, composer draft + pending attachments, PRIVATE/GROUP, text/attachment messages, deletion permission matrix. No server/protocol/DB/catalog changes.

## Build
- `dotnet build src/Chat.Client.Wpf/Chat.Client.Wpf.csproj -p:EnableWindowsTargeting=true` — **failed at the copy step only (MSB3027/MSB3021)**: `Chat.Client.Wpf.exe` locked by two running clients (PIDs 41100, 34208 from `run-dev.ps1`). **The executable the user tests was NOT updated.**
- Same build with `-p:OutDir=<temp>` — **0 Errors**. Language-service checks on both files: no errors.
- **Action needed**: close the running clients and rebuild (or re-run `run-dev.ps1`) before manual GUI testing.

## GUI verification
**GUI NOT VERIFIED** — no interactive GUI session. Manual checks for the user:
- "Chọn nhiều tin nhắn" → circular indicators appear beside every message (left of incoming bubbles, right of own bubbles), the opening message pre-selected with a blue dot.
- Clicking the circle OR the bubble toggles exactly once (no double-toggle).
- Multiple messages selectable simultaneously; counter matches; Xóa disabled at zero.
- Date separators / system rows / recalled rows show no indicator.
- Hủy (or failed/cancelled deletion) keeps or restores state correctly; switching conversations clears selection.
- Both Light and Dark themes render the circle/dot correctly.

## Commits
| Commit | File |
|---|---|
| `33a7c3a` | `src/Chat.Client.Wpf/ConversationView.xaml` |
| `eda8e2f` | `src/Chat.Client.Wpf/ConversationView.xaml.cs` |

## Remaining risks
- Stale exe until the user rebuilds (locked-file build failure documented above).
- `Items.Refresh()` re-realizes rows on every toggle; with virtualization this is the same cost as the previous implementation — no regression expected, but very long selections could be checked for flicker.
- User's uncommitted edits (`ChatApp.sln`, `MainWindow.xaml`, `EmojiCatalogData.cs`, `FullPickerCrashCheck.csproj`, `CODEBASE_EXPORT*`) remain untouched and unstaged.
