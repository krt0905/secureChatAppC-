# M7-04 Report: Fix composer UX and full-color emoji rendering

- **Branch:** `milestone7`
- **Initial HEAD:** `9f0f50f` ("Add M7-03 system event timestamp report")
- **Final HEAD:** `5893400`
- **Status:** Implementation complete, build + unit tests green. **GUI NOT VERIFIED** (manual WPF testing is user-owned).

## 1. Defects reported by user (manual testing of previous attempt)

1. Composer was a plain rectangular TextBox (no rounded Messenger-style container).
2. Smiley button was a separate gray-stroke icon sitting outside the input area.
3. Picking an emoji inserted a monochrome font glyph into the composer instead of a color image.
4. Sent emoji messages rendered as small monochrome glyphs in the message list.
5. Emoji-only messages still had the blue bubble background.

## 2. Root causes

- The composer was a plain `TextBox` bound to `Text`; WPF text boxes render emoji as monochrome font glyphs — no inline image support.
- The emoji button was a standalone `Path` with a gray stroke placed next to (not inside) the input border.
- The message body was a plain `TextBlock` binding to `Text`, so emoji were rendered by the font, not by Twemoji assets.
- The emoji-only background trigger existed but the whole composer/rendering path needed redesign to satisfy the remaining defects.

## 3. Changed files

| File | Change |
|---|---|
| `src/Chat.Protocol/EmojiSequences.cs` | NEW — emoji sequence parser (moved from Wpf project): `EmojiSegment`, `Parse`, `MatchCatalogSequence`, `MatchUnknownCluster`, `IsEmojiOnly`, `CountEmoji`, `EmojiOnlyImageSize`. Fixed surrogate-pair matching and skin-tone modifier handling. |
| `src/Chat.Client.Wpf/EmojiPickerBuilder.cs` | NEW — shared full-catalog picker builder (search box, 9 Vietnamese CLDR tabs, virtualized ListBox, 32 DIP Twemoji tiles). |
| `src/Chat.Client.Wpf/EmojiComposer.cs` | NEW — Messenger-style composer UserControl: transparent `RichTextBox` over a FlowDocument, "Aa" placeholder overlay, `InsertEmoji` inserts an `InlineUIContainer` with a 22×22 Twemoji `Image` (Tag = emoji sequence), `ExtractText` walks inlines and reconstructs plain Unicode text, `DraftChanged` event. |
| `src/Chat.Client.Wpf/ConversationView.xaml.cs` | Rewired: old `MessageTextBox` KeyDown → `ComposerInput.Editor.KeyDown` (`MessageEditor_KeyDown`); send path uses `ComposerInput.Text` / `Clear()` / `FocusEditor()`; `ConversationLine` gained `EmojiSegments`, `IsEmojiOnlyMessage`, `EmojiOnlyImageSize` computed properties; `ReactionImageSource` resolves legacy reaction names + `EmojiCatalog.ById` PackUri. |
| `src/Chat.Client.Wpf/ConversationView.xaml` | Composer replaced with rounded `Border` (CornerRadius 22, MinHeight 42, `InputBackgroundBrush`/`InputBorderBrush`) containing `EmojiComposer` + blue filled vector smiley button (circle + white eyes + white mouth arc, Fill #0084FF). Message body now an `ItemsControl` over `EmojiSegments` in a WrapPanel: text segments → `TextBlock`, emoji segments → 20×20 Twemoji `Image`; emoji-only messages render one image sized 64/56/48/40 DIP with a transparent bubble (Style DataTrigger, no local Background value). |
| `Tests/UnitTests/Chat.Protocol.Tests/EmojiSequenceTests.cs` | NEW — 17 tests covering sizes, mixed classification, ZWJ sequences, flags, keycaps, skin-tone tails, VS16, round-trips. |

## 4. Implementation details

### Composer (defects 1, 3)
- Rounded container border with theme brushes; `EmojiComposer` fills it with a borderless transparent `RichTextBox` (FontSize 14, AutomationId `ConversationMessageTextBox` preserved).
- Placeholder "Aa" overlay shown when the document is empty.
- `InsertEmoji` inserts an `InlineUIContainer` holding a 22×22 `Image` whose `Source` comes from `ConversationView.ReactionImageSource` (Twemoji pack URI); unsupported sequences fall back to a `Run`.
- `ExtractText` walks `Blocks`/`Inlines`: `Run` → text, `InlineUIContainer` → its `Tag` string (the original Unicode emoji sequence, never U+FFFC), `LineBreak` → `\n`. The network model is unchanged — messages are still plain text.

### Smiley button (defect 2)
- Filled blue vector `Path` (Fill #0084FF): circle with two white eye ellipses and a white mouth arc cut out via geometry, 22×22, inside the rounded composer border, hover opacity 0.8.

### Message rendering (defects 4, 5)
- Shared renderer: `ConversationLine.EmojiSegments => EmojiSequences.Parse(Text)`; the same parser classifies composer input, history, and realtime messages, so all paths render consistently.
- Mixed messages: text at font size, emoji as 20×20 inline images in a WrapPanel.
- Emoji-only messages: single image sized by `EmojiOnlyImageSize` (1 emoji → 64, 2 → 56, 3 → 48, 4+ → 40 DIP); bubble `Background` set to `Transparent` via a Style DataTrigger (setter lives in the Style, so trigger precedence is correct — M7-02 lesson).
- Recalled messages: handled in code-behind (`ApplyRecalledState` sets `IsRecalled=true`); `IsEmojiOnlyMessage` excludes recalled rows, so they keep normal rendering. No XAML references to "Recalled" were needed.

### Parser fixes
- `MatchCatalogSequence` off-by-one: length now computed per final unit (`end - index` for low surrogates, `last + 1 - index` otherwise) so 2-unit sequences match.
- Skin-tone modifiers are surrogate pairs (U+1F3FB–U+1F3FF): new `StartsWithSkinToneModifier` checks the pair; a catalog match followed by a modifier stays plain text (no partial-color rendering); `MatchUnknownCluster` consumes modifiers as pairs.

## 5. Verification

### Build
```
dotnet build src/Chat.Client.Wpf/Chat.Client.Wpf.csproj -p:OutDir=%TEMP%\wpfbuild15\ --nologo
→ Build succeeded. 0 Warning(s) 0 Error(s)
```
**Note:** the temp `OutDir` was used because user clients may be running and locking `bin\Debug`. **The user's normal executable was NOT updated** — rebuild locally before manual testing.

### Tests
```
dotnet test Tests/UnitTests/Chat.Protocol.Tests/Chat.Protocol.Test.csproj --filter "FullyQualifiedName~EmojiSequenceTests"
→ total: 17, failed: 0, succeeded: 17

dotnet test Tests/UnitTests/Chat.Protocol.Tests/Chat.Protocol.Test.csproj
→ total: 73, failed: 0, succeeded: 73
```

### GUI
**GUI NOT VERIFIED.** All five defects are addressed in code, but visual/interaction verification (rounded composer, blue smiley, color emoji in composer and bubbles, transparent emoji-only bubble) requires manual WPF testing by the user.

### Limitations
- C01–C04 / R01–R08 production-path diagnostics were not run through a WPF harness; no production template instantiation diagnostic was executed for this task.
- Skin-tone sequences (e.g. 👍🏽) intentionally render as plain text (no skin-tone variants exist in the 1906-entry catalog, which is user-preserved and must not be modified).
- `GroupChatWindow` / `PrivateChatWindow` still use their own plain TextBox composers — out of scope for M7-04.

## 6. Commits (one file per commit)

| Commit | File |
|---|---|
| `d1f84fa` | `src/Chat.Protocol/EmojiSequences.cs` |
| `30aa616` | `src/Chat.Client.Wpf/EmojiPickerBuilder.cs` |
| `fe6466b` | `src/Chat.Client.Wpf/EmojiComposer.cs` |
| `ba81d44` | `src/Chat.Client.Wpf/ConversationView.xaml.cs` |
| `fb42167` | `src/Chat.Client.Wpf/ConversationView.xaml` |
| `5893400` | `Tests/UnitTests/Chat.Protocol.Tests/EmojiSequenceTests.cs` |
| *(this commit)* | `AgentReport/M7_04_EMOJI_RENDERING_AND_COMPOSER_FIX.md` |

## 7. Remaining risks

- GUI behavior unverified — user must rebuild and manually test all five defects.
- Emoji-only sizing thresholds (64/56/48/40) are design choices; user may want different sizes.
- Very long emoji-only runs (4+) all render at 40 DIP; no per-row wrapping tuning was done.
