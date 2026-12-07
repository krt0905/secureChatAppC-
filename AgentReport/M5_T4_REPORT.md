# M5-T4 REPORT — Group Messaging (P0 GROUP-02)

**Status:** COMPLETE — awaiting review
**Branch:** `userGUIdev` (no push)
**Date:** 2026-12-06

---

## 1. Implementation Summary

M5-T4 implements P0 group text messaging on top of the existing unified
conversation/message schema. No new messages table was created: group
messages are rows in the existing `messages` table with
`conversation_id` set to the GROUP conversation, exactly like private
messages (M4-T5). The full approved flow is implemented:

> Authenticate → Validate GROUP → Validate Active Membership →
> Validate Text → Persist → COMMIT → ACK → Forward

Key properties:

- **Authorization:** the sender id ALWAYS resolves from the
  authenticated identity (`context.AuthenticatedUsername` →
  `IAccountRepository.FindByUsernameAsync`), never from a
  client-supplied field. Unauthenticated callers get `unauthorized`.
- **Group validation:** the target must be a live GROUP conversation
  (`type = 'GROUP'`, `deleted_at IS NULL`) via
  `IGroupRepository.FindGroupByIdAsync`. Nonexistent, PRIVATE and
  soft-deleted conversations all map to the single generic
  `group_not_found` (no enumeration).
- **Membership validation:** only ACTIVE members (`left_at IS NULL`)
  may send, via `IGroupRepository.GetActiveMemberRoleAsync != null`.
  Former members and non-members share the generic `not_member`.
- **Text validation:** text-only, 1..4000 characters (approved
  decision, same bound as private and global chat) → `invalid_text`.
- **Persistence before ACK/forward:** the message is saved via the
  existing `IMessageRepository.SavePrivateAsync` (type-agnostic,
  reused unchanged) BEFORE the sender is ACKed and before any
  `groups.received` push. A storage failure never produces a
  successful ACK.
- **Idempotency:** `operationId` (UUID) is the client idempotency
  token, enforced by the existing `UX_messages_sender_operation`
  unique index. An identical retry returns the ORIGINAL message
  (`WasDuplicate=true`) and is ACKed but NEVER forwarded again.
  Reusing an operationId for a DIFFERENT message (different text or
  conversation) is rejected with `operation_conflict` and never
  ACKed as success.
- **Delivery routing:** after a successful non-duplicate save, the
  handler lists ACTIVE members via the new
  `IGroupRepository.GetActiveMemberUsernamesAsync` and pushes a
  `groups.received` event to each ONLINE active member's session
  (`SessionManager.Get`, case-insensitive) EXCEPT the sender. Former
  members are structurally excluded (not in the active list), offline
  members get no push (they recover via authorized group history,
  M5-T5), unrelated online users never receive anything (no global
  broadcast), and the sender is never pushed a duplicate of their own
  message (the ACK updates their UI).
- **RequestId correlation:** the `groups.send_result` ACK echoes the
  request's `RequestId`; the `groups.received` push envelope carries
  `RequestId = string.Empty` (unsolicited event), matching the M4-T5
  private messaging convention.

## 2. Workflow

1. Client sends `groups.send` with
   `{ conversationId, operationId, text }`.
2. `GroupSendMessageHandler` validates authentication, payload shape
   (required fields via `TryGetPayload` — .NET 8 binds missing JSON
   props to defaults, so required fields are checked explicitly),
   operationId ≠ `Guid.Empty`, and text 1..4000.
3. Sender account resolved from the authenticated identity.
4. Live GROUP + active membership verified.
5. `SavePrivateAsync` persists (idempotent on
   `(sender_account_id, operation_id)`; conflict detection on reuse
   for a different message).
6. `groups.send_result` ACK sent to the sender (echoing RequestId).
7. If not a duplicate: active members listed, `groups.received` pushed
   to each online member except the sender.

## 3. Authorization

| Caller state | Result |
|---|---|
| Not authenticated | `unauthorized` |
| Unknown conversation / PRIVATE / soft-deleted GROUP | `group_not_found` |
| Non-member or former member (`left_at != NULL`) | `not_member` |
| Empty/whitespace or > 4000 char text | `invalid_text` |
| Missing fields / `Guid.Empty` operationId | `invalid_request` |
| operationId reused for different message | `operation_conflict` |
| Storage failure | `unavailable` (never a false success) |

## 4. Idempotency

- Unique index `UX_messages_sender_operation` on
  `(sender_account_id, operation_id)` — no schema change needed.
- Identical retry → original row returned, `WasDuplicate=true`,
  ACK `ok` with the original message id, **no re-forward**.
- Different content/conversation on the same operationId →
  `IsConflict=true` → ACK `operation_conflict`.
- Concurrent retries (5 parallel saves in integration test) →
  exactly one row; all callers resolve to the same message id.

## 5. Delivery Routing

- Recipient set = ACTIVE members of the conversation
  (`GetActiveMemberUsernamesAsync`, `left_at IS NULL` only).
- Online check = `SessionManager.Get(username)` (case-insensitive).
- Sender excluded by username comparison.
- Push envelope: `groups.received`, `RequestId = string.Empty`,
  payload `{ messageId, conversationId, groupName, senderAccountId,
  senderUsername, text, createdAtUtc }` (camelCase).
- A failure while resolving the member list AFTER a successful save
  is logged but does not fail the operation (the message IS persisted
  and the sender ACKed).

## 6. Files Changed

| File | Change |
|---|---|
| `src/Chat.Protocol/MessageTypes.cs` | `GroupsSend`, `GroupsSendResult`, `GroupsReceived` constants |
| `src/Chat.Protocol/Contracts.cs` | `GroupSendRequest`, `GroupSendResult`, `GroupReceivedEvent`, `GroupMessageStatus` |
| `src/Chat.Server.Core/IGroupRepository.cs` | `GetActiveMemberUsernamesAsync` contract |
| `src/Chat.Server.Infrastructure/EfGroupRepository.cs` | Active-member username listing implementation |
| `src/Chat.Server/Handlers/GroupSendMessageHandler.cs` | NEW — the M5-T4 handler |
| `src/Chat.Server/ServerServiceConfig.cs` | DI registration in BOTH lists (concrete + `IMessageHandler`) |
| `src/Chat.Client.Core/IChatTransport.cs` | `SendGroupMessageAsync` contract |
| `src/Chat.Client.Infrastructure/TlsChatConnection.cs` | `SendGroupMessageAsync` implementation + `groups.send_result` correlation whitelist (`groups.received` intentionally NOT whitelisted — it is a push event) |
| `src/Chat.Client.Wpf/GroupChatWindow.xaml` | NEW — theme-aware group chat window |
| `src/Chat.Client.Wpf/GroupChatWindow.xaml.cs` | NEW — send + incoming handling, dedup, Vietnamese error mapping |
| `src/Chat.Client.Wpf/GroupChatEntryWindow.xaml` | NEW — minimal entry dialog (conversation id + display name) |
| `src/Chat.Client.Wpf/GroupChatEntryWindow.xaml.cs` | NEW — opens `GroupChatWindow` |
| `src/Chat.Client.Wpf/ChatWindow.xaml` | Sidebar button "Chat nhóm" |
| `src/Chat.Client.Wpf/ChatWindow.xaml.cs` | `groups.received` notification line + button handler |
| `Tests/IntegrationTests/Chat.Server.Tests/GroupMessageHandlerTests.cs` | NEW — 19 in-memory handler tests |
| `Tests/IntegrationTests/Chat.Server.Tests/GroupMessagingIntegrationTests.cs` | NEW — 12 PostgreSQL integration tests |
| `Tests/IntegrationTests/Chat.Server.Tests/GroupsCreateHandlerTests.cs` | Fake `IGroupRepository` extended for the new interface member |
| `Tests/UnitTests/Chat.Client.Tests/FakeChatTransport.cs` | Group send fake + `groups.received` simulator |

## 7. Commit Hash Per File

| Commit | File |
|---|---|
| `27c4bd4` | `src/Chat.Protocol/MessageTypes.cs` |
| `77c4588` | `src/Chat.Protocol/Contracts.cs` |
| `d9d5bd8` | `src/Chat.Server.Core/IGroupRepository.cs` |
| `99596c0` | `src/Chat.Server.Infrastructure/EfGroupRepository.cs` |
| `d3459c1` | `src/Chat.Server/Handlers/GroupSendMessageHandler.cs` |
| `1705416` | `src/Chat.Server/ServerServiceConfig.cs` |
| `1626989` | `src/Chat.Client.Core/IChatTransport.cs` |
| `56fab5c` | `src/Chat.Client.Infrastructure/TlsChatConnection.cs` |
| `a2a2f6d` | `src/Chat.Client.Wpf/GroupChatWindow.xaml` |
| `e9dab55` | `src/Chat.Client.Wpf/GroupChatWindow.xaml.cs` |
| `408be9c` | `src/Chat.Client.Wpf/GroupChatEntryWindow.xaml` |
| `864418d` | `src/Chat.Client.Wpf/GroupChatEntryWindow.xaml.cs` |
| `b61541c` | `src/Chat.Client.Wpf/ChatWindow.xaml` |
| `f09978f` | `src/Chat.Client.Wpf/ChatWindow.xaml.cs` |
| `f01b404` | `Tests/IntegrationTests/Chat.Server.Tests/GroupMessageHandlerTests.cs` |
| `61d594c` | `Tests/IntegrationTests/Chat.Server.Tests/GroupMessagingIntegrationTests.cs` |
| `44bb2d3` | `Tests/IntegrationTests/Chat.Server.Tests/GroupsCreateHandlerTests.cs` |
| `e3b9a4c` | `Tests/UnitTests/Chat.Client.Tests/FakeChatTransport.cs` |

Each commit stages exactly one file (verified with
`git diff --cached --stat` before every commit). Nothing was pushed;
no commit was amended.

## 8. Build & Test Results

Build: `dotnet build ChatApp.sln -p:EnableWindowsTargeting=true` —
**Build succeeded** (only pre-existing NU1900 offline-nuget warnings
and pre-existing nullable warnings in untouched files).

| Suite | Command | Result |
|---|---|---|
| Protocol unit | `dotnet test Tests/UnitTests/Chat.Protocol.Tests/Chat.Protocol.Test.csproj --no-build` | **49/49 passed** |
| Client unit | `dotnet test Tests/UnitTests/Chat.Client.Tests/Chat.Client.Tests.csproj --no-build` | **63/63 passed** |
| Server (incl. PostgreSQL) | `$env:CHATAPP_TEST_DB=…; dotnet test Tests/IntegrationTests/Chat.Server.Tests/Chat.Server.Tests.csproj --no-build` | **667/667 passed** |
| **Total** | | **779/779 passed** |

Baseline before M5-T4: 748. New tests: 19 handler + 12 integration =
31 → 779. No pre-existing test was broken (PRIVATE messaging and
Global Chat regression tests included and green).

### Test coverage highlights (M5-T4 scenarios)

Handler (in-memory, 19): unauthenticated; missing payload fields;
`Guid.Empty` operationId; empty text; >4000 text; exactly-4000 text
accepted; unknown conversation → `group_not_found`; non-member →
`not_member`; save-before-ACK with authenticated sender id; delivery
to each online active member except sender (payload + empty RequestId
verified); offline member no push; former member never receives; no
global broadcast to unrelated online user; duplicate operationId ACKs
original without re-forward; operationId reuse for different message →
`operation_conflict`; repository throw → `unavailable`; save returns
null → `unauthorized`; member-resolution failure after save keeps ACK
success; dispatcher routing.

Integration (PostgreSQL, 12): ADMIN send persists in the unified
messages table (`conversation_id` set, `message_type='TEXT'`,
`operation_id` stored); MEMBER send persists; same operationId returns
original row with `WasDuplicate` and exactly one row; 5 concurrent
retries → exactly one row; same operationId different text → conflict;
same operationId different conversation → conflict; 4000-char boundary
persists; PRIVATE conversation → `FindGroupByIdAsync` null;
soft-deleted group → null; active-member listing excludes former
members; PRIVATE messaging regression; Global Chat regression.

## 9. Remaining Risks / Notes

1. **No Group History UI (by design):** offline members recover
   messages only via authorized group history — that is M5-T5 and was
   intentionally NOT implemented here (no `groups.history` handler,
   no history button in `GroupChatWindow`).
2. **Minimal group entry point:** the WPF entry is a dialog asking for
   the GROUP conversation id (`GroupChatEntryWindow`). A full group
   conversation list belongs to a later task; the messaging path
   itself is complete.
3. **Delivery is best-effort after commit:** if the server crashes
   between COMMIT and the push loop, persisted messages reach offline/
   reconnected members only via history (M5-T5). This matches the
   approved save → ACK → forward ordering.
4. **Single-session model:** `SessionManager` keeps one active session
   per username; delivery targets that session only (existing M3
   semantics, unchanged).
5. **No attachments/reactions/edit/delete/read receipts/typing** —
   explicitly out of M5-T4 scope per the task definition.

## 10. Scope Compliance

- ✅ P0 group text messaging only; no Group History Retrieval (M5-T5),
  no group management, no attachments, reactions, edit, delete, read
  receipts, typing indicators, no P1 features.
- ✅ No schema changes (existing `messages` table +
  `UX_messages_sender_operation` reused).
- ✅ PRIVATE messaging and legacy Global Chat preserved (regression
  tests green).
- ✅ One file per commit, short English messages, explicit staging,
  `--no-verify`, no push, `userGUIdev` only.
- ⏹ Stopping after M5-T4. **M5-T5 not started; M5 not frozen. Waiting
  for review.**
