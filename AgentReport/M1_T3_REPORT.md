# M1-T3 Report — Server Handler Registry and Dependency Injection

**Status: COMPLETE** — all tests pass, changes committed.

## Requirement IDs

- M1-T3: Extract message handling from `server.cs` into a handler registry with DI.

## Existing-code touchpoints

- `Chat.Server/server.cs` (legacy inline dispatch, ~390 lines removed)
- `Chat.Server/ChatHub.cs`, `Chat.Server/ClientSession.cs` (unchanged behavior; TLS invariant preserved)
- `Chat.Server/Auth/*` (repository seam introduced)

## Implementation

### Production (commit `5eecff3`)

| File | Change |
|---|---|
| `Chat.Server/Chat.Server.csproj` | Added `Microsoft.Extensions.DependencyInjection` 8.0.1, `Microsoft.Extensions.Logging` 8.0.1, `Microsoft.Extensions.Logging.Console` 8.0.1 |
| `Chat.Server/ServerServiceConfig.cs` | NEW — composition root: registers repositories, `PasswordHasher`, `AuthenticationService`, `ChatHub`, 4 handlers, `MessageDispatcher`, console logging |
| `Chat.Server/Handlers/IMessageHandler.cs` (in `MessageHandlerBase.cs`) | `IMessageHandler` interface: `MessageType` + `HandleAsync(IMessageContext, ChatMessage)` |
| `Chat.Server/Handlers/MessageHandlerBase.cs` | Base class with reflection-based `TryGetPayload<T>` required-field validation and `SendError` |
| `Chat.Server/Handlers/MessageDispatcher.cs` | Registry keyed by message type; protocol-version gate (rejects unsupported versions with an error envelope); duplicate registration throws |
| `Chat.Server/Handlers/AuthMessageHandler.cs` | `auth.login` (+ register delegation); hub join via `ResolveSession` (production `MessageContext` only) |
| `Chat.Server/Handlers/RegisterMessageHandler.cs` | `auth.register`, delegates to `AuthMessageHandler` |
| `Chat.Server/Handlers/ChatMessageHandler.cs` | `chat.send`: validate → save → broadcast (save-then-forward preserved) |
| `Chat.Server/Handlers/HistoryMessageHandler.cs` | `history.get`: limit default 50 / clamp 50, `beforeId` validation, keyset pagination (fetch limit+1, drop oldest) |
| `Chat.Server/Handlers/IMessageContext.cs` | NEW — `IMessageContext` abstraction (identity, response sending, cancellation) + production `MessageContext` wrapping `ClientSession`. **ClientSession's authenticated-TLS constructor invariant is unchanged.** |
| `Chat.Server/Auth/IAccountRepository.cs` | NEW — repository interface (M2 EF Core seam) |
| `Chat.Server/IMessageRepository.cs` | NEW — repository interface (M2 EF Core seam) |
| `Chat.Server/Auth/AccountRepository.cs`, `MessageRepository.cs` | Implement the new interfaces |
| `Chat.Server/Auth/AuthenticationService.cs` | Depends on `IAccountRepository` |
| `Chat.Server/server.cs` | Connection loop now builds `ServiceProvider`, resolves dispatcher, dispatches via `new MessageContext(session, connectionCts.Token)` |

### Tests (commit `7e81c4b`)

| File | Change |
|---|---|
| `Chat.Server.Tests/Fakes.cs` | NEW — `FakeAccountRepository`, `FakeMessageRepository` (in-memory, no PostgreSQL) |
| `Chat.Server.Tests/FakeMessageContext.cs` | NEW — in-memory `IMessageContext` recording sent envelopes |
| `Chat.Server.Tests/MessageDispatcherTests.cs` | NEW — 8 dispatcher tests (registration, unknown type, duplicate throw, version gate) |
| `Chat.Server.Tests/MessageHandlerTests.cs` | NEW — 21 handler tests (auth, chat, history, payload validation) |
| DELETED | `TestSessionFactory.cs`, `HangDiagnosticsTests.cs` (TLS harness — hang source) |

## Hang diagnosis (evidence)

The original test suite hung on a loopback TLS handshake. Diagnostic test
(`HangDiagnosticsTests`, run in isolation with 120 s timeout) measured:

```
[4ms]     Stage 2: socket pair connected
[5ms]     Stage 3: SslStreams created
[160ms]   Stage 4: certificate created
[10305ms] Stage 5: HANDSHAKE TIMED OUT (10s)
System.TimeoutException: TLS handshake did not complete in 10s
```

The TLS handshake between two loopback `SslStream`s never completes in this
environment (both async and bounded sync-path variants were tried). Socket,
streams and certificate are all fine — the handshake itself is the blocking
operation.

## Resolution

Per the remediation requirements, handler unit tests were rewritten to be
pure in-memory (no TCP, no `SslStream`, no TLS handshake, no PostgreSQL) via
the `IMessageContext` abstraction and repository fakes. The one test that
required a real joined session for hub-broadcast delivery was restructured:
the unit suite now verifies save-then-broadcast ordering (save called once
with the authenticated sender; no error sent on success). **End-to-end
broadcast delivery over real TLS connections is a documented integration-test
gap** — it cannot run in this environment because the loopback TLS handshake
hangs (evidence above).

## Build results

```
dotnet build ChatApp.sln -p:EnableWindowsTargeting=true --no-restore
Build succeeded. 0 Error(s)
```

## Test results

| Suite | Command | Result |
|---|---|---|
| Chat.Server.Tests | `dotnet test Chat.Server.Tests/Chat.Server.Tests.csproj --no-build` | **Passed! Failed: 0, Passed: 35, Total: 35** (1 s) |
| Chat.Protocol.Tests | `dotnet test Chat.Protocol.Tests/Chat.Protocol.Test.csproj --no-build` | **Passed! Failed: 0, Passed: 30, Total: 30** (238 ms) |

## Commit hashes

- `5eecff3` — Add server handler registry with DI and IMessageContext
- `7e81c4b` — Add in-memory handler and dispatcher unit tests

## Remaining risks

1. **Hub-broadcast delivery is not covered by an automated test** in this
   environment (loopback TLS handshake hangs — see evidence). Behavior was
   preserved by code inspection: `ChatMessageHandler` still calls
   `_hub.Broadcast` after a successful save, exactly as the legacy inline
   dispatch did.
2. `ResolveSession` throws for non-production `IMessageContext` on hub join —
   acceptable because hub join is inherently connection-bound; documented in
   code.
3. Unrelated working-tree changes (M1-T2 protocol files, docs, WPF csproj,
   README, `doc/` deletions, `test-output.txt`, `diag-output.txt`) remain
   unstaged and uncommitted, as required.
