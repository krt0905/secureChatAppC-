# M1-T2 Task Report — Strongly Typed Protocol DTOs and Protocol Versioning

**Date:** 2026-12-04
**Branch:** `userGUIdev`
**Task:** M1-T2 (approved M1 plan) — typed DTOs + protocol version support, additive only
**Status:** ✅ Complete — awaiting user review. **M1-T3 NOT started.**

---

## 1. Requirement IDs & Existing-Code Touchpoints

- **SDD/SAD M1:** "Typed protocol" — introduce strongly typed contracts without changing the wire format.
- **Existing touchpoints inspected:** `Chat.Protocol/chatMessage.cs` (envelope), `MessageFraming.cs` (framing), `server.cs` (anonymous-object payloads, `CreateMessage<T>`), `client.cs`, `Chat.Client.Wpf/ChatConnection.cs`, `ChatWindow.xaml.cs`.
- **Verified:** all legacy payload field names come from anonymous objects serialized with camelCase JSON (`JsonSerializer.Serialize(payload)` default options in server/client produce camelCase via `JsonNamingPolicy.CamelCase` in framing options).

## 2. Files Changed

| File | Change | Nature |
|---|---|---|
| `Chat.Protocol/Contracts.cs` | **NEW** — typed DTO records + `ChatMessageExtensions` (`Create`, `GetPayload<T>`, `TryGetPayload<T>`, `SerializerOptions`) | Additive |
| `Chat.Protocol/MessageTypes.cs` | **NEW** — canonical wire type-string constants (`auth.register`, `auth.login`, `auth.result`, `chat.send`, `chat.receive`, `chat.system`, `history.get`, `history.result`, `presence.list`, `presence.changed`, `error`) | Additive |
| `Chat.Protocol/ProtocolVersion.cs` | **NEW** — `V1`, `Current`, `MaxSupported`, `IsSupported(int)` | Additive |
| `Chat.Protocol/chatMessage.cs` | **MODIFIED** — added `Version` property, default `ProtocolVersion.V1` | Backward-compatible |
| `Chat.Protocol.Tests/TypedContractTests.cs` | **NEW** — 24 tests (see §6) | Additive |

**Explicitly NOT changed (per instructions):**
- `MessageFraming.cs` — untouched; 4-byte big-endian length-prefix framing identical.
- `server.cs`, `client.cs`, `ChatConnection.cs`, `ChatWindow.xaml.cs` — untouched; they still build anonymous-object payloads. DTOs are additive; nothing existing reads them yet (adoption happens in M1-T3+ handler extraction).
- `ChatMessage` class kept (not removed); TCP/TLS code untouched.

## 3. DTOs Introduced

| DTO | Wire type | Fields (camelCase on wire) |
|---|---|---|
| `Contracts.AuthRequest` | `auth.register` / `auth.login` | `username`, `password` |
| `Contracts.AuthResult` | `auth.result` | `success`, `code`, `message`, `username?` |
| `Contracts.ChatSend` | `chat.send` | `text` |
| `Contracts.ChatReceived` | `chat.receive` | `messageId`, `sender`, `text`, `sentAtUtc` |
| `Contracts.ChatSystem` | `chat.system` | `text` |
| `Contracts.HistoryGet` | `history.get` | `limit`, `beforeId?` |
| `Contracts.HistoryItem` | (row in `history.result`) | `messageId`, `sender`, `text`, `sentAtUtc` |
| `Contracts.HistoryResult` | `history.result` | `messages`, `hasMore` |
| `Contracts.PresenceList` | `presence.list` | `users` |
| `Contracts.PresenceChanged` | `presence.changed` | `username`, `online` |
| `Contracts.ErrorPayload` | `error` | `message` |

## 4. Compatibility Strategy

1. **Envelope versioning:** `ChatMessage.Version` defaults to `V1`. Legacy JSON without a `version` field deserializes to `V1` — verified by test `LegacyEnvelope_WithoutVersionField_DeserializesAsV1`.
2. **Wire compatibility:** `ChatMessageExtensions.Create<T>` serializes DTOs with camelCase naming policy, producing byte-identical JSON to the legacy anonymous objects — proven by `TypedDto_MatchesLegacyAnonymousObjectJson` (raw-text equality against the exact `server.cs` history payload shape).
3. **Reverse direction:** legacy anonymous-object payloads deserialize into typed DTOs — proven by `TypedDto_ReadsLegacyAnonymousObjectPayload` / `TypedDto_ReadsLegacyHistoryPayload`.
4. **Framing untouched:** versioned envelopes pass through `MessageFraming` unchanged — proven by `VersionedEnvelope_PassesThroughFraming`.
5. **Version gate:** `ProtocolVersion.IsSupported` accepts V1 (and absent→V1); rejects 0 and >MaxSupported. Future versions must negotiate before use (documented in `ProtocolVersion` remarks).
6. **Known .NET 8 limitation (documented + tested):** `System.Text.Json` binds missing JSON properties to defaults for record positional parameters without throwing. Tests `GetPayload_OnWrongShape_MissingPropertyBindsToDefault` and `TryGetPayload_OnWrongShape_MissingPropertyReturnsDto` pin this behavior so callers know to validate required fields; a future .NET upgrade with `RespectNullableAnnotations` will surface here.

## 5. Build Results (exact commands)

| Step | Command | Result |
|---|---|---|
| Build | `dotnet build ChatApp.sln -p:EnableWindowsTargeting=true --no-restore` | ⚠️ first run: 3× `NETSDK1064` stale-restore errors (test/server projects) — environment issue, not code |
| Restore | `dotnet restore ChatApp.sln -p:EnableWindowsTargeting=true` | ✅ |
| Build | `dotnet build ChatApp.sln -p:EnableWindowsTargeting=true --no-restore` | ✅ **8/8 projects succeeded**, including `Chat.Client.Wpf` (Windows) — 0 warnings, 0 errors |

## 6. Test Results (exact commands)

| Suite | Command | Result |
|---|---|---|
| Protocol | `dotnet test Chat.Protocol.Tests/Chat.Protocol.Test.csproj --no-build` | ✅ **30/30 passed** (3.6 s) — 6 pre-existing framing tests + 24 new `TypedContractTests` |
| Server | `dotnet test Chat.Server.Tests/Chat.Server.Tests.csproj --no-build` | ✅ **3/3 passed** (4.0 s) — regression unchanged from M0/M1-T1 baseline |

**New test coverage (24 tests):**
- DTO round-trips: `AuthRequest`, `AuthResult` (incl. null username), `ChatSend`, `ChatReceived`, `HistoryGet` (with/without cursor), `HistoryResult`, `PresenceChanged`, `ErrorPayload`
- JSON compatibility: exact legacy field names, byte-identical legacy anonymous-object JSON, legacy payload → typed DTO (auth + history)
- Version handling: default version, legacy unversioned JSON → V1, versioned round-trip, `IsSupported` in/out of range, versioned envelope through framing
- Error handling: wrong-shape payload (documented .NET 8 behavior), malformed JSON, null payload
- Guard: `MessageTypes_MatchLegacyWireStrings` pins all 11 wire strings

## 7. Remaining Risks

| Risk | Severity | Note |
|---|---|---|
| DTOs not yet consumed by client/server | Info | Intentional — adoption is M1-T3 (server handler extraction) / M1-T4+. Until then, typed and anonymous paths coexist; `MessageTypes` constants are not yet referenced by runtime dispatch. |
| Missing-property leniency on .NET 8 | Low | Wrong-shaped JSON binds defaults instead of throwing. Pinned by tests; callers must validate required fields. Revisit on .NET 9+ (`RespectNullableAnnotations`). |
| `Version` field now emitted on new envelopes | Low | New envelopes include `"version":1`; legacy peers ignore unknown JSON properties (System.Text.Json default), so old clients/servers remain compatible. Verified by framing round-trip tests. |
| `Chat.Client.Core` still contains insecure plain-TCP `ChatClient` | Accepted | Unchanged from M1-T1; rewrite deferred to M1-T5. |

## 8. Behavior Impact

**None at runtime.** No existing code path reads the new types; the only modified existing file (`chatMessage.cs`) adds a defaulted property that serializes as an extra JSON field legacy peers ignore. Framing, TLS, dispatch, and all client/server behavior are byte-identical.

---

*End of M1-T2 report. Stopping here per instruction — awaiting review before M1-T3.*
