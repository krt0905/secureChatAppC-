# M7-01: Fix reaction UI with Twemoji

Branch: `milestone7` | WPF UI only | Date: 2026-12-19

## Requirement

Replace the (blank-rendering) Unicode-glyph reaction UI with locally
packaged Twemoji color PNG assets, fix the right-click popup and the
per-message badge, and verify asset resolution from the built
application.

## Root cause of the blank popup

The previous popup rendered emoji as Unicode glyphs in TextBlocks.
On the affected machine the Segoe UI Emoji COLR path produced blank
items in the popup. This task removes the glyph path entirely: the
popup and badge now render embedded PNG images, so rendering no
longer depends on any emoji font.

## Twemoji version and attribution

- Source: https://github.com/jdecked/twemoji
- Pinned release: **v17.0.3** (commit `b6b55fef1e8636b540a6d016a4729ca8cdf2e60b`)
- Assets: unmodified `assets/72x72/<codepoint>.png` copies
- License: CC-BY 4.0 (graphics)
- Attribution location: `src/Chat.Client.Wpf/Assets/Emoji/README.md`
  (upstream URL, pinned version, per-file codepoint mapping, copyright
  and CC-BY 4.0 notice, "Modified: none" statement). Also referenced
  from the csproj `<Resource>` comment.

## Changed files

| File | Change |
|---|---|
| `src/Chat.Client.Wpf/Chat.Client.Wpf.csproj` | Six PNGs embedded as WPF `<Resource>` items (pack-URI addressable). |
| `src/Chat.Client.Wpf/Assets/Emoji/thumbsup.png` | 👍 (1f44d) |
| `src/Chat.Client.Wpf/Assets/Emoji/heart.png` | ❤️ (2764) |
| `src/Chat.Client.Wpf/Assets/Emoji/joy.png` | 😂 (1f602) |
| `src/Chat.Client.Wpf/Assets/Emoji/openmouth.png` | 😮 (1f62e) |
| `src/Chat.Client.Wpf/Assets/Emoji/cry.png` | 😢 (1f622) |
| `src/Chat.Client.Wpf/Assets/Emoji/rage.png` | 😡 (1f621) |
| `src/Chat.Client.Wpf/Assets/Emoji/README.md` | Version + CC-BY 4.0 attribution. |
| `src/Chat.Client.Wpf/ConversationView.xaml.cs` | `ReactionEmojiImageSources` map (reaction code → pack URI) + `ReactionImageSource` helper — the SINGLE mapping used by both popup and badge; `ReactionEmojiSourceConverter` (XAML); popup items now host 24 DIP `Image`s (36×34 DIP click targets, consistent spacing); removed the Segoe UI Emoji glyph path. |
| `src/Chat.Client.Wpf/ConversationView.xaml` | Badge chips now render a 16 DIP `Image` (via converter) + count TextBlock; converter resource declared. |
| `Tests/ManualDiagnostics/PackUriResolutionCheck/` (new) | Diagnostic console project that resolves all six pack URIs from the built assembly (asset-resolution check). |
| `ChatApp.sln` | Registers the check project under ManualDiagnostics. |

## Behavior preserved

- Right-click trigger on eligible TEXT/ATTACHMENT rows, PRIVATE and
  GROUP; date separators/SYSTEM rows excluded.
- Add / replace / click-the-same-to-remove semantics (explicit
  desired-state; server never toggles).
- Viewer's current reaction highlighted with the translucent amber
  background — behind the image, so colors are not obscured.
- Escape + click-away dismissal; no empty actions section; no Delete.
- Badge anchored to the bubble's bottom edge (incoming → bottom-right
  outside, own → bottom-left outside), 18 px reserved space, hidden
  when no reactions, counts + viewer highlight kept.
- No changes to reaction logic, authorization, protocol, database, or
  realtime behavior.

## Build result

```
dotnet build src/Chat.Client.Wpf/Chat.Client.Wpf.csproj -o src/Chat.Client.Wpf/obj/buildcheck
Build succeeded.
    0 Warning(s)
    0 Error(s)
```

(Alternate output dir used because running Chat.Server /
Chat.Client.Wpf processes lock the default output; dir deleted after.)

## Asset-resolution check (separate from build)

Diagnostic run (real .NET 8 WPF runtime, pack scheme registered the
same way a running app registers it):

```
dotnet run --project Tests/ManualDiagnostics/PackUriResolutionCheck
Build dir: ...\src\Chat.Client.Wpf\obj\buildcheck
RESOLVED: thumbsup.png (72x72)
RESOLVED: heart.png (72x72)
RESOLVED: joy.png (72x72)
RESOLVED: openmouth.png (72x72)
RESOLVED: cry.png (72x72)
RESOLVED: rage.png (72x72)

ALL SIX REACTION ASSETS RESOLVE FROM THE BUILT APPLICATION
```

Additionally, `Chat.Client.Wpf.g.resources` in the built assembly was
enumerated: all six `assets/emoji/*.png` entries are embedded.

## GUI verification

**NOT verified** — the agent did not perform manual GUI testing. The
user tests the popup and badge rendering manually.

## Commits (milestone7)

| Commit | File |
|---|---|
| `5878d06` | `src/Chat.Client.Wpf/Chat.Client.Wpf.csproj` |
| `f2d8987` | `src/Chat.Client.Wpf/Assets/Emoji/thumbsup.png` |
| `73f2619` | `src/Chat.Client.Wpf/Assets/Emoji/heart.png` |
| `90052a9` | `src/Chat.Client.Wpf/Assets/Emoji/joy.png` |
| `82e4f07` | `src/Chat.Client.Wpf/Assets/Emoji/openmouth.png` |
| `045b780` | `src/Chat.Client.Wpf/Assets/Emoji/cry.png` |
| `b0a9154` | `src/Chat.Client.Wpf/Assets/Emoji/rage.png` |
| `61b99d4` | `src/Chat.Client.Wpf/Assets/Emoji/README.md` |
| `43e28c6` | `src/Chat.Client.Wpf/ConversationView.xaml` |
| `e442f6d` | `src/Chat.Client.Wpf/ConversationView.xaml.cs` |
| `c3886c0` | `Tests/ManualDiagnostics/PackUriResolutionCheck/PackUriResolutionCheck.csproj` |
| `e545ea7` | `Tests/ManualDiagnostics/PackUriResolutionCheck/Program.cs` |
| `1159b74` | `ChatApp.sln` |

## Remaining risks

- Visual quality (sizing, spacing, highlight contrast) is unverified —
  manual GUI testing pending.
- The pack-URI check project references the buildcheck output path;
  it must be rebuilt (`dotnet build … -o obj/buildcheck`) before the
  check can run again.
- Unrelated untracked file `AgentReport/CODEBASE_EXPORT.md` left
  untouched.
