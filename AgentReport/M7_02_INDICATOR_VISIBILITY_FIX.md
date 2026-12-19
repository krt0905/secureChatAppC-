# M7-02 Report: Fix selection indicator visibility

## Task
M7-02 bug fix: circular message selection indicators were visible in NORMAL chat mode (no selection mode active). They must appear only when multi-message selection mode is active AND the row is eligible.

## Initial state
- Branch: `milestone7`, HEAD at task start: `9cc076d`.

## Exact root cause
In `src/Chat.Client.Wpf/ConversationView.xaml`, the indicator `CheckBox`'s `Style.Triggers` contained an **inverted DataTrigger**:

```xml
<DataTrigger Binding="{Binding IsSelected}" Value="False">
    <Setter Property="Visibility" Value="Visible"/>
</DataTrigger>
```

The CheckBox had **no default Visibility setter**, so WPF's default (`Visible`) applied to every row whose `IsSelected` was false — i.e. every unselected row, in every mode, including normal chat. The trigger made things worse, not better: it forced `Visible` exactly when the indicator should be hidden. (The intent had been "show when not selected, in selection mode", but no selection-mode condition existed in the binding, and the default state was never Collapsed.)

The state plumbing itself was already correct: `ConversationLine.IsSelected` is the per-row mirror maintained by `RefreshSelectionVisuals()` as **(selection mode active AND row eligible)** — ineligible rows (date separators, SYSTEM notifications, recalled placeholders, Id ≤ 0) always get `IsSelected=false`. So the fix only needed the trigger direction and the default state corrected; no second selection-mode flag was created.

## Fix (commit `06225af`, `src/Chat.Client.Wpf/ConversationView.xaml`, +18/−4)
1. **Default `Visibility="Collapsed"`** on the CheckBox (attribute + no style setter needed) — normal chat mode shows nothing and reserves no layout space (requirement 1 & 5; `Collapsed`, not `Hidden`).
2. **Trigger direction corrected**: `DataTrigger Binding="{Binding IsSelected}" Value="True"` → `Visibility=Visible`. Since `IsSelected` already encodes BOTH conditions (selection mode active + eligibility), the indicator appears beside eligible rows only while selection mode is active (requirement 4).
3. Right-click alone never touches `IsSelected` (the popup path doesn't call `RefreshSelectionVisuals` with selection mode off) — indicators stay collapsed (requirement 2). Only "Chọn nhiều tin nhắn" → `EnterSelectionMode` → `RefreshSelectionVisuals` flips rows to `IsSelected=true` (requirement 3).
4. Exit paths unchanged and already correct: `ExitSelectionMode()` (Hủy, dialog cancel, conversation switch via `Configure`) sets `_selectionMode=false`, clears `_selectedMessageIds`, and calls `RefreshSelectionVisuals()` — every row's mirror becomes false → all indicators collapse immediately (requirement 6). Successful deletion exits via the existing `onDeleted: ExitSelectionMode` callback.
5. Newly loaded history and incoming live messages get fresh `ConversationLine` objects with `IsSelected=false`; the next `RefreshSelectionVisuals()` (any toggle) re-mirrors them — they respect the current selection mode (requirement 7).

## Preserved (untouched)
Circular indicator design + blue dot, multi-select behavior, "Đã chọn N tin nhắn" counter, deletion permissions/logic, reaction functionality, server/protocol/DB.

## Build
- `dotnet build src/Chat.Client.Wpf/Chat.Client.Wpf.csproj -p:EnableWindowsTargeting=true` — **failed at the copy step only (MSB3027/MSB3021)**: exe locked by two running clients (PIDs 51444, 36592 from `run-dev.ps1`). **The executable the user tests was NOT updated.**
- Same build with `-p:OutDir=<temp>` — **0 Errors**. Language-service check: no errors.
- **Action needed**: close the running clients and rebuild (or re-run `run-dev.ps1`) before manual GUI testing.

## GUI verification
**GUI NOT VERIFIED** — no interactive GUI session. Manual checks for the user:
- Normal chat mode: NO circles beside any message, bubble alignment unchanged (no reserved gap).
- Right-click a message (popup open/closed): still no indicators.
- "Chọn nhiều tin nhắn": circles appear beside eligible messages; opening message pre-selected (blue dot).
- Hủy / successful deletion / conversation switch: circles disappear immediately.
- Light + Dark themes unchanged.

## Commits
| Commit | File |
|---|---|
| `06225af` | `src/Chat.Client.Wpf/ConversationView.xaml` |

## Remaining risks
- Stale exe until the user rebuilds (locked-file build failure documented above).
- With `Collapsed` as the default, rows no longer reserve the 20 DIP indicator slot in normal mode — entering selection mode now shifts bubbles by ~36 DIP (indicator + margins). This matches requirement 5 ("must not occupy any layout space") and the previous no-shift behavior was the unintended bug's side effect.
- User's uncommitted edits (`ChatApp.sln`, `MainWindow.xaml`, `EmojiCatalogData.cs`, `FullPickerCrashCheck.csproj`, `CODEBASE_EXPORT*`) remain untouched and unstaged.
