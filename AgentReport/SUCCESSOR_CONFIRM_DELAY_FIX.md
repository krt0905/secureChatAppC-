# Report — Fix delayed Confirm in Change Admin dialog

- **Branch:** `debug` (base: `ab0a435` "Add group permission refresh report")
- **Scope:** Targeted WPF fix in the shared successor picker (`SuccessorSelectionWindow`, used by both "Đổi Admin" and "Chuyển quyền và rời nhóm"). No protocol, schema, server or transport changes.

## Changed files

| Commit | File |
|--------|------|
| `2e27078` | `src/Chat.Client.Wpf/SuccessorSelectionWindow.xaml.cs` |

## Exact cause found

Confirm's `IsEnabled` was set in exactly ONE place: the row-body `MouseLeftButtonDown` handler (`Row_MouseLeftButtonDown`). The radio button in each row is a `RadioButton` (a `ButtonBase`) — when the user clicks the radio directly, `ButtonBase` handles the mouse-down and marks the event **handled** before it can bubble to the row `Grid`, so `Row_MouseLeftButtonDown` never fires.

Consequences, exactly matching the reported screenshot:
- Clicking the **radio** checks it and (via the `IsChecked="{Binding IsSelected, Mode=TwoWay}"` binding) sets the row's `IsSelected` — but **Confirm stayed disabled** because the only code that enabled it never ran.
- The **ListBox row highlight** stayed on whichever row was last clicked via its body (ListBox `SelectedItem` was never touched by the radio path), producing the reported "checked radio and highlighted row are different, Confirm disabled" state.
- The "5–10 seconds" was not a timer or a pending server response — the member list had already loaded. The user kept clicking (row bodies, other rows) until a click happened to land on a row body, which finally enabled Confirm. No loading flag was stuck: `LoadCandidatesAsync` completes before rows exist, and no optional avatar/presence fetch gates the UI.

## Fix

One selection state, one notification path:

- Each `SuccessorCandidateRow` already implemented `INotifyPropertyChanged` for `IsSelected` (driving the radio's TwoWay binding). The window now **subscribes to that event** (`Candidate_SelectionChanged`) when building the candidate list.
- Every selection change — from the radio click, the row-body click, or any future path — flows through this handler synchronously:
  1. clears every other row (`IsSelected = false`) → exactly one successor;
  2. syncs `MembersList.SelectedItem` to the selected row → the highlight always agrees with the checked radio;
  3. sets `ConfirmButton.IsEnabled = true` immediately.
- Deselection events (`IsSelected == false`) are ignored so the radio group's automatic uncheck of the previous row can never disable Confirm while a new row is being selected.
- `Row_MouseLeftButtonDown` now only sets `row.IsSelected = true`; all derived state updates live in the single handler. No reliance on focus changes, `CommandManager.RequerySuggested`, or any timer/server round-trip.

## Behavior preserved

- No selection → Confirm disabled (`IsEnabled="False"` in XAML, reset on load).
- Online and offline ACTIVE MEMBERs are equally eligible (unchanged; the caller is still excluded).
- Confirm submits the **checked** row's `Username` (stable identity, resolved server-side) — never `DisplayName`, never a highlighted-but-unchecked row (`ConfirmButton_Click` reads `FirstOrDefault(c => c.IsSelected)`).
- Confirm disabled during submission is handled by the existing flow: the dialog closes on confirm and `RunManagementActionAsync` disables the management buttons while the transfer call is in flight; on failure the existing Vietnamese error shows and the dialog can be reopened (selection remains valid).
- Server authorization, atomic transfer-and-leave, and the post-transfer role refresh from the previous task are untouched.

## Build

```
dotnet build src/Chat.Client.Wpf/Chat.Client.Wpf.csproj -p:EnableWindowsTargeting=true --nologo -v q -o obj\Debug\buildcheck
```

→ **Build succeeded. 0 Error(s)** (separate output directory used because a running `Chat.Server` instance locks the default output; temp dir removed afterwards).

GUI not verified.
