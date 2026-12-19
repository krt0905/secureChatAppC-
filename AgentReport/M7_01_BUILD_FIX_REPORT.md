# M7-01 Build Fix Report — run-dev.ps1 build failure

## Task
Fix the `ChatApp.sln` build failure (exit 1 in `.\run-dev.ps1`) introduced by the
`Tests/ManualDiagnostics` diagnostic projects added during the M7-01 Twemoji
reaction-asset verification.

## Requirement IDs / Touchpoints
- M7-01 (reaction UI asset verification tooling) — build infrastructure only.
- No production code touched: reaction UI (`ConversationView.xaml(.cs)`), protocol,
  and server code are unchanged.

## Root Cause
Two independent problems:

1. **DiagGroupVisibility compiled the nested project's sources.**
   `Tests/ManualDiagnostics/DiagGroupVisibility.csproj` (plain `net8.0`, no WPF)
   uses the SDK default `**/*.cs` compile glob, which is recursive and does not
   respect `.gitignore`. It therefore pulled in:
   - `PackUriResolutionCheck\Program.cs` → `CS0234: 'System.Windows.Media' does
     not exist` (no WPF reference in this project).
   - `PackUriResolutionCheck\obj\Debug\net8.0-windows\*.cs` (generated
     AssemblyInfo/AssemblyAttributes) → 8× `CS0579 duplicate attribute` errors.
   Confirmed with `dotnet msbuild ... -getItem:Compile`: the evaluated `Compile`
   item list contained the nested project's files, defined by
   `Microsoft.NET.Sdk.DefaultItems.props`.

2. **PackUriResolutionCheck used a fragile HintPath reference.**
   `<Reference Include="Chat.Client.Wpf"><HintPath>..\Chat.Client.Wpf\obj\buildcheck\Chat.Client.Wpf.dll</HintPath></Reference>`
   pointed at a temporary buildcheck output directory that is deleted during
   cleanup → `MSB3245` (could not resolve) whenever the directory did not exist.

## Fix
1. `Tests/ManualDiagnostics/DiagGroupVisibility.csproj` — added
   `<Compile Remove="PackUriResolutionCheck\**\*.cs" />` so the default glob no
   longer reaches into the nested project.
2. `Tests/ManualDiagnostics/PackUriResolutionCheck/PackUriResolutionCheck.csproj` —
   replaced the HintPath `<Reference>` with
   `<ProjectReference Include="..\..\..\src\Chat.Client.Wpf\Chat.Client.Wpf.csproj" />`
   (three levels up: `Tests\ManualDiagnostics\PackUriResolutionCheck\` → repo root).
   The runtime check in `Program.cs` still loads the DLL from
   `src/Chat.Client.Wpf/obj/buildcheck` at run time, which is unchanged and
   correct for its purpose (the check must be run after building to buildcheck).

## Build Evidence
- `dotnet build Tests/ManualDiagnostics/DiagGroupVisibility.csproj --nologo -v q`
  → **Build succeeded. 0 Warning(s). 0 Error(s).**
- `dotnet build ChatApp.sln -p:EnableWindowsTargeting=true --nologo -v q`
  → **Build succeeded. 10 Warning(s). 0 Error(s).**
  All 10 warnings are `NU1900` (NuGet vulnerability data unreachable via the
  corporate proxy) — pre-existing, non-fatal, unrelated to this fix.

## Tests
- No unit/integration tests affected; this is build-infrastructure-only.
- Full solution build (which includes all test projects compiling) is green.

## Commits (one file per commit)
| Commit | File |
|---|---|
| `9d52cdc` | `Tests/ManualDiagnostics/DiagGroupVisibility.csproj` |
| `e6fec6f` | `Tests/ManualDiagnostics/PackUriResolutionCheck/PackUriResolutionCheck.csproj` |
| (this commit) | `AgentReport/M7_01_BUILD_FIX_REPORT.md` |

## Remaining Risks
- `NU1900` warnings persist due to the corporate proxy blocking
  `api.nuget.org` — cosmetic, non-fatal.
- `PackUriResolutionCheck`'s *runtime* check still expects
  `src/Chat.Client.Wpf/obj/buildcheck/Chat.Client.Wpf.dll` to exist; rebuild to
  buildcheck before running the check manually (unchanged behavior, documented
  in the project).
- `AgentReport/CODEBASE_EXPORT.md` remains untracked (user-managed).
