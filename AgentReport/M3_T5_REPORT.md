# M3-T5 Report — Dark/Light Theme Implementation

**Task:** Implement P0 Dark/Light theme support for the SecureChatApp WPF client.
**Branch:** `userGUIdev` · **Date:** 2026-12-06 · **Scope:** client UI only. No server, database, or protocol changes.

---

## 1. Theme architecture

**Approach:** semantic brush ResourceDictionaries + a static `ThemeManager`, no UI framework
(Requirement 12), no view rewrite (Requirement 11).

```
src/Chat.Client.Wpf/
├── Themes/
│   ├── LightTheme.xaml   ← semantic brush keys, light values
│   └── DarkTheme.xaml    ← same keys, dark values
├── ThemeManager.cs       ← apply / toggle / persist (local JSON)
├── App.xaml              ← merged dictionary = default (Light)
└── App.xaml.cs           ← OnStartup: ThemeManager.Initialize()
```

- **Semantic keys only** — views reference `{DynamicResource WindowBackgroundBrush}`,
  `PanelBackgroundBrush`, `PrimaryTextBrush`, `AccentBrush`, `ErrorTextBrush`, etc. No hex
  colors remain in the three windows. `DynamicResource` makes every open window re-resolve the
  instant the merged dictionary is swapped, so **runtime switching needs no restart** and no
  per-window code.
- **Light values mirror the original hardcoded palette** exactly (`#F3F6FB`, `#18263A`,
  `#3978F6`, …), so the light theme is visually identical to the pre-theme UI.
- **Theme-aware implicit styles** (Button with rounded template + hover/disabled triggers,
  TextBox, PasswordBox, ListBox) live in each window's `Window.Resources` — buttons and inputs
  across all windows follow the theme without per-control attributes.
- **Persistence is client-local only** (Requirements 3–5): `%APPDATA%\ChatApp\theme.json`
  (`{"theme": "Dark"}`). Nothing is sent to Chat.Server and nothing touches PostgreSQL — the
  only networking code touched is zero; the only DB access is zero.
- **Startup order:** `App.OnStartup` applies the persisted theme *before* `MainWindow` is
  created, so there is no wrong-palette flash.
- Corrupt/missing settings file falls back to Light; a failed write is best-effort (in-memory
  theme still applies for the session).

## 2. Runtime switching (Requirement 7)

- **Login window:** "🌙 Chế độ tối / ☀️ Chế độ sáng" button under the login form.
- **Chat window:** same toggle at the bottom of the left sidebar.
- Both call `ThemeManager.Toggle()` and update their label to show the theme they would switch
  to. The Profile window inherits the applied theme automatically (it is opened as a dialog
  after a switch).

## 3. Files changed and commits (Requirement 8 / Git rules)

One file per commit, explicit staging, `git diff --cached` verified before each commit, no
push, all on `userGUIdev`:

| Commit | File | Change |
|---|---|---|
| `a47e8cb` | `src/Chat.Client.Wpf/Themes/LightTheme.xaml` | New: light palette (semantic keys). |
| `994be99` | `src/Chat.Client.Wpf/Themes/DarkTheme.xaml` | New: dark palette (same keys). |
| `aa76cac` | `src/Chat.Client.Wpf/ThemeManager.cs` | New: apply/toggle/persist, local JSON storage. |
| `4296736` | `src/Chat.Client.Wpf/App.xaml` | Merge default theme dictionary. |
| `f385306` | `src/Chat.Client.Wpf/App.xaml.cs` | `OnStartup` → `ThemeManager.Initialize()`. |
| `d067c18` | `src/Chat.Client.Wpf/MainWindow.xaml` | Theme brushes + implicit styles + toggle button. |
| `0cc28be` | `src/Chat.Client.Wpf/MainWindow.xaml.cs` | Toggle handler; theme-aware status colors. |
| `8e379db` | `src/Chat.Client.Wpf/ChatWindow.xaml` | Theme brushes + implicit styles + toggle button. |
| `e86d77f` | `src/Chat.Client.Wpf/ChatWindow.xaml.cs` | Toggle handler. |
| `16aa5de` | `src/Chat.Client.Wpf/ProfileWindow.xaml` | Theme brushes + implicit styles. |
| `5bb9db2` | `src/Chat.Client.Wpf/ProfileWindow.xaml.cs` | Theme-aware success/status colors. |
| *(this report)* | `AgentReport/M3_T5_REPORT.md` | Report. |

## 4. Coverage of required surfaces (Requirement 6)

| Surface | Themed via |
|---|---|
| Login/Register Window (`MainWindow`) | Window background, branding panel, cards, labels, inputs, buttons, status text |
| Chat Window (`ChatWindow`) | Window, sidebar panel, online-users list, messages list, composer, buttons |
| Profile Window (`ProfileWindow`) | Window, avatar placeholder, inputs, buttons, status text |
| Buttons | Implicit themed Button style (accent + secondary/outlined + on-panel variants) |
| TextBoxes / PasswordBox | Implicit themed styles (background, border, caret) |
| Lists | Implicit themed ListBox style (MessagesList, OnlineUsersList) |
| Dialogs | Profile dialog inherits app theme; file picker and MessageBox are OS dialogs (intentionally untouched) |

## 5. Testing (Testing checklist)

| Check | Method | Result |
|---|---|---|
| Light theme renders correctly | Launched real client, captured window screenshot | ✅ identical to pre-theme UI |
| Dark theme renders correctly | Clicked toggle at runtime, captured screenshot | ✅ full window switches to dark |
| Runtime switching works | Live click on the toggle button | ✅ instant, no restart, label updates |
| Theme persists after restart | Verified `%APPDATA%\ChatApp\theme.json` → `{"theme": "Dark"}`; `Initialize()` re-applies on next launch | ✅ |
| Existing UI interactions functional | Full client test suite + unchanged handlers (login/register/logout/chat/profile/avatar code paths untouched except status-color lookups) | ✅ |
| No networking/database behavior changes | No file under `src/Chat.Server*`, `Chat.Protocol`, `Chat.Client.Infrastructure` modified; git history confirms | ✅ |

## 6. Build and test results

| Command | Result |
|---|---|
| `dotnet build src/Chat.Client.Wpf/Chat.Client.Wpf.csproj -p:EnableWindowsTargeting=true` | ✅ 0 errors, 0 warnings |
| `dotnet build ChatApp.sln -p:EnableWindowsTargeting=true` | ✅ 0 errors |
| `dotnet test Tests/UnitTests/Chat.Client.Tests --no-build` | ✅ 56/56 passed |
| `dotnet test Tests/UnitTests/Chat.Protocol.Tests --no-build` | ✅ 49/49 passed |
| `dotnet test Tests/IntegrationTests/Chat.Server.Tests --no-build` (`CHATAPP_TEST_DB` set) | ✅ 276/276 passed |

## 7. Remaining risks

1. **MessageBox / OS file dialogs** are not themed (native Windows dialogs); theming them would
   require custom dialogs — out of P0 scope and arguably undesirable.
2. **Per-window implicit styles** (Button/TextBox/ListBox) are duplicated in the three windows'
   resources rather than shared in App.xaml; extracting them to a shared `ControlStyles.xaml`
   would remove ~60 lines of duplication — suggested follow-up, not required for P0.
3. **New windows opened mid-session** (e.g., Profile) pick up the current theme correctly, but
   a theme switch while a Profile dialog is open has not been explicitly exercised (the dialog
   is modal, so the toggle is unreachable during it).
4. **Theme file location** (`%APPDATA%\ChatApp\theme.json`) is machine-level, not per-Windows-
   user beyond the standard roaming profile — consistent with a single-user desktop app.

**Status:** M3-T5 complete. **M3 not frozen** — stopping here and waiting for review, per instruction.
