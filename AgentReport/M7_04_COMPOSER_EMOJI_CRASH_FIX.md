# M7-04 P0 Report: Fix client crash on composer emoji selection

- **Branch:** `milestone7`
- **Initial HEAD:** `be76cb7` ("Add M7-04 emoji rendering and composer fix report")
- **Final HEAD:** `60bef11` (+ report commit)
- **Status:** Crash reproduced, root cause confirmed with runtime evidence, fixed, and verified via a production-path STA WPF diagnostic (W01–W12 all PASS). **Manual GUI: NOT VERIFIED** (user-owned).

## 1. Reproduction

Interactive GUI debugging was not available in this environment, so reproduction used the mandated production-path STA diagnostic (`Tests/ManualDiagnostics/ComposerInsertionCheck`) which instantiates the **actual** `EmojiComposer` (real `RichTextBox`, real `FlowDocument`, real Twemoji pack resources, real `InsertEmoji`) on an STA thread.

**Executable tested:** freshly built `Chat.Client.Wpf` assembly via project reference (HEAD `be76cb7`), not a stale binary.

Result — the exact user sequence (empty composer → pick 😂) reproduced:

```
FAIL W01 empty composer
  System.ArgumentNullException: Value cannot be null. (Parameter 'newItem')
  stack:    at System.Windows.Documents.TextElementCollection`1.InsertBefore(...)
     at Chat.Client.Wpf.EmojiComposer.InsertInline(TextPointer caret, Inline inline)
        ...EmojiComposer.cs:line 213
     at Chat.Client.Wpf.EmojiComposer.InsertEmoji(String emojiSequence)
        ...EmojiComposer.cs:line 190
```

The entire process terminated with exit code 1 (in the real client this exception surfaces on the WPF dispatcher as an unhandled exception → process exit). Not a popup-only close, not a stack overflow.

## 2. Root cause (confirmed, evidence-backed)

`EmojiComposer.InsertInline` contained **two defects** in its empty/boundary-composer branch:

```csharp
// BEFORE (crashing):
paragraph.Inlines.InsertBefore(inline, paragraph.Inlines.FirstInline);
```

1. **Null sibling on empty composer** — `FirstInline` is `null` when the paragraph has no inlines (the user's exact repro: fresh conversation, empty draft). WPF's `TextElementCollection.InsertBefore(nextSibling, newItem)` begins with `ArgumentNullException.ThrowIfNull(nextSibling)` (verified in dotnet/wpf `TextElementCollection.cs` L279–306). The exception was unhandled on the dispatcher → client terminated.
2. **Swapped arguments** — the signature is `InsertBefore(nextSibling, newItem)`; the call passed the new item first. Even with a non-null sibling this threw `InvalidOperationException: 'X' NextSibling does not belong to this TextElementCollection` (captured in the pre-fix W05 run).

Secondary defects found by the diagnostic:
- **W06**: the caret was captured *before* `selection.Text = string.Empty`, so the stale pointer landed after the wrong text — selection replacement inserted at the wrong position.
- **W08**: `InsertEmoji` invoked `DraftChanged` explicitly *and* the document mutation raised `TextChanged`, whose handler also invokes it — duplicate notifications per insertion.

## 3. Failing location

- File: `src/Chat.Client.Wpf/EmojiComposer.cs`
- Method: `InsertInline(TextPointer, Inline)` (line 213 pre-fix), called from `InsertEmoji(string)` (line 190 pre-fix).

## 4. Fix (after)

```csharp
// AFTER (EmojiComposer.InsertEmoji):
var selection = _editor.Selection;
if (!selection.IsEmpty)
    selection.Text = string.Empty;          // delete selection FIRST
var caret = _editor.CaretPosition;          // THEN read the caret
...
_inline = InsertInline(caret, container);
_editor.CaretPosition = inline.ElementEnd;  // caret after the new inline
// no explicit DraftChanged — TextChanged already raised it once
```

```csharp
// AFTER (EmojiComposer.InsertInline) — corrected insertion lifecycle:
Paragraph paragraph = caret.Paragraph ?? _document.Blocks.FirstBlock as Paragraph
    ?? (create and add a new Paragraph);
TextPointer insertion = caret.Paragraph is null
    ? paragraph.ContentEnd
    : caret.GetInsertionPosition(LogicalDirection.Forward);

// Caret inside a Run's text → split the Run, keep both halves:
if (insertion.GetPointerContext(Backward) == TextPointerContext.Text
    && insertion.Parent is Run splitRun) { ...split, insert between... }

// Structural boundary → sibling is NEVER null:
Inline? beforeInline = (backward context == ElementEnd)
    ? insertion.GetAdjacentElement(Backward) as Inline : null;
if (beforeInline is not null)          paragraph.Inlines.InsertAfter(beforeInline, inline);
else if (FirstInline is { } first)     paragraph.Inlines.InsertBefore(first, inline);
else                                   paragraph.Inlines.Add(inline);   // empty composer
```

Corrected lifecycle: resolve owning paragraph → normalize insertion position → split a surrounding Run when the caret is mid-text → insert with correct `(sibling, newItem)` argument order and a never-null sibling → reposition caret after the inline → single `DraftChanged` via `TextChanged`.

## 5. Production WPF diagnostic

`Tests/ManualDiagnostics/ComposerInsertionCheck` (STA exe, `UseWPF`, project-references the real `Chat.Client.Wpf`): 12 cases W01–W12 exercising the production `EmojiComposer` — empty insert, repeated insert, multiple emoji, mixed text, mid-word caret insertion, selection replacement, focus-away insertion, event-recursion count, clear/reinsert cycles, repeated resource use (no duplicate-visual-parent error), unsupported-emoji fallback, and extraction purity (no U+FFFC / asset names / pack URIs / XAML).

## 6. W01–W12 results (final run)

```
PASS W01 empty composer          PASS W07 picker focus away
PASS W02 repeated insertion      PASS W08 no event recursion
PASS W03 different emoji         PASS W09 clear and reinsert
PASS W04 mixed content           PASS W10 repeated resource use
PASS W05 caret insertion         PASS W11 unsupported fallback
PASS W06 selection replacement   PASS W12 extraction purity
ALL W-CASES PASSED
```

(Pre-fix: W01/W02/W03/W08/W09/W10 crashed with ArgumentNullException; W05 InvalidOperationException; W04/W06/W07/W12 wrong insertion position. Diagnostic-only iteration notes: WPF symbol offsets include paragraph edge tags, so W05/W06 use Run-relative offsets; W04/W07/W12 set the caret to `ContentEnd` after `AppendText` to match real typing.)

## 7. Build and tests

```
dotnet build src/Chat.Client.Wpf/Chat.Client.Wpf.csproj -p:OutDir=%TEMP%\wpfbuild16\ --nologo
→ Build succeeded. 7 Warning(s) 0 Error(s)
  (warnings are pre-existing CS8603 in Chat.Client.Infrastructure + NU1900 NuGet index)

dotnet test Tests/UnitTests/Chat.Protocol.Tests/Chat.Protocol.Test.csproj
→ Passed! Failed: 0, Passed: 73, Skipped: 0, Total: 73
```

**Normal executable update status:** builds used a temp `OutDir` because running clients may lock `bin\Debug`. **The user's normal executable was NOT updated** — rebuild locally before manual testing.

## 8. Manual GUI verification

**GUI NOT VERIFIED.** The crash is fixed and verified at the production-class level (real `EmojiComposer`, real WPF document machinery, real Twemoji resources), but the full interactive flow (picker popup → click → composer → send → reaction picker regression) requires manual testing by the user. The crash must not be described as conclusively fixed based only on this diagnostic until the user confirms.

## 9. Preserved (unchanged)

Reaction semantics, deletion semantics, selection indicator, system event timestamps, `EmojiCatalogData.cs` (user-modified, untouched), login/profile UI, server authorization, DB schema, network protocol, M7-01 reaction picker behavior, all other M7-04 requirements (rounded composer, blue smiley, shared picker, 9-column grid, thin scrollbars, color Twemoji, plain-Unicode payload, emoji-only scaling/transparent background).

## 10. Remaining risks

- Popup→callback integration (W-case coverage covers `InsertEmoji` directly; the `EmojiPickerBuilder` mouse-click → callback hop is code-reviewed but not exercised in the headless diagnostic).
- Vietnamese IME input into the RichTextBox is untested (no IME in the diagnostic environment).
- User's `bin\Debug` exe is stale until they rebuild.

## 11. Commits (one file per commit)

| Commit | File |
|---|---|
| `603231f` | `src/Chat.Client.Wpf/EmojiComposer.cs` |
| `f54600d` | `Tests/ManualDiagnostics/ComposerInsertionCheck/Program.cs` |
| `60bef11` | `Tests/ManualDiagnostics/ComposerInsertionCheck/ComposerInsertionCheck.csproj` |
| *(this commit)* | `AgentReport/M7_04_COMPOSER_EMOJI_CRASH_FIX.md` |

Unrelated working-tree changes preserved unstaged: `ChatApp.sln`, `FullPickerCrashCheck.csproj`, `MainWindow.xaml`, `EmojiCatalogData.cs`, `AgentReport/CODEBASE_EXPORT.md`, `CODEBASE_EXPORT.md`.

No merge, no push, no milestone freeze, no full regression. STOP after this report.
