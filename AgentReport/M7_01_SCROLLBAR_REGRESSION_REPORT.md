# M7-01 Report: Fix scrollbar regression (orientation-specific thin styles)

## Task
M7-01 follow-up: the scrollbar implementation in commit `0b835e5` was REJECTED after manual GUI testing — the vertical scrollbar stayed thick, and the horizontal tab-strip scrollbar disappeared entirely. This report covers the investigation, the corrected implementation, the layout diagnostic, and verification.

## Changed files
| File | Change | Commit |
|---|---|---|
| `src/Chat.Client.Wpf/EmojiPickerScrollBarStyles.cs` | NEW (+132) — orientation-specific style pair + applier | `226ea79` |
| `src/Chat.Client.Wpf/ConversationView.xaml.cs` | +24 / −63 — replaced the broken single style with the new applier | `4472892` |
| `Tests/ManualDiagnostics/PickerScrollBarLayoutCheck/Program.cs` | NEW (+227) — headless WPF layout diagnostic | `9f4116f` |
| `Tests/ManualDiagnostics/PickerScrollBarLayoutCheck/PickerScrollBarLayoutCheck.csproj` | NEW (+15) — diagnostic project | `1f3ff91` |

## Exact root cause (confirmed from code + diagnostic)
The single style in `CreateThinScrollBarStyle()` (commit `0b835e5`) had **two fatal defects**:

1. **`Width=4` applied to EVERY ScrollBar regardless of orientation.** The horizontal tab-strip scrollbar was squeezed to a 4 DIP *wide* sliver instead of a 4 DIP *tall* bar. There was no `Height` setter and no orientation trigger at all.
2. **The Track was hard-coded vertical**: `IsDirectionReversed='True'` with no `Orientation` binding or trigger. Inside a horizontal ScrollBar, the Track stayed vertical → zero usable horizontal thumb → the bar rendered nothing and could not be dragged. Combined with defect 1, the horizontal scrollbar visually disappeared.

Additionally, the implicit style was attached via `pickerPanel.Resources.Add(typeof(ScrollBar), …)`, which cannot distinguish the tab strip's horizontal bar from the grid's vertical bar — an implicit keyed style applies one template to both.

## Corrected implementation
New `EmojiPickerScrollBarStyles` (static class, `src/Chat.Client.Wpf/EmojiPickerScrollBarStyles.cs`):

- **`CreateVertical()`**: `Width=4`, `MinWidth=4`, Track `Orientation='Vertical'`, `IsDirectionReversed='True'`, `PageUpCommand`/`PageDownCommand` repeat buttons (opacity 0, no arrows).
- **`CreateHorizontal()`**: `Height=4`, `MinHeight=4`, Track `Orientation='Horizontal'`, `IsDirectionReversed='False'`, `PageLeftCommand`/`PageRightCommand` repeat buttons (opacity 0, no arrows).
- **Shared thumb**: `Border CornerRadius=2`, `#C4C9D0` normal → `#9AA2AC` hover → `#8A929C` dragging; transparent track.
- **`Apply(root, vertical, horizontal)`**: walks the visual tree and assigns the matching style to each realized `ScrollBar` by its `Orientation`. Called from the picker panel's `Loaded` event (internal ScrollViewer ScrollBars exist after template realization). This replaces the implicit-resources approach and guarantees each bar gets the correct template.

`ConversationView.xaml.cs`: `CreateThinScrollBarStyle()` deleted; the picker now creates both styles once and applies them on `panel.Loaded`. Global app scrollbar styles remain untouched.

## Layout diagnostic (real WPF layout, not just a build)
`Tests/ManualDiagnostics/PickerScrollBarLayoutCheck` instantiates the REAL styles, hosts a vertical-overflow ScrollViewer (emoji-grid shape) and a horizontal-overflow ScrollViewer (tab-strip shape: 12 × 60 DIP tabs in a 288 DIP viewport), runs actual layout, and asserts:

```
OK: both orientation styles parsed
PASS: vertical scrollbar realized in tree
PASS: horizontal scrollbar realized in tree
  vertical ActualWidth = 4
PASS: vertical scrollbar ActualWidth is 4 DIP
PASS: vertical Track orientation matches scrollbar orientation
  horizontal ActualHeight = 4
PASS: horizontal scrollbar ActualHeight is 4 DIP
PASS: horizontal Track orientation matches scrollbar orientation
PASS: horizontal scrollbar has nonzero usable track width
  horizontal visibility = Visible, scrollableWidth = 456
PASS: horizontal scrollbar visible when tabs overflow
PASS: tab strip has measurable horizontal overflow
  horizontalOffset = 456 of 456
PASS: horizontal scrollbar can reach the final category
LAYOUT DIAGNOSTIC PASSED
```

All 11 checks pass. Note: the diagnostic initially reported 4 failures — that was a harness bug (it grabbed the vertical host's *disabled* horizontal bar first), fixed by collecting scrollbars per host; the styles themselves were correct.

## Build result
- `dotnet build src/Chat.Client.Wpf/Chat.Client.Wpf.csproj -p:EnableWindowsTargeting=true` — **FAILED at the copy step only (MSB3027/MSB3021)**: `Chat.Client.Wpf.exe` is locked by a running client (PID 46708, launched via `run-dev.ps1`). **The executable the user tests was NOT updated.**
- Same build with `-p:OutDir=<temp>` — **0 Errors** (5 pre-existing CS8603 warnings in `Chat.Client.Infrastructure`, unrelated).
- **Action needed from the user**: close the running clients, re-run `dotnet build` (or `run-dev.ps1`), then re-test.

## GUI verification
**GUI NOT VERIFIED** by the agent (no interactive GUI session). The layout diagnostic verifies geometry/orientation/visibility/reachability with real WPF layout, but the user must confirm visually:
- Vertical grid scrollbar is 4 DIP wide, rounded thumb, no arrows.
- Horizontal scrollbar is visible directly below the category tabs, 4 DIP tall.
- Dragging it reaches all tabs including "Cờ".

## Strict scope respected
Unchanged: 9-column layout, 32×32 tiles, 24×24 images, category filtering, search behavior, emoji catalog, Twemoji assets, reaction logic, server/protocol/database. User's uncommitted edits (`EmojiCatalogData.cs`, `MainWindow.xaml`, `FullPickerCrashCheck.csproj`, `ChatApp.sln`, `CODEBASE_EXPORT*`) remain untouched and unstaged.

## Commits
| Commit | File |
|---|---|
| `226ea79` | `src/Chat.Client.Wpf/EmojiPickerScrollBarStyles.cs` |
| `4472892` | `src/Chat.Client.Wpf/ConversationView.xaml.cs` |
| `9f4116f` | `Tests/ManualDiagnostics/PickerScrollBarLayoutCheck/Program.cs` |
| `1f3ff91` | `Tests/ManualDiagnostics/PickerScrollBarLayoutCheck/PickerScrollBarLayoutCheck.csproj` |

## Remaining risks
- The exe the user tests is stale until the running clients are closed and the project is rebuilt (locked-file build failure documented above).
- `XamlReader.Parse` styles are created lazily; malformed XAML would throw at picker open, not at build. The diagnostic parses both styles at startup, which covers this.
- Pre-existing skin-tone test failures remain unrelated (user's catalog edit).
