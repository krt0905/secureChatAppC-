# M4-T5 Report — Private Messaging (P0 MSG-01/02)

**Milestone:** M4 · **Task:** T5 · **Branch:** `userGUIdev` · **Date:** 2026-12-06
**Status:** COMPLETED — awaiting review. M4-T6 NOT started; M4 NOT frozen (per instruction).

---

## 1. Requirement IDs and scope

| Requirement | Delivered |
|---|---|
| P0 MSG-01 — private text messaging | `private.send` / `private.result` / `private.received` end-to-end |
| P0 MSG-02 — authorized history | `private.history_get` / `private.history_result` with keyset pagination |
| Approved decision (DECISION_OVERRIDES line 7) | No friendship requirement, no Message Request; blocked sender rejected |
| Approved decision (line 18) | TEXT only (attachments deferred); 4000 chars; save → ACK → forward; unique `operationId`; keyset pagination |
| SDD §6 | `FindOrCreatePrivateAsync`, block-direction check for PRIVATE, idempotent retry |

**Explicitly out of scope (not started):** group messaging, attachments, reactions, edit/delete, typing indicators, read receipts, conversation list (M4-T6), E2EE.

## 2. Architecture changes

```
Chat.Protocol        MessageTypes: +5 types (private.send/result/received/history_get/history_result)
                    Contracts: PrivateSendRequest, PrivateSendResult, PrivateReceivedEvent,
                               PrivateHistoryRequest, PrivateHistoryResult, PrivateMessageItem,
                               PrivateStatus (ok/unauthorized/self_message/not_found/blocked/
                                            invalid_text/invalid_request/unavailable)
Chat.Server.Core    IConversationRepository (FindOrCreatePrivateAsync, FindPrivateAsync,
                    FindPrivateByIdAsync, IsParticipantAsync, GetOtherMemberUsernameAsync)
                    + PrivateConversationStatus enum, PrivateConversation record
                    IMessageRepository: + SavePrivateAsync (idempotent), GetPrivateHistoryAsync
                    + SavedPrivateMessage, PrivateMessageRow records
                    IFriendRepository: + IsBlockedAsync (directional)
Chat.Server.Infra   EfConversationRepository (canonical pair, unique-violation race handling)
                    EfMessageRepository: + SavePrivateAsync (UX_messages_sender_operation),
                                           GetPrivateHistoryAsync (keyset, clamp 1..50)
                    EfFriendRepository: + IsBlockedAsync
Chat.Server         PrivateMessageHandler (private.send), PrivateHistoryHandler
                    (private.history_get); both registered in BOTH DI lists
Chat.Client.Core    IChatTransport: + SendPrivateMessageAsync, GetPrivateHistoryAsync
Chat.Client.Infra   TlsChatConnection: both methods via SendProfileRequestAsync;
                    PrivateResult + PrivateHistoryResult added to the correlation whitelist
                    (private.received deliberately NOT whitelisted — it is a push event)
Chat.Client.Wpf     PrivateChatWindow (new), SearchWindow "Nhắn tin" button
                    (AutomationId=PrivateChatButton), ChatWindow private.received notification
```

**No schema changes.** The existing M2 tables/indexes are used as-is:
`UX_conversations_private_pair` (one PRIVATE row per unordered pair), `CK_conversations_canonical_pair` (MIN/MAX), `UX_conversation_members_active` (both members), `UX_messages_sender_operation` (idempotency), `(conversation_id, id)` keyset index. Legacy Global Chat is untouched.

## 3. Conversation management

- **Canonical pair:** `user_low_id = MIN(a,b)`, `user_high_id = MAX(a,b)`; both memberships inserted in the SAME transaction as the conversation.
- **Race handling:** concurrent find-or-create for the same pair → the loser catches SQLSTATE 23505 and re-reads the winner's row; both callers return the SAME conversation id (verified by a concurrency integration test).
- **Addressing:** `private.send` accepts either `recipientUsername` (find-or-create) or `conversationId` (participant-authorized lookup); exactly one form is required.

## 4. Send workflow (save → ACK → forward)

1. Auth check → sender id resolved from the authenticated identity (never client input).
2. Validation: text 1..4000 chars, non-empty `operationId`.
3. Recipient resolution → `self_message` / `not_found` rejection.
4. **Directional block check BEFORE any write:** `IsBlockedAsync(recipientId, senderId)` — only recipient-blocks-sender rejects (`blocked`); the reverse direction does not.
5. Find-or-create the unique PRIVATE conversation.
6. `SavePrivateAsync` — idempotent on (sender, operationId); a retry returns the ORIGINAL row with `WasDuplicate=true` (fast path + unique-violation fallback).
7. ACK the sender (`private.result`, echoes RequestId, carries messageId/conversationId/operationId/createdAt).
8. Forward `private.received` (empty RequestId) to the recipient's single active session via `SessionManager.Get(username)`; offline recipients recover via authorized history.

## 5. History & authorization

- Only an ACTIVE member may read a conversation; non-participant and missing conversation share one generic `not_found` (no enumeration).
- Keyset pagination: `beforeMessageId=null` → newest page; `id < beforeMessageId` otherwise; limit clamped 1..50 (default 50); page ordered oldest → newest; soft-deleted rows excluded.

## 6. Files changed (28 files, one commit each)

| Commit | File |
|---|---|
| 5b08207 | src/Chat.Protocol/MessageTypes.cs |
| 87043fe | src/Chat.Protocol/Contracts.cs |
| c2171d7 | src/Chat.Server.Core/IConversationRepository.cs |
| 2045ac6 | src/Chat.Server.Core/IMessageRepository.cs |
| b81c339 | src/Chat.Server.Core/Friends/IFriendRepository.cs |
| c9c429d | src/Chat.Server.Infrastructure/EfConversationRepository.cs |
| 1ccf894 | src/Chat.Server.Infrastructure/EfMessageRepository.cs |
| 7a5febc | src/Chat.Server.Infrastructure/EfFriendRepository.cs |
| 6a4d8ce | src/Chat.Server.Infrastructure/InfrastructureServiceConfig.cs |
| 9c95ba9 | src/Chat.Server.Core/IConversationRepository.cs (other-member lookup) |
| 39067c8 | src/Chat.Server.Infrastructure/EfConversationRepository.cs (lookup by id) |
| 8f2237d | src/Chat.Server/Handlers/PrivateMessageHandler.cs |
| 1a752f6 | src/Chat.Server/Handlers/PrivateHistoryHandler.cs |
| d0ec4ec | src/Chat.Server/ServerServiceConfig.cs |
| fd64840 | src/Chat.Client.Core/IChatTransport.cs |
| f183656 | src/Chat.Client.Infrastructure/TlsChatConnection.cs |
| 053b225 | src/Chat.Client.Wpf/PrivateChatWindow.xaml |
| a7d345d | src/Chat.Client.Wpf/PrivateChatWindow.xaml.cs |
| 802fc10 | src/Chat.Client.Wpf/SearchWindow.xaml |
| 59a7965 | src/Chat.Client.Wpf/SearchWindow.xaml.cs |
| 8e4ea82 | src/Chat.Client.Wpf/ChatWindow.xaml.cs |
| bd3670f | Tests/IntegrationTests/Chat.Server.Tests/Fakes.cs |
| 87f523b | Tests/IntegrationTests/Chat.Server.Tests/FriendHandlerTests.cs |
| f21e966 | Tests/IntegrationTests/Chat.Server.Tests/MessageDispatcherRoutingTests.cs |
| 7ece281 | Tests/IntegrationTests/Chat.Server.Tests/PrivateMessageHandlerTests.cs |
| d296c62 | Tests/IntegrationTests/Chat.Server.Tests/PrivateMessagingIntegrationTests.cs |
| 4acba1b | Tests/UnitTests/Chat.Client.Tests/FakeChatTransport.cs |
| c312b41 | Tests/UnitTests/Chat.Client.Tests/PrivateMessagingClientTests.cs |

## 7. Build results

```
dotnet build ChatApp.sln -p:EnableWindowsTargeting=true
Build succeeded. 0 Error(s)   (warnings: pre-existing NU1900/CS8603/CS0105/EF1002)
```

## 8. Test results

| Suite | Command | Result |
|---|---|---|
| Protocol | `dotnet test Tests/UnitTests/Chat.Protocol.Tests/Chat.Protocol.Test.csproj` | **Passed: 49/49** |
| Client | `dotnet test Tests/UnitTests/Chat.Client.Tests/Chat.Client.Tests.csproj` | **Passed: 63/63** (+7 new) |
| Server (incl. PostgreSQL) | `CHATAPP_TEST_DB=… dotnet test Tests/IntegrationTests/Chat.Server.Tests/Chat.Server.Tests.csproj` | **Passed: 445/445** (+26 new) |

**Total: 557 passed, 0 failed, 0 skipped** (was 519 before M4-T5).

New coverage highlights:
- Handler tests (in-memory, no DB/TLS): unauthorized, invalid text/operationId/address form, unknown recipient, self-message, directional blocking (recipient-blocks-sender rejects with correct check direction; sender-blocks-recipient allowed), save-before-ACK ordering, idempotent duplicate ACK, online forwarding (correct event shape, empty RequestId), offline recipient, RequestId correlation, history authorization + keyset params.
- PostgreSQL integration tests (`securechat_test`, tag `pm…`, FK-safe cleanup): find-or-create created/found, canonical pair, self-pair rejection, **concurrent find-or-create → exactly one row, same id**, idempotent save (same operationId → same row, `WasDuplicate`), separate operationIds, keyset pagination walk, limit clamping, directional `IsBlockedAsync`, participant authorization.
- Client tests: send success/blocked/self/failure, history pagination, `private.received` push surfacing through `MessageReceived`.

## 9. Remaining risks

1. **Conversation-by-id send resolves the recipient username via a separate query** (`GetOtherMemberUsernameAsync`); a recipient who logs in between the lookup and the forward simply misses the push (history recovers) — same eventual-consistency window as the username path.
2. **`hasMore` is inferred from page fullness** (page.Count ≥ limit), matching the existing global-history convention; a page exactly filling the limit may report `hasMore=true` with an empty next page.
3. **No conversation list yet** (M4-T6): the WPF entry point is the SearchWindow "Nhắn tin" button; incoming `private.received` for a conversation not open in a PrivateChatWindow shows a `[RIÊNG]` notification line in the global ChatWindow.
4. **Attachments, reactions, edit/delete, read receipts** are deferred per scope; the schema columns exist but are unused by this task.
5. Untracked scratch files (logs, probe scripts, `server-storage/`) remain uncommitted, as required.
