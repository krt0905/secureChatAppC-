# M7-01 Refinement: Reaction picker and badge layout

Branch: `milestone7` | WPF UI only | Date: 2026-12-19

## Requirement

Refine the M7-01 reaction UI:

1. Replace the vertical monochrome ContextMenu picker with a compact
   horizontal popup (6 emojis, one row, full color, highlight for the
   viewer's current reaction, Escape + click-away dismissal, room for a
   future actions section).
2. Move the reaction summary out of the bubble into a small rounded
   badge anchored to the bubble's bottom edge (incoming → bottom-right
   outside, own → bottom-left outside), never covering content.

## Changed files

| File | Change |
|---|---|
| `src/Chat.Client.Wpf/ConversationView.xaml` | Bubble template restructured: sizing container aligns bubble + badge to one side; badge anchored to bubble bottom edge with side-dependent alignment/margin; bubble gets 18 px bottom margin reserving badge space; chips moved into the badge; chip highlight fixed (Background moved into the Style so the IsMine trigger wins); emoji TextBlocks get `FontFamily="Segoe UI Emoji"` with no Foreground. |
| `src/Chat.Client.Wpf/ConversationView.xaml.cs` | `MessagesList_MouseRightButtonUp` rebuilt: `System.Windows.Controls.Primitives.Popup` (StaysOpen=false, AllowsTransparency, Fade) hosting a horizontal StackPanel of 6 emoji Borders; viewer's current reaction highlighted with the same amber tint; removal communicated via tooltip + AutomationProperties.Name ("Bỏ biểu cảm này"), never "(bỏ)" text; Escape via card KeyDown, click-away via StaysOpen=false; `_reactionPopup` field + `CloseReactionPopup()`; popup closed on `Configure` (conversation switch) and `Unloaded`. |

## Color rendering approach

WPF on .NET 8 renders emoji through DirectWrite color fonts: when the
glyph run uses a font with a COLR/CPAL color table (Segoe UI Emoji on
Windows 10/11), the glyph is drawn in full color and the Foreground
brush is ignored for those glyphs. The implementation therefore:

- sets `FontFamily="Segoe UI Emoji"` (XAML badge) /
  `TextElement.FontFamily` (popup card),
- sets NO Foreground on the emoji runs (a Foreground brush would only
  tint monochrome fallback glyphs),
- keeps the existing reaction codes (👍 ❤️ 😂 😮 😢 😡) — no image
  assets were needed, so no licensing/attribution concerns arise.

## Behavior preserved

- Right-click trigger on eligible TEXT/ATTACHMENT rows in PRIVATE and
  GROUP chats; date separators and SYSTEM rows excluded.
- Explicit desired-state semantics: click adds, click-a-different
  replaces, click-the-same removes (server never toggles).
- Persistence, authorization, protocol, schema, realtime push routing
  (`HandleReactionUpdated`, ChatWindow `messages.reaction_updated`
  case) untouched.
- Badge hidden when no reactions; counts and viewer highlight kept;
  same placement for short/long text and attachments.

## Build result

```
dotnet build src/Chat.Client.Wpf/Chat.Client.Wpf.csproj -o obj/buildcheck
Build succeeded.
    5 Warning(s)   (pre-existing CS8603 in Chat.Client.Infrastructure)
    0 Error(s)
```

(Built to an alternate output because Chat.Server / Chat.Client.Wpf
processes were running and lock the default output DLLs; the temp
output dir was deleted afterwards.)

GUI verification is NOT claimed — the user tests the GUI manually.

## Commits

| Commit | File |
|---|---|
| `6454e32` | `src/Chat.Client.Wpf/ConversationView.xaml` |
| `010c81a` | `src/Chat.Client.Wpf/ConversationView.xaml.cs` |

Note: the first XAML commit was accidentally created on `debug`
(31b8703) because the working tree had been switched to that branch;
it was undone with `git reset --soft` (debug restored to `7217e10`,
identical to `origin/debug`) and both files were committed on
`milestone7` as listed above. No history rewrite of any pre-existing
commit occurred.

## Remaining risks

- Popup placement is MousePoint; if the cursor is near the window's
  bottom edge WPF repositions the popup automatically, but the exact
  clamping behavior should be eyeballed during manual GUI testing.
- The badge's 18 px reserved space slightly increases row height for
  every message (uniform across rows).
- Unrelated untracked files (`AgentReport/CODEBASE_EXPORT.md`,
  `build_log.txt`, `export-codebase.ps1`, `server_console.log`,
  `temp_*.sql`, `server-storage/`) were left untouched.
