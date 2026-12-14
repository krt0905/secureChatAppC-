# M4-T6 Report — Conversation List (P0 MSG-03)

**Milestone:** M4 — Private Messaging & Conversation List
**Task:** M4-T6 — Conversation List
**Branch:** `userGUIdev`
**Status:** COMPLETED — awaiting review (M4 NOT frozen; stopped after M4-T6 per instruction)

---

## 1. Requirement IDs and Existing-Code Touchpoints

| Requirement | Source | Implementation |
|---|---|---|
| P0 MSG-03 | SRS — Conversation List | `conversations.list` / `conversations.list_result` message pair |
| BR-1 (auth) | M4-T6 rule 1 | Handler rejects unauthenticated envelopes (`unauthorized`) |
| BR-2 (own conversations only) | M4-T6 rule 2 | Repository filters by âcccative membership (`LeftAt == null`) of the **server-resolved** caller id |
| BR-3 (no cross-user exposure) | M4-T6 rule 3 | Caller identity from `context.AuthenticatedUsername` → `IAccountRepository`; no client-supplied userId |
| BR-4 (row fields) | M4-T6 rule 4 | `ConversationListItem(ConversationId, OtherUsername, OtherDisplayName, AvatarPath, LastMessagePreview, LastMessageAtUtc)` |
| BR-5 (ordering) | M4-T6 rule 5 | `LastMessageAtUtc DESC, ConversationId DESC` in `EfConversationRepository` |
| BR-6 (empty conversations listed) | M4-T6 rule 6 | `FirstOrDefault` subqueries → null preview/timestamp; row still returned |
| BR-7 (no duplicates) | M4-T6 rule 7 | Reuses canonical PRIVATE pair (`UserLowId`/`UserHighId`, `UX_conversations_private_pair`); verified by reuse test |
| BR-8 (open reuses M4-T5) | M4-T6 rule 8 | `ConversationListWindow` opens existing `PrivateChatWindow` with `conversationId` |
| BR-9 (blocking keeps row) | M4-T6 rule 9 | Blocking deliberately NOT a list filter; verified by integration test |
| BR-10 (history preserved) | M4-T6 rule 10 | Read-only query (`AsNoTracking`); no writes anywhere in the flow |

**Existing-code touchpoints:** `MessageTypes`/`Contracts` (protocol), `IConversationRepository`/`EfConversationRepository` (data), `MessageDispatcher` + `ServerServiceConfig` (routing/DI), `IChatTransport`/`TlsChatConnection` (client transport + correlation whitelist), `ChatWindow`/`PrivateChatWindow` (WPF), existing test fakes.

## 2. Architecture Changes

- **Protocol:** two new message types (`conversations.list`, `conversations.list_result`) and three DTOs (`ConversationsListRequest`, `ConversationListItem`, `ConversationsListResult`). No changes to existing messages — backward compatible.
- **Server:** one new handler `ConversationsListHandler` (one message type per handler, per convention), registered in **both** DI lists in `ServerServiceConfig` (concrete + `IMessageHandler`). New repository method `ListPrivateConversationsAsync(accountId)` returning `ConversationSummary` records.
- **Data access:** single query on `conversations` filtered by `Type == 'PRIVATE'`, `DeletedAt == null`, and active membership of the caller. Other-participant identity and profile data via correlated subqueries on `conversation_members`/`accounts`/`user_profiles`; last message via correlated subquery on `messages` (`ConversationId == c.Id`, `DeletedAt == null`, newest by `Id`). Ordering applied in memory after materialization. **No schema changes.**
- **Client:** `ListConversationsAsync` added to `IChatTransport`; `TlsChatConnection` implements it via the existing 15 s request/response correlation (`SendProfileRequestAsync`) and `conversations.list_result` is whitelisted in the read loop so responses correlate (unsolicited pushes like `private.received` remain excluded). New `ConversationListWindow` dialog; new sidebar button in `ChatWindow`.
- **Security:** authorization enforced server-side only; caller id resolved from the authenticated session, never from the client payload. TLS validation and the bidirectional block policy for sends are untouched.

## 3. Implementation Summary

### Server
- `src/Chat.Protocol/MessageTypes.cs` — `ConversationsList` / `ConversationsListResult` constants.
- `src/Chat.Protocol/Contracts.cs` — request/item/result DTOs.
- `src/Chat.Server.Core/IConversationRepository.cs` — `ListPrivateConversationsAsync` + `ConversationSummary` record.
- `src/Chat.Server.Infrastructure/EfConversationRepository.cs` — query implementation; normalizes `default(DateTimeOffset)` from `FirstOrDefault` back to `null` for message-less conversations; blocking not a filter (BR-9).
- `src/Chat.Server/Handlers/ConversationsListHandler.cs` — unauthenticated → `unauthorized`; unknown caller → `unauthorized`; `DbException`/`InvalidOperationException` → `unavailable`; success maps summaries to contract items; preserves envelope `RequestId`.
- `src/Chat.Server/ServerServiceConfig.cs` — DI registration (both lists).

### Client
- `src/Chat.Client.Core/IChatTransport.cs` — `ListConversationsAsync` signature.
- `src/Chat.Client.Infrastructure/TlsChatConnection.cs` — implementation + read-loop whitelist entry for `conversations.list_result`.
- `src/Chat.Client.Wpf/ConversationListWindow.xaml` — theme-aware dialog (semantic `DynamicResource` brushes only; Dark/Light preserved), avatar placeholder, username, display name, preview, timestamp, "Mở" button, double-click support. AutomationIds: `ConversationListStatus`, `ConversationsList`, `OpenConversationButton`.
- `src/Chat.Client.Wpf/ConversationListWindow.xaml.cs` — loads via `ListConversationsAsync`, Vietnamese error mapping, opens `PrivateChatWindow(connection, myUsername, otherUsername, conversationId)` (BR-8).
- `src/Chat.Client.Wpf/ChatWindow.xaml` / `.cs` — "Cuộc trò chuyện" sidebar button (`ConversationsButton`) + handler.

### Tests
- `Tests/IntegrationTests/Chat.Server.Tests/ConversationsListHandlerTests.cs` — 9 in-memory handler tests: unauthenticated, unknown caller, empty list, row mapping (with/without messages), repository-order preservation, `RequestId` correlation, dispatcher routing, repository failure → `unavailable`.
- `Tests/IntegrationTests/Chat.Server.Tests/ConversationListIntegrationTests.cs` — 11 PostgreSQL tests: empty list, no-messages conversation (null preview/timestamp), correct preview + timestamp, ordering by activity, ordering of message-less conversations by creation, non-participant isolation, per-participant rows with correct peer, blocked conversation remains listed, find-or-create reuse (no duplicates), soft-deleted conversation excluded, soft-deleted message not used as preview. FK-safe cleanup; skipped when `CHATAPP_TEST_DB` unset (not skipped in this run — DB available).
- `Tests/IntegrationTests/Chat.Server.Tests/PrivateMessageHandlerTests.cs` — existing `FakeConversationRepository` extended with `ListPrivateConversationsAsync` (interface member).
- `Tests/UnitTests/Chat.Client.Tests/FakeChatTransport.cs` — fake implements `ListConversationsAsync` (records outgoing frame; failure switch).

## 4. Files Changed (commit hash per file)

| Commit | File | Change |
|---|---|---|
| `e4ba5f4` | `src/Chat.Protocol/MessageTypes.cs` | +13 |
| `a024609` | `src/Chat.Protocol/Contracts.cs` | +33 |
| `47f48ea` | `src/Chat.Server.Core/IConversationRepository.cs` | +32 |
| `92dc8da` | `src/Chat.Server.Infrastructure/EfConversationRepository.cs` | +85 |
| `9aa307d` | `src/Chat.Server/Handlers/ConversationsListHandler.cs` | +146 (new) |
| `13ed4d9` | `src/Chat.Server/ServerServiceConfig.cs` | +5 |
| `0d8a7f5` | `src/Chat.Client.Core/IChatTransport.cs` | +11 |
| `81d2c65` | `src/Chat.Client.Infrastructure/TlsChatConnection.cs` | +20/−1 |
| `81aa6a6` | `src/Chat.Client.Wpf/ConversationListWindow.xaml` | +162 (new) |
| `aa1c1c1` | `src/Chat.Client.Wpf/ConversationListWindow.xaml.cs` | +164 (new) |
| `a83dfa3` | `src/Chat.Client.Wpf/ChatWindow.xaml` | +9 |
| `36d75b8` | `src/Chat.Client.Wpf/ChatWindow.xaml.cs` | +15 |
| `faff86f` | `Tests/UnitTests/Chat.Client.Tests/FakeChatTransport.cs` | +25 |
| `43f15aa` | `Tests/IntegrationTests/Chat.Server.Tests/PrivateMessageHandlerTests.cs` | +16 |
| `21ff8c2` | `Tests/IntegrationTests/Chat.Server.Tests/ConversationsListHandlerTests.cs` | +365 (new) |
| `b10cbed` | `Tests/IntegrationTests/Chat.Server.Tests/ConversationListIntegrationTests.cs` | +386 (new) |

Each commit contains exactly one file (verified via `git diff --cached --stat` before every commit). No push performed.

## 5. Build Results

```
dotnet build ChatApp.sln -p:EnableWindowsTargeting=true --nologo -v q
Build succeeded. 0 Error(s)
```
Warnings are pre-existing only (NU1900 NuGet audit offline, CS8602 in older handlers/tests, xUnit1031, EF1002).

## 6. Test Results

| Suite | Command | Result |
|---|---|---|
| Protocol unit | `dotnet test Tests/UnitTests/Chat.Protocol.Tests/Chat.Protocol.Test.csproj --no-build --nologo` | **Passed: 49 / 49** |
| Client unit | `dotnet test Tests/UnitTests/Chat.Client.Tests/Chat.Client.Tests.csproj --no-build --nologo` | **Passed: 63 / 63** |
| Server integration (PostgreSQL) | `$env:CHATAPP_TEST_DB='Host=localhost;Port=5432;Database=securechat_test;...'; dotnet test Tests/IntegrationTests/Chat.Server.Tests/Chat.Server.Tests.csproj --no-build --nologo` | **Passed: 495 / 495** |

**Total: 607 / 607 passed** (baseline 587 + 20 new M4-T6 tests). No tests skipped.

### Issues found and fixed during verification
1. `ConversationEntity` has no `Messages` navigation → last-message subquery rewritten against `context.Messages` by `ConversationId`.
2. `FirstOrDefault` over non-nullable `CreatedAt` returned `default(DateTimeOffset)` (0001-01-01) instead of null for message-less conversations → normalized in the repository before ordering.
3. XAML `ControlTemplate` end-tag mismatch in the new window → fixed.
4. Handler unit test initially asserted handler-side re-sorting; ordering is the repository's responsibility (verified by integration tests) → test corrected to assert order preservation.

## 7. Remaining Risks

- **No pagination:** the list returns all private conversations in one response. Fine for P0 volumes; revisit if a user accumulates hundreds of conversations.
- **Preview is plain text:** attachment messages show their text content in the preview; no "[File]" marker yet (attachment UI is a later task).
- **No unread counters:** `LastReadMessageId` exists in the schema but unread badges are out of M4-T6 scope.
- **WPF E2E not run for this task:** the two-client WPF E2E harness was used for M4-T5.1; M4-T6 UI was verified by build + unit/integration tests. A manual two-client smoke test (open list → open conversation → send) is recommended during review.
- **Group conversations:** list intentionally covers PRIVATE only (P0 scope); GROUP listing is future work.

## 8. Milestone Status

M4-T6 complete. **M4 is NOT frozen** — stopping here and waiting for review, per instruction.
