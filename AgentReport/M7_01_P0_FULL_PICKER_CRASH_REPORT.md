# M7-01 P0 Report — Fix client crash when opening the full emoji picker

## Task
Reproduce, fix, and verify the WPF client crash when clicking "+" ("Thêm emoji")
in the reaction quick popup (full Twemoji catalog picker path).

## Reproduction
Headless reproduction (STAThread console harness,
`Tests/ManualDiagnostics/FullPickerCrashCheck/`) exercising the exact steps
`ShowFullPicker` performs on the "+" click. Both crash points captured:

1. **`System.NullReferenceException`** — thrown when a
   `System.Windows.Data.CollectionView` created directly over a plain
   `List<object>` has a `PropertyGroupDescription` added. `CollectionView`
   grouping requires change-notification support; the correct view type for
   an `IList` source is `ListCollectionView`.
2. **`System.Windows.Markup.XamlParseException`** — inner:
   `Cannot find resource named 'ReactionEmojiToSource'`. The item template
   was parsed with `XamlReader.Parse`, which has a fresh parse context and
   CANNOT resolve `{StaticResource}` keys from the view's resource
   dictionary. The exception fired at template realization (first item
   container built), i.e. exactly when the picker opened.

Both exceptions surfaced as an unhandled dispatcher exception → process exit
(the "client exits unexpectedly" report). GUI debugger capture was not
available in this environment; the harness reproduces the identical
exceptions on the identical code path.

## Root cause and fix (`src/Chat.Client.Wpf/ConversationView.xaml.cs`)
1. `new CollectionView(allItems)` → **`new ListCollectionView(allItems)`**
   (grouping-safe for `IList` sources).
2. The emoji item template is now **built in code** with a
   `FrameworkElementFactory` and the `ReactionEmojiSourceConverter` instance
   bound directly (`Binding.Converter`) — no `XamlReader` parse context, no
   resource lookup at realization time. (An intermediate approach —
   `template.Resources.Add(...)` on the parsed template — was tested and
   REJECTED: parsed-template resources are still not consulted at
   realization; verified by the harness before switching to the code-built
   template.)

The full picker itself, the "+" button, the six quick reactions, local color
assets, badge placement, and one-reaction-per-user semantics are unchanged.
No server contract or schema change (client-side defect only).

## Files changed
| File | Change |
|---|---|
| `src/Chat.Client.Wpf/ConversationView.xaml.cs` | ListCollectionView + code-built item template (crash fix); full picker, "+" button |
| `src/Chat.Protocol/EmojiCatalogData.cs` | NEW — packaged catalog (3,781 entries, CLDR 16.0 / Twemoji 17.0.3) |
| `src/Chat.Client.Wpf/Assets/Emoji/Catalog/*.png` | NEW — 3,781 Twemoji PNGs (3.4 MB) |
| `src/Chat.Client.Wpf/Chat.Client.Wpf.csproj` | Embed `Assets\Emoji\Catalog\*.png` as WPF resources |
| `src/Chat.Server.Infrastructure/EfMessageRepository.cs` | Catalog-backed validation + deterministic count ordering |
| `src/Chat.Server/Handlers/ReactionMessageHandler.cs` | Use catalog validation |
| `Tests/IntegrationTests/Chat.Server.Tests/ReactionMessageHandlerTests.cs` | 8 new catalog tests; 2 stale tests updated (🎉 now IS in catalog) |
| `Tests/ManualDiagnostics/DiagGroupVisibility.csproj` | Exclude new nested diagnostic project from compile glob |
| `Tests/ManualDiagnostics/FullPickerCrashCheck/*` | NEW — headless crash reproduction/verification harness |
| `Tools/EmojiCatalog/generate-catalog.ps1` | NEW — catalog generator (documented inputs/outputs) |

## Catalog
- Version: **CLDR/UTS #51 emoji-test 16.0** (RGI set) — Unicode 17 catalog
  data was not published; CLDR 16.0 covers 100% of Twemoji v17.0.3 assets.
- Assets: **Twemoji v17.0.3** (jdecked fork), CC-BY 4.0, unmodified 72×72.
- Size: **3,781 PNGs, 3.4 MB** embedded as WPF resources.
- Canonical reaction id = the emoji character sequence (max 15 UTF-16 units
  observed) → fits the existing `varchar(32)` column, **no migration**.
- No runtime CDN requests; attribution in `Assets/Emoji/README.md`.

## Build/test results (actual)
- `dotnet build ChatApp.sln -p:EnableWindowsTargeting=true` → **Build
  succeeded, 0 Errors** (only pre-existing NU1900 proxy warnings).
- `dotnet test ... --filter FullyQualifiedName~ReactionMessageHandlerTests`
  → **Passed! 24/24** (16 pre-existing + 8 new catalog tests).
- `dotnet run --project Tests/ManualDiagnostics/FullPickerCrashCheck` →
  **FIX VERIFIED — all steps succeeded** (both former crash steps now pass).

## GUI verification
**NOT VERIFIED** — no WPF GUI execution available in this environment.
The user must repeat the manual repro: right-click a persisted message →
"+" → picker opens (search + categories) → select a non-quick emoji →
badge appears on the intended message; PRIVATE and GROUP; quick row still
works; Escape/click-away dismissal.

## Commits (one file per commit, milestone7)
| Commit | File |
|---|---|
| `fab3b35` | `src/Chat.Protocol/EmojiCatalogData.cs` |
| `946f0a1` | `src/Chat.Client.Wpf/Assets/Emoji/Catalog/` (3,781 PNGs) |
| `3cdc366` | `src/Chat.Server.Infrastructure/EfMessageRepository.cs` |
| `3f43301` | `src/Chat.Server/Handlers/ReactionMessageHandler.cs` |
| `98901e0` | `src/Chat.Client.Wpf/Chat.Client.Wpf.csproj` |
| `04f8afa` | `src/Chat.Client.Wpf/ConversationView.xaml.cs` |
| `741b98a` | `Tests/IntegrationTests/Chat.Server.Tests/ReactionMessageHandlerTests.cs` |
| `b7e68ce` | `Tests/ManualDiagnostics/DiagGroupVisibility.csproj` |
| `771bfa3` | `Tests/ManualDiagnostics/FullPickerCrashCheck/FullPickerCrashCheck.csproj` |
| `6f78536` | `Tests/ManualDiagnostics/FullPickerCrashCheck/Program.cs` |
| `2d18e79` | `Tools/EmojiCatalog/generate-catalog.ps1` |
| (this commit) | `AgentReport/M7_01_P0_FULL_PICKER_CRASH_REPORT.md` |

## Notes / risks
- `src/Chat.Client.Wpf/MainWindow.xaml` (login margin tweak) is the user's
  unrelated edit — intentionally NOT committed, left in the working tree.
- Untracked user files (`CODEBASE_EXPORT.md`, `buildlog.txt`,
  `server_console.log`, `temp_*.sql`, `export-codebase.ps1`,
  `server-storage/`) left untouched.
- Session incident: the workspace was found on the frozen `debug` branch
  mid-task (HEAD `7217e10`); the M7-01 working-tree edits had been stashed
  by the branch switch. Restored via `git stash pop` back on `milestone7`;
  `debug` was not modified and remains frozen at `7217e10`.
- Remaining risk: the picker's visual layout (grouping headers, wrap panel,
  popup sizing) is unverified until the user's GUI test.
