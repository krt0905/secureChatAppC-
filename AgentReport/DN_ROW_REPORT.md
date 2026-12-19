# M-DN-ROW Report — Compact the Display Name row

**Branch:** `debug` (verified; HEAD was `541e676` before this task)
**Task:** In the "Hồ sơ của tôi" window, move the "Lưu tên hiển thị" button from the footer to the same row as the Display Name TextBox, renamed to "Lưu".

## Changed files

| File | Change |
|---|---|
| `src/Chat.Client.Wpf/ProfileWindow.xaml` | Row 5 is now a two-column Grid: `Column 0` = `*` width `DisplayNameBox` (TextBox, vertically centered), `Column 1` = `Auto` width `SaveButton` renamed to "Lưu" with a 10px left gap, vertically centered. The footer StackPanel keeps only the "Đóng" button — no duplicate Save button. |

## Preserved behavior

- The button keeps `x:Name="SaveButton"` and `Click="SaveButton_Click"`, so the existing save handler, validation (1–100 chars) and success/error feedback are untouched — it still saves only the display name.
- All code-behind references (`SaveButton.Visibility` for other-user profiles, `SaveButton.IsEnabled` during load/save) work unchanged because the name is preserved.
- The "Tên hiển thị:" label stays above the input row (Grid.Row 4).
- Biology section, its separate dialog/save flow, avatar controls, username row, StatusText and the "Đóng" button are unchanged. No backend or database changes.

## Build result

```
dotnet build src/Chat.Client.Wpf/Chat.Client.Wpf.csproj -c Debug --nologo -v q -o obj\Debug\buildcheck
→ Build succeeded. 0 Error(s)
```
(Separate output dir because running dev processes lock the normal output; temp dir deleted afterwards.)

## Commit

| Hash | File | Message |
|---|---|---|
| `d9f9137` | src/Chat.Client.Wpf/ProfileWindow.xaml | Move display name save button inline in profile window |

One file per commit; `git diff --cached --name-only` verified exactly one staged file before committing.

## Deliberately NOT staged (pre-existing unrelated changes)

`ChatApp.sln`, `CODEBASE_EXPORT.md`, `Tests/ManualDiagnostics/`, `build_log.txt`, `export-codebase.ps1`, `server-storage/`, `server_console.log`, `temp_*.sql`, bin/obj.

## GUI verification

**GUI Not verified** — the user will test the layout manually.
