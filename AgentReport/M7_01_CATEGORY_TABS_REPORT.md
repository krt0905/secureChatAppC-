# M7-01 Report: Add category tabs to the full emoji picker

- **Branch:** `milestone7` (HEAD before task: `b63e7e5`)
- **Date:** 2026-12-20
- **Scope:** WPF UI only — the full reaction picker opened via right-click → "+".

## Requirement IDs / touchpoints

- M7-01 full picker (existing, `ShowFullPicker` in `src/Chat.Client.Wpf/ConversationView.xaml.cs`).
- Catalog data (read-only for this task): `src/Chat.Protocol/EmojiCatalogData.cs` (`Groups`, `Entries`, `Group` field).

## Implementation

1. **Category tabs** — replaced the single grouped vertical list with:
   - Search box on top (unchanged behavior).
   - One horizontal tab row built from `EmojiCatalog.Groups` order with short Vietnamese labels:
     Biểu cảm, Người & cử chỉ, Thiên nhiên, Ăn uống, Du lịch, Hoạt động, Đồ vật, Ký hiệu, Cờ.
   - Default tab on open: **Biểu cảm** (first group). Active tab is highlighted (amber background).
   - The grid below shows ONLY the active category's entries; vertical scrolling stays inside the
     grid and can never continue into another category (each category is its own item source).
   - Switching tabs restarts the grid at the top.
2. **Tab overflow** — "<" / ">" chevron buttons docked OUTSIDE the scrolling header (DockPanel):
   - ">" visible only while tabs are hidden to the right; "<" only while hidden to the left.
   - Clicking scrolls the header horizontally by one viewport; it never changes the selected category.
   - Overflow recalculated on `ScrollChanged` and `SizeChanged` (width changes). Tab labels use
     `TextWrapping.NoWrap`; the popup width is unchanged (320 DIP). Every tab, including "Cờ", is reachable.
3. **Search preserved across categories** — the query filters ALL catalog entries (name + keywords),
   results shown in the same grid. Clearing the query restores the category selected before searching.
   No skin-tone variants exist in the (user-edited) catalog, so none can reappear.
4. **Behavior preserved** — same Twemoji assets via the existing `ReactionEmojiSourceConverter`
   (code-built template, no `XamlReader` templates with StaticResource — the M7-01 P0 crash pattern
   cannot recur: no `GroupDescription`, no parsed templates). Same popup lifecycle, target message id,
   six quick reactions, badge placement, and explicit set/remove semantics. Only the active category's
   entries are materialized (no all-category grids built up front).
5. **Not touched** — server code, protocol, database, catalog generation, composer, MainWindow.xaml.

## Changed files

| File | Change |
|---|---|
| `src/Chat.Client.Wpf/ConversationView.xaml.cs` | +264 / −59 — tabbed `ShowFullPicker`, `CategoryTabLabels`, `CreateTabArrowButton`; removed grouping view + header template |

## Build results

```
dotnet build src/Chat.Client.Wpf/Chat.Client.Wpf.csproj -p:EnableWindowsTargeting=true
Build succeeded. 0 Warning(s), 0 Error(s).
```

## Test results

```
dotnet test Tests/IntegrationTests/Chat.Server.Tests/Chat.Server.Tests.csproj --filter "FullyQualifiedName~ReactionMessageHandler"
Passed: 22, Failed: 2, Total: 24
```

- The 2 failures (`CatalogReaction_SkinToneVariant_IsAccepted`,
  `SkinToneVariants_AreDistinctReactions`) are **pre-existing and unrelated to this task**: they assert
  skin-tone variants (👍🏽) are accepted, but the working tree's user-edited catalog removed all
  skin-tone variants. Verified by stashing this task's change and re-running — the failure reproduces
  identically without it (`1f44d-1f3fd` is absent from the edited catalog).
- Category filtering / search restoration are client-side WPF logic; no existing test project covers
  `ConversationView` (WPF view code-behind), so no focused automated test exists for them.

## GUI status

**NOT VERIFIED** — no interactive Windows GUI session available to the agent. Manual smoke test needed:
open "+" → tabs appear with "Biểu cảm" active → navigate to "Cờ" and back → search and clear →
select a reaction on the original message → close/reopen (no crash).

## Commits

| Commit | File |
|---|---|
| `3b47e80` | `src/Chat.Client.Wpf/ConversationView.xaml.cs` |

## Remaining risks / notes

- Pre-existing working-tree changes were deliberately NOT committed (per instructions):
  `src/Chat.Protocol/EmojiCatalogData.cs` (user's skin-tone-variant removals),
  `src/Chat.Client.Wpf/MainWindow.xaml` (user's margin tweak),
  `Tests/ManualDiagnostics/FullPickerCrashCheck/FullPickerCrashCheck.csproj` (line-ending-only diff),
  untracked `CODEBASE_EXPORT.md` / `AgentReport/CODEBASE_EXPORT.md`.
- The 2 failing skin-tone tests will keep failing until the tests are updated to match the
  user-edited catalog (out of scope here).
