# M7-02 Report: Redesign message deletion confirmation dialog

## Task
M7-02 UI follow-up: replace the rejected default-styled deletion dialog (large rectangular gray buttons) with a modern radio-card design, for both single-message and bulk-message flows. WPF UI only — no persistence, server, schema, protocol, or selection-behavior changes.

## Initial state
- Branch: `milestone7`
- HEAD at task start: `40945b7` (after the M7-02 core implementation was committed in this session — 29 one-file commits `b30c359`…`9a54f46` covering protocol, migration, repositories, server handler, history filtering, attachment guard, client transport, WPF UI, push routing, and test fakes).

## Changed files (this dialog task)
| File | Change | Commit |
|---|---|---|
| `src/Chat.Client.Wpf/ConversationView.xaml.cs` | +220 / −112 — dialog redesign | `05beca7` |

## Implementation
- **Shared dialog core** `ShowDeleteDialogCoreAsync(title, instruction, allowForEveryone, count, getMessageIds, onDeleted)`: both `ShowSingleDeleteDialogAsync` and `ShowBulkDeleteDialogAsync` now render through one method, so the design is identical for single and bulk flows.
- **Layout**: content padding 20 DIP; section spacing 12 DIP; rounded root border (CornerRadius 10); title 20 DIP SemiBold ("Xóa tin nhắn" / "Xóa N tin nhắn"); instruction 13 DIP ("Chọn cách xóa tin nhắn:").
- **Option cards** (`CreateDeleteOptionCard`): circular RadioButton on the left + option title (14 DIP SemiBold) and consequence text (12 DIP) on the right. One RadioButton group per dialog (unique GroupName). Clicking anywhere inside a card selects it — selection NEVER deletes.
  - Unselected: transparent background, subtle `#D0D5DD` border, empty radio circle.
  - Selected: light blue `#EFF6FF` background + accent `#3978F6` border + blue radio indicator.
  - Hover (unselected): subtle `#3978F6` at 8% alpha highlight — no gray button chrome.
- **Permission matrix preserved**: `allowForEveryone` is false for other-owner messages and mixed-owner bulk selections — the unavailable card is completely hidden (never a disabled gray card). "Xóa ở phía bạn" is checked by default.
- **Footer**: right-aligned row — "Hủy" (neutral theme background, subtle border, MinWidth 88, Height 36) + "Xóa" (red `#DC3545`, white SemiBold text, no border, MinWidth 88, Height 36, 10 DIP gap). Only the explicit "Xóa" click executes the deletion; Escape and title-bar close cancel without mutating anything; Enter is not wired to the destructive action; the `_deletionPending` guard prevents duplicate submissions.
- **Bulk flow**: `onDeleted: ExitSelectionMode` runs after the deletion request completes (selection cleared, composer restored, draft preserved by the existing composer logic).

## Reused styles and theme resources
- Dialog background/text use existing theme brushes via `FindResource`: `ListBackgroundBrush`, `PrimaryTextBrush`, `SecondaryTextBrush`, `SecondaryButtonBackgroundBrush`, `SecondaryButtonForegroundBrush`, `SecondaryButtonBorderBrush` — all defined in both `Themes/LightTheme.xaml` and `Themes/DarkTheme.xaml`, so Dark Mode keeps correct contrast (no hardcoded white backgrounds or dark text).
- The circular radio indicator pattern mirrors the existing `CircleRadioStyle` from `BiologyEditDialog.xaml` (empty circle → blue dot), rebuilt inline in code because the dialog is code-constructed; the style is scoped to this dialog only (no global styles touched).
- The accent `#3978F6` matches the existing `AccentBrush` value.

## Build
- `dotnet build src/Chat.Client.Wpf/Chat.Client.Wpf.csproj -p:EnableWindowsTargeting=true` — **failed at the copy step only (MSB3027/MSB3021)**: DLLs locked by two running clients (PIDs 33352, 33064 from `run-dev.ps1`). **The executable the user tests was NOT updated.**
- Same build with `-p:OutDir=<temp>` — **0 Errors**.
- Language-service check on the edited file: no errors.
- **Action needed**: close the running clients and rebuild (or re-run `run-dev.ps1`) before manual GUI testing.

## GUI verification
**GUI NOT VERIFIED** — no interactive GUI session. Manual checks for the user:
- Right-click own message → "Xóa tin nhắn": two radio cards, first selected by default; clicking a card only selects it; "Xóa" executes; "Hủy"/Escape cancels.
- Right-click another user's message: only "Xóa ở phía bạn" card (no disabled card).
- Bulk selection with mixed owners: only "Xóa ở phía bạn".
- Both Light and Dark themes render correctly (card backgrounds, borders, text, buttons).
- No duplicate submissions when clicking "Xóa" repeatedly.

## Strict scope respected
Unchanged: deletion persistence, server authorization, database schema, protocol contracts, realtime sync, selection mode behavior, reactions, emoji picker, other dialogs. User's uncommitted edits (`ChatApp.sln`, `MainWindow.xaml`, `EmojiCatalogData.cs`, `FullPickerCrashCheck.csproj`, `CODEBASE_EXPORT*`) remain untouched and unstaged.

## Commits (this task)
| Commit | File |
|---|---|
| `05beca7` | `src/Chat.Client.Wpf/ConversationView.xaml.cs` |

(M7-02 core implementation commits from this session: `b30c359`…`9a54f46` — see the M7-02 main report for the full list.)

## Remaining risks
- The stale exe issue above — user must rebuild before testing.
- The selected-card background `#EFF6FF` is a fixed light tint; on Dark Mode it stays readable because the text uses `PrimaryTextBrush` (light on dark) — but the card itself becomes a light island on a dark dialog. If the user dislikes this, a Dark-theme-specific selected brush can be added later.
