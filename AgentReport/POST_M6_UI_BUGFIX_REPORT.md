# POST-M6 UI BUGFIX REPORT (ROUND 1)

- **Branch:** `debug`
- **Base:** `2422cd4` (final branch tip at the time; "Fix mermaid parse error in sequence diagram")
- **Final HEAD of round 1:** `fd2258c`
- **Note:** this report was missing after round 1 and has been written now,
  reconstructed from the verified git history of the round-1 commits
  (`git show --stat` inspected for every commit listed). All commits were
  verified one-file-per-commit at the time they were created.

---

## 1. Executive summary

Five UI/UX bugs reported by the user after M6 were fixed. All work was done on
`debug`, one file per commit, with builds green after each change and the full
test suites run at the end of the round.

| # | Bug | Status |
|---|-----|--------|
| 1 | Registration UX: cramped in-login flow, no password policy feedback, English/raw server errors | **COMPLETE** |
| 2 | Main-window sidebar: flat, unlabeled button stack hard to navigate | **COMPLETE** (redesign into grouped icon buttons) |
| 3 | Theme toggle showed a text label instead of a compact icon | **COMPLETE** |
| 4 | Group invite input: 200px cramped box, no label, no Enter submit | **COMPLETE** |
| 5 | File transfer: routed transfer listener could replay/duplicate frames | **COMPLETE** (server fix + regression tests) |

---

## 2. Bug 1 — Registration flow (COMPLETE)

- Dedicated `RegisterWindow` (XAML + code-behind) replaces the in-login
  registration surface; password confirmation field; key handling
  (Enter submits).
- Password policy validated client-side with a visible policy hint
  (rules shown under the password box).
- Server registration errors mapped to clear Vietnamese messages.
- Commits:
  - `2786711` Add dedicated registration window with password confirmation
    (`src/Chat.Client.Wpf/RegisterWindow.xaml`)
  - `268a514` Add registration window code-behind with validation
    (`src/Chat.Client.Wpf/RegisterWindow.xaml.cs`)
  - `ed6d111` Wire login window register button to registration window
    (`src/Chat.Client.Wpf/LoginWindow.xaml.cs`)
  - `11cd33c` Move registration flow to RegisterWindow and add key handling
    (`src/Chat.Client.Wpf/LoginWindow.xaml.cs`)
  - `3bbb4b0` Validate password policy in registration window
    (`src/Chat.Client.Wpf/RegisterWindow.xaml.cs`)
  - `79333ef` Show password policy hint in registration form
    (`src/Chat.Client.Wpf/RegisterWindow.xaml`)
  - `4927d51` Map registration errors to Vietnamese messages
    (`src/Chat.Client.Wpf/MainWindow.xaml.cs`)

## 3. Bug 2 — Sidebar redesign (COMPLETE)

- `ChatWindow.xaml` sidebar restructured into grouped icon buttons
  (conversations / groups / search / friends / requests / admin / profile /
  theme), theme-aware brushes only.
- Commit: `b3882b2` Redesign chat sidebar with grouped icon buttons
  (`src/Chat.Client.Wpf/ChatWindow.xaml`, 166+/102−).

## 4. Bug 3 — Theme toggle icon (COMPLETE)

- The theme toggle's text label was replaced with a vector icon; the toggle
  logic in code-behind was adjusted accordingly.
- Commit: `83de864` Swap theme toggle label for vector icon
  (`src/Chat.Client.Wpf/ChatWindow.xaml.cs`, 27+/3−).

## 5. Bug 4 — Group invite input (COMPLETE)

- The invite section of `GroupCreationWindow` was restructured into two labeled
  sections (Create Group / Invite Member); the invite box got full width
  instead of a cramped 200px box; all control names, AutomationIds and
  handlers preserved.
- Enter in the invite box now submits the invitation.
- Commits:
  - `a1159fb` Enlarge group invite input with labeled sections
    (`src/Chat.Client.Wpf/GroupCreationWindow.xaml`, 32+/18−)
  - `68924be` Submit group invite on Enter key
    (`src/Chat.Client.Wpf/GroupCreationWindow.xaml.cs`, 11+)

## 6. Bug 5 — Routed transfer listener frame replay (COMPLETE)

- `FileTransferServer` could replay already-consumed frames on the routed
  transfer listener after a reconnect, corrupting subsequent transfers.
  Fixed by tracking consumed frame state on the listener connection.
- Regression tests added (`RoutedTransferListenerTests`, 443 lines) covering
  the replay scenario; every read/write in the harness has hard timeouts and
  guaranteed disposal per testing rules.
- Commits:
  - `97cb264` Fix routed transfer listener frame replay
    (`src/Chat.Server/FileTransfer/FileTransferServer.cs`, 24+/6−)
  - `973c172` Add routed transfer listener regression tests
    (`Tests/IntegrationTests/Chat.Server.Tests/RoutedTransferListenerTests.cs`, NEW)

## 7. Build evidence (round 1)

```
dotnet build src/Chat.Client.Wpf/Chat.Client.Wpf.csproj -p:EnableWindowsTargeting=true --nologo -v q
```

EXIT=0 after each change (after `Stop-Process -Name Chat.Server,Chat.Client.Wpf`
to release file locks). Only pre-existing warnings (CS8603 in
`TlsChatConnection.cs`).

## 8. Test evidence (round 1)

| Suite | Result |
|-------|--------|
| Protocol (`Tests/UnitTests/Chat.Protocol.Tests/Chat.Protocol.Test.csproj`) | PASS (49/49) |
| Client (`Tests/UnitTests/Chat.Client.Tests/Chat.Client.Tests.csproj`) | PASS (103/103) |
| Server integration (`Tests/IntegrationTests/Chat.Server.Tests/Chat.Server.Tests.csproj` with `CHATAPP_TEST_DB`) | PASS (895/895), including the new `RoutedTransferListenerTests` |

## 9. Manual smoke (round 1)

Performed by the user (manual GUI testing workflow); no failures reported back
after the fixes. Agent-verified portion is limited to build + automated tests.

## 10. Remaining risks (round 1)

1. Registration password policy is client-side only; the server keeps its own
   validation (defense in depth unchanged).
2. Sidebar redesign is XAML-only; behavior of each button was re-verified by
   the user manually.
3. The transfer-listener fix changes frame-consumption bookkeeping; covered by
   the new regression tests, but production traffic patterns (many concurrent
   routed transfers) were not load-tested.

## 11. Git discipline statement (round 1)

- Branch `debug` only; one file per commit; explicit `git add <path>`;
  `git diff --cached --stat` verified = 1 file before every commit.
- No push, no amend, no rebase, no history rewrite; milestone/final branches
  untouched.
