# M1-T5 Report — Client Infrastructure Extraction

## Requirement
- **M0 audit M1-T5**: Move TLS networking out of WPF into `Chat.Client.Infrastructure` behind interfaces (SAD §3). Acceptance: WPF login/chat flows unchanged from user perspective.
- **User instruction**: MVVM + layered architecture targets; abstractions in `Chat.Client.Core`; TLS implementation in Infrastructure; remove obsolete plain-TCP `ChatClient`; no UI rewrite; no new P0 features; no unnecessary abstractions/dependencies.

## Changed files
| File | Change |
|---|---|
| `Chat.Client.Core/IChatTransport.cs` | **New.** `IChatTransport` abstraction + `AuthResponse` record (Application-layer interface, SAD §3). |
| `Chat.Client.Core/ChatPayload.cs` | **New.** Shared JSON payload helpers (`Create`, `ReadString`, `ReadBool`, `ReadLong`) extracted from duplicated WPF code. |
| `Chat.Client.Core/ChatClient.cs` | **Deleted.** Obsolete insecure plain-TCP implementation (requirement 7). |
| `Chat.Client.Infrastructure/Chat.Client.Infrastructure.csproj` | **New.** net8.0 class library; references Protocol + Core only. No new NuGet dependencies. |
| `Chat.Client.Infrastructure/TlsChatConnection.cs` | **New.** TLS-over-TCP `IChatTransport` implementation, moved from `Chat.Client.Wpf/ChatConnection.cs`. |
| `Chat.Client.Wpf/ChatConnection.cs` | **Deleted.** Moved to Infrastructure. |
| `Chat.Client.Wpf/MainWindow.xaml.cs` | Consumes `IChatTransport`; constructs `TlsChatConnection`; `LoginAsync`/`RegisterAsync` → `AuthenticateAsync("auth.login"/"auth.register", ...)`. |
| `Chat.Client.Wpf/ChatWindow.xaml.cs` | Field/constructor typed as `IChatTransport`; JSON helpers now from `ChatPayload`. |
| `Chat.Client.Wpf/Chat.Client.Wpf.csproj` | Adds project references to Core + Infrastructure. |
| `Chat.Client.Tests/` | **New test project**: `ChatPayloadTests.cs` (5), `ChatTransportFlowTests.cs` (9), `FakeChatTransport.cs` (in-memory `IChatTransport` fake). |
| `ChatApp.sln` | Registers `Chat.Client.Infrastructure` and `Chat.Client.Tests`. |

## Implementation
1. **Abstraction (Core)** — `IChatTransport`: `MessageReceived`, `Disconnected`, `IsConnected`, `ConnectAsync`, `AuthenticateAsync` (request-type parameter covers both login and register; 15 s result timeout preserved), `SendAsync`, `IAsyncDisposable`. One interface, justified by SAD §3 layering — no speculative abstractions.
2. **Infrastructure** — `TlsChatConnection` is the former `ChatConnection` moved nearly verbatim: TLS 1.2/1.3 only, OS certificate validation (no bypass), single receive loop, semaphore-serialized writes, pending-auth correlation by request id, disconnect drains pending auth waiters. `LoginAsync`/`RegisterAsync` collapsed into `AuthenticateAsync(requestType, ...)` — identical wire messages (`auth.login`/`auth.register` with `{username, password}`).
3. **WPF** — `MainWindow` and `ChatWindow` now depend on `IChatTransport` only. UI layout, XAML, event handlers, Vietnamese status messages, history pagination logic, presence handling: **unchanged**. `ChatPayload` replaces three copies of identical JSON helpers.
4. **Protocol compatibility** — message types, payload shapes, framing, and request-id correlation are byte-identical to the previous client; server untouched.

## Build results
```
dotnet restore ChatApp.sln
dotnet build ChatApp.sln -p:EnableWindowsTargeting=true --no-restore
→ Build succeeded. 0 Error(s)   (all 10 projects, incl. WPF on Windows)
```

## Tests
```
dotnet test Chat.Client.Tests/Chat.Client.Tests.csproj --no-build
→ Passed: 14, Failed: 0   (5 payload + 9 transport-flow)
dotnet test Chat.Server.Tests/Chat.Server.Tests.csproj --no-build
→ Passed: 50, Failed: 0   (regression)
dotnet test Chat.Protocol.Tests/Chat.Protocol.Test.csproj --no-build
→ Passed: 30, Failed: 0   (regression)
```
Client tests are pure in-memory (`FakeChatTransport` simulates register/login semantics and pushes `auth.result`): no TLS, no sockets, no PostgreSQL — per permanent testing rules. Coverage: login success/failure, register-then-login, duplicate register, chat.send recording, send-when-disconnected throws, incoming-message and disconnect events, history.get payload shape.

## Commits
- `723c487` — Extract client TLS networking into Chat.Client.Infrastructure

## Remaining risks
- **Manual WPF smoke test pending**: automated tests cover the transport contract, but an end-to-end login/chat run against a live server requires the loopback TLS handshake, which does not complete in this environment (pre-existing, diagnosed in M0). User should run one manual login + send + history check on Windows.
- `TlsChatConnection` still owns socket/TLS concerns directly; a stream-injection seam was deliberately **not** added (would be an abstraction without architectural justification at this stage).
- `Chat.Client` (console demo, plain-TCP-era) remains in the solution untouched; it is a standalone demo executable, not referenced by WPF. Candidate for removal in a later cleanup task.
- Pre-existing warning `CS8600` in `Chat.Server/Handlers/AuthMessageHandler.cs(95)` unchanged (out of task scope).

## Not done (per instruction)
- M2 not started.
