# M-BIO-RADIO Report — Biology gender radio buttons

**Branch:** `debug` (verified before starting; HEAD was `6fa303e`)
**Task:** Replace the editable gender TextBox in the Biology edit dialog with three radio buttons (Nam / Nữ / Khác), reusing the "Đổi Admin" successor picker's circle radio style.

## Scope note (user-approved)

The radio change lives inside `BiologyEditDialog.xaml` / `.xaml.cs`, which were **new, uncommitted files from the Biology feature** (the feature was awaiting the user's manual GUI test). Committing only the two dialog files would have produced a commit where the solution does not build. The user explicitly chose **"Full Biology feature"**: all Biology feature files were committed one-per-commit, with the radio change included in the dialog files.

## Changed files (this task, radio change only)

| File | Change |
|---|---|
| `src/Chat.Client.Wpf/BiologyEditDialog.xaml` | Removed `GenderBox` TextBox; added `CircleRadioStyle` (retemplated RadioButton: empty circle → blue `#1565C0` dot + blue stroke when selected, copied from `SuccessorSelectionWindow.xaml`) and one horizontal row with exactly three RadioButtons in one `GroupName="GenderChoice"` group: Nam, Nữ, Khác (in that order). Clicking circle or label selects (full-template hit area). |
| `src/Chat.Client.Wpf/BiologyEditDialog.xaml.cs` | Constructor preselects the saved value only on an exact match (`"Nam"`/`"Nữ"`/`"Khác"`); unset or unrecognized values leave all three unselected — no silent remap to "Khác". Save maps selection → value; **no selection sends `null`** (wire semantics: "unchanged"), preserving unset/clear behavior without a fourth option. Hủy/close discards (existing modal behavior). Other fields and the sharing toggle untouched. |

## Biology feature files committed in the same series (previously uncommitted)

Protocol: `src/Chat.Protocol/Contracts.cs`. Client: `src/Chat.Client.Core/IChatTransport.cs`, `src/Chat.Client.Infrastructure/TlsChatConnection.cs`. Server core: `src/Chat.Server.Core/Profiles/IUserProfileRepository.cs`. Infrastructure: `src/Chat.Server.Infrastructure/ChatDbContext.cs`, `EfUserProfileRepository.cs`, `Migrations/20261219120000_AddUserProfileBiology.cs` + `.Designer.cs`, `Migrations/ChatDbContextModelSnapshot.cs`. Server: `src/Chat.Server/Handlers/UserProfileMessageHandler.cs`. WPF: `ProfileWindow.xaml`, `ProfileWindow.xaml.cs`. Tests: `UserProfileHandlerTests.cs`, `FakeChatTransport.cs`, `FileTransferLoopbackTests.cs`, `RoutedTransferListenerTests.cs`.

## Implementation notes

- Server gender validation unchanged (any text ≤ 32 chars, no control chars) — the three radio values pass through as-is; no schema or sharing-rule change.
- The radio style is a local copy of the successor picker's template (WPF styles cannot be referenced across windows without a shared ResourceDictionary; a copy keeps the change minimal).
- Migration `20261219120000_AddUserProfileBiology` was already applied idempotently to `securechat_dev` and `securechat_test` in the previous session (columns + `__EFMigrationsHistory` row).

## Build result

```
dotnet build src/Chat.Client.Wpf/Chat.Client.Wpf.csproj -c Debug --nologo -v q -o obj\Debug\buildcheck
→ Build succeeded. 0 Error(s)
```
(Built to a separate output dir because dev server/WPF processes lock the normal output; temp dir deleted afterwards.)

Full-solution build + full test suite were verified green earlier in this session before the radio change (1,210 tests passed, 0 failed); per task instructions no regression was re-run after the radio-only change.

## Commits (one file per commit, verified `git diff --cached --name-only` before each)

| Hash | File | Message |
|---|---|---|
| `8642cc4` | src/Chat.Protocol/Contracts.cs | Add biology fields to user profile contracts |
| `b04c2c8` | src/Chat.Client.Core/IChatTransport.cs | Add UpdateBiologyAsync to client transport interface |
| `f72a063` | src/Chat.Client.Infrastructure/TlsChatConnection.cs | Send biology update over TLS connection |
| `3ae7c40` | src/Chat.Server.Core/Profiles/IUserProfileRepository.cs | Extend UserProfileRecord with biology fields |
| `6b6c260` | src/Chat.Server.Infrastructure/ChatDbContext.cs | Map biology columns on UserProfileEntity |
| `792b6f2` | src/Chat.Server.Infrastructure/Migrations/20261219120000_AddUserProfileBiology.cs | Add migration for user profile biology columns |
| `9c9c4bd` | src/Chat.Server.Infrastructure/Migrations/20261219120000_AddUserProfileBiology.Designer.cs | Add migration designer snapshot for biology columns |
| `f095063` | src/Chat.Server.Infrastructure/Migrations/ChatDbContextModelSnapshot.cs | Update model snapshot with biology columns |
| `cf8ce13` | src/Chat.Server.Infrastructure/EfUserProfileRepository.cs | Persist and project biology fields in EF profile repository |
| `26c37a7` | src/Chat.Server/Handlers/UserProfileMessageHandler.cs | Enforce friends-only biology visibility in profile handler |
| `78211b4` | src/Chat.Client.Wpf/ProfileWindow.xaml | Add biology summary section to profile window |
| `9aa3e32` | src/Chat.Client.Wpf/ProfileWindow.xaml.cs | Wire biology edit dialog into profile window |
| `1a7f519` | src/Chat.Client.Wpf/BiologyEditDialog.xaml | Add biology edit dialog layout with gender radios |
| `4fb8517` | src/Chat.Client.Wpf/BiologyEditDialog.xaml.cs | Implement biology dialog save flow with radio gender |
| `63093b5` | Tests/IntegrationTests/Chat.Server.Tests/UserProfileHandlerTests.cs | Add biology visibility and update handler tests |
| `cf235ee` | Tests/UnitTests/Chat.Client.Tests/FakeChatTransport.cs | Implement UpdateBiologyAsync in client transport fake |
| `828f09c` | Tests/UnitTests/Chat.Client.Tests/FileTransferLoopbackTests.cs | Implement UpdateBiologyAsync in loopback profile fake |
| `85a4215` | Tests/UnitTests/Chat.Client.Tests/RoutedTransferListenerTests.cs | Implement UpdateBiologyAsync in routed listener fake |

## Deliberately NOT staged (pre-existing unrelated changes)

`ChatApp.sln` (diagnostic project entry), `CODEBASE_EXPORT.md`, `Tests/ManualDiagnostics/`, `build_log.txt`, `export-codebase.ps1`, `server-storage/`, `server_console.log`, `temp_*.sql`, bin/obj.

## GUI verification

**GUI Not verified** — the user will test the radio behavior manually (preselection, single-select, label clicks, unset passthrough).

## Remaining risks

- A previously stored free-text gender (e.g. "male") will show all radios unselected; saving another field sends `null` for gender, so the stored value is preserved (no silent overwrite) — as specified.
- The circle radio style is duplicated from `SuccessorSelectionWindow.xaml`; a future refactor could extract it to a shared ResourceDictionary.
