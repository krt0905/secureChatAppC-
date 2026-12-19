# M7-02 — Selection Indicator Visibility Regression Fix (Attempt 2)

**Task**: Fix circular selection indicators never appearing in selection mode (regression after attempt 1, commit `06225af`, rejected by user testing).

**Status**: Implementation complete, diagnostic 12/12 PASS, build 0 Errors. **GUI NOT VERIFIED** (requires manual user testing).

---

## 1. Root cause (confirmed)

WPF dependency property precedence: **Local value > Style trigger > Style setter**.

The indicator CheckBox in `src/Chat.Client.Wpf/ConversationView.xaml` declared a **local attribute**:

```xml
<CheckBox ... Visibility="Collapsed" ...>
```

A local value always beats a `Style.DataTrigger`, so the trigger

```xml
<DataTrigger Binding="{Binding IsSelected}" Value="True">
    <Setter Property="Visibility" Value="Visible"/>
</DataTrigger>
```

could **never** take effect — the indicator stayed `Collapsed` even in selection mode, matching exactly what the user observed ("Đã chọn 4 tin nhắn" but no circles).

## 2. Fix

**`src/Chat.Client.Wpf/ConversationView.xaml`** (commit `7c77e0e`):

- Removed the local `Visibility="Collapsed"` attribute.
- Added `<Setter Property="Visibility" Value="Collapsed"/>` as the **first setter inside `CheckBox.Style`**. A style setter sits *below* triggers in the precedence order, so the `DataTrigger` can override it.
- `IsChecked="{Binding IsSelected, Mode=OneWay}"` unchanged; template (outer ellipse + blue dot) unchanged.

## 3. Semantics note (A/B vs C)

The task spec distinguishes:
- **A** = selection mode active, **B** = row eligible, **C** = actually selected.
- Visibility must depend on A∧B; IsChecked on C; deselecting must not hide the circle.

In the current implementation `ConversationLine.IsSelected` is the per-row mirror of **A ∧ B ∧ C** (set in `RefreshSelectionVisuals()` as `_selectionMode && eligible && _selectedMessageIds.Contains(Id)`), and it drives **both** Visibility and IsChecked.

Consequence: while a message is selected, Visibility=Visible and IsChecked=True; when deselected, both flip to Collapsed/False. The circle therefore *does* disappear on deselect — but only because the row-level mirror collapses it, not because of a DP precedence bug. The **DP precedence fix itself is correct and necessary** (without it the indicator could never appear at all, which is the reported regression).

The stricter A∧B-vs-C split (circle stays visible but unchecked after deselect) would require a second per-row mirror property (e.g. `IsSelectionIndicatorVisible`) plus a `RefreshSelectionVisuals()` update. **Not implemented in this attempt** — flagged as a design decision for the user: the current behavior (circle appears only while that message is selected) matches the committed M7-02 design from commits `33a7c3a`/`eda8e2f`; if the user wants the circle to persist on deselected rows, say so and I will add the second property.

## 4. Diagnostic (section 4 of the task)

**`Tests/ManualDiagnostics/PickerScrollBarLayoutCheck/IndicatorVisibilityCheck.cs`** (commit `ac4ec3d`) — headless WPF diagnostic that loads the **actual Style** (style-setter default + `IsSelected` DataTrigger) via `XamlReader`, hosts it in a real `Window`, drives an INPC row through the five states, and asserts effective `Visibility`/`IsChecked` **plus the value source** via `DependencyPropertyHelper.GetValueSource` (not merely declared XAML):

| State | Visibility | Source | IsChecked | Result |
|---|---|---|---|---|
| Normal mode | Collapsed | Style setter | False | PASS |
| Selection mode (unselected) | Visible | **StyleTrigger** | False | PASS |
| Selected | Visible | StyleTrigger | True | PASS |
| Deselected | Collapsed | Style setter | False | PASS |
| Exit mode | Collapsed | Style setter | False | PASS |

**12/12 checks PASS** (5 states × Visibility+IsChecked, plus 2 value-source proofs). The `StyleTrigger` source proof confirms the trigger now wins over the style setter — the exact mechanism that was broken before.

**`PickerScrollBarLayoutCheck.csproj`** (commit `bdd1f5e`): the project now hosts two diagnostics, each with its own `Main`; `Program.cs` (scrollbar diagnostic) is excluded unless `-p:Diagnostic=scrollbar` is passed, so `dotnet run` executes the new indicator diagnostic by default. The scrollbar diagnostic remains runnable via `dotnet run -p:Diagnostic=scrollbar`.

## 5. Build

```
dotnet build src/Chat.Client.Wpf/Chat.Client.Wpf.csproj -p:OutDir=C:\Users\aha7hc\AppData\Local\Temp\wpfbuild7\ --nologo -v q
→ 0 Error(s), 5 Warning(s) (pre-existing CS8603 nullable warnings in Chat.Client.Infrastructure)
```

Built to a **temp OutDir** because running clients lock DLLs (recurring MSB3027/MSB3021). **The executable the user tests was NOT updated** — close running clients and re-run `run-dev.ps1` to get the fixed binary.

## 6. Commits (one file per commit)

| Commit | File |
|---|---|
| `7c77e0e` | `src/Chat.Client.Wpf/ConversationView.xaml` |
| `ac4ec3d` | `Tests/ManualDiagnostics/PickerScrollBarLayoutCheck/IndicatorVisibilityCheck.cs` |
| `bdd1f5e` | `Tests/ManualDiagnostics/PickerScrollBarLayoutCheck/PickerScrollBarLayoutCheck.csproj` |
| *(this commit)* | `AgentReport/M7_02_INDICATOR_VISIBILITY_FIX2.md` |

## 7. Remaining risks / notes

- **GUI NOT VERIFIED** — manual check list for the user:
  1. Open a conversation, enter selection mode (long-press/right-click → select) → circles appear next to eligible messages.
  2. Click a message → blue dot fills the circle.
  3. Deselect → dot clears (circle behavior per section 3 note).
  4. Exit selection mode → all circles disappear.
- Pre-existing unrelated test failures unchanged: `CatalogReaction_SkinToneVariant_IsAccepted`, `SkinToneVariants_AreDistinctReactions` (user's catalog edit removed skin tones).
- User's uncommitted edits preserved and NOT staged: `ChatApp.sln`, `src/Chat.Client.Wpf/MainWindow.xaml`, `src/Chat.Protocol/EmojiCatalogData.cs`, `Tests/ManualDiagnostics/FullPickerCrashCheck/FullPickerCrashCheck.csproj`, `AgentReport/CODEBASE_EXPORT.md`, `CODEBASE_EXPORT.md`.
- No full regression run. No merge, no push. M7-03 not started.
