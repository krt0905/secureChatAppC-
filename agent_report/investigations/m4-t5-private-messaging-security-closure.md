# M4-T5.1 Final Security Closure Investigation — Private Messaging

**Task:** M4-T5.1 Final Security Closure Investigation
**Type:** INVESTIGATION ONLY — no source code or test modifications were made.
**Date:** 2026-02-14 (investigation performed on branch `userGUIdev`, HEAD `c5e6f98`)
**Scope:** Audit every repository query that reads the `messages` table, classify each query, verify authorization/broadcast boundaries, analyze concurrent `private.send` semantics, and map findings to regression tests.

Evidence ratings used throughout: **CONFIRMED** (verified directly in code/tests in this workspace), **INFERRED** (derived from code structure but not directly executed/observed), **UNKNOWN** (cannot be established from the repository alone).

---

## 1. Inventory of every query touching the `messages` table

A workspace-wide search for `context.Messages` (EF Core access to `MessageEntity` → table `messages`) found **exactly one file**:

- `src/Chat.Server.Infrastructure/EfMessageRepository.cs` — the only EF Core implementation of `IMessageRepository`.

A search for raw SQL (`ExecuteSql`, `FromSql`, `SqlQuery`, `FROM messages`) across `src/Chat.Server/**` and `src/Chat.Server.Infrastructure/**` found **no raw queries against `messages`** — only migration DDL (`src/Chat.Server.Infrastructure/Migrations/20261204081422_AddMessagingAttachmentsReactions.cs:166`, `20261204085535_RefineMessagingSchema.cs:55,67,75,88`), which is schema management, not runtime reads. **CONFIRMED**.

A search for all call sites of the repository methods (`_messages.`) found exactly **four handler call sites** (plus the interface/implementation definitions):

| Call site | File : Line | Method |
|---|---|---|
| Global send | `src/Chat.Server/Handlers/ChatMessageHandler.cs:65` | `SaveAsync` |
| Global history | `src/Chat.Server/Handlers/HistoryMessageHandler.cs:82` | `GetHistoryAsync` |
| Private send | `src/Chat.Server/Handlers/PrivateMessageHandler.cs:298` | `SavePrivateAsync` |
| Private history | `src/Chat.Server/Handlers/PrivateHistoryHandler.cs:122` | `GetPrivateHistoryAsync` |

**CONFIRMED**: no other handler, service, or repository reads or writes the `messages` table at runtime.

### 1.1 Query-by-query classification

All queries live in `EfMessageRepository.cs`:

| # | Function | Lines | Operation | Classification |
|---|---|---|---|---|
| Q1 | `SaveAsync` | 27–60 (insert at 47–54) | INSERT global message (`ConversationId` stays NULL, no `OperationId`) | **Global Chat** |
| Q2 | `GetHistoryAsync` | 65–100 | SELECT global history: join `Accounts`, filter `ConversationId == null`, keyset `Id < beforeId`, `Take(fetchLimit)` | **Global Chat** |
| Q3 | `SavePrivateAsync` — fast path | 107–142 (SELECT at 121–128) | SELECT existing row by `(SenderAccountId, OperationId)` — idempotency probe | **Private Chat / Internal (idempotency)** |
| Q4 | `SavePrivateAsync` — insert | 149–159 | INSERT private message with `ConversationId` + `OperationId` | **Private Chat** |
| Q5 | `SavePrivateAsync` — race re-read | 161–196 (SELECT at 170–176) | SELECT winner row after unique-violation (SQLSTATE 23505) | **Private Chat / Internal (idempotency)** |
| Q6 | `GetPrivateHistoryAsync` | 207–260 | SELECT per-conversation history: join `Accounts`, filter `ConversationId == conversationId && DeletedAt == null`, keyset, `Take(fetchLimit + 1)` | **Private Chat** |

**CONFIRMED** (line numbers verified by direct file reads in this investigation).

### 1.2 Authorization context of each query

- **Q1/Q2 (Global)**: reached only via `ChatMessageHandler` / `HistoryMessageHandler`, both of which reject unauthenticated contexts first (`ChatMessageHandler.cs:31-37` pattern; `HistoryMessageHandler.cs:44-49`). Global chat is by design readable by every authenticated user; no per-row authorization applies. **CONFIRMED**.
- **Q3–Q5 (Private save)**: reached only via `PrivateMessageHandler`, which resolves the sender **from the authenticated identity** (`PrivateMessageHandler.cs:120-146`, `context.AuthenticatedUsername`), never from a client-supplied field. **CONFIRMED**.
- **Q6 (Private history)**: reached only via `PrivateHistoryHandler`, which performs an explicit participant check **before** issuing the query (see §3.2). **CONFIRMED**.

---

## 2. Verification: Global queries exclude private messages

**Finding G1 — Global history excludes conversation-scoped rows. CONFIRMED.**

- `EfMessageRepository.GetHistoryAsync` (`src/Chat.Server.Infrastructure/EfMessageRepository.cs:84-86`):
  ```csharp
  .Where(x => x.ConversationId == null &&
              (beforeId == null || x.Id < beforeId.Value))
  ```
  This is the M4-T5.1 "D4 leak fix". Without it, private rows (which carry a non-null `conversation_id`) appeared in every user's global history — a real cross-user data exposure found during M4-T5.1 E2E verification and fixed in commit `db14b88`.
- Global writes (Q1) never set `ConversationId` (`EfMessageRepository.cs:47-53` — the `MessageEntity` initializer omits `ConversationId`, so it persists as NULL), so the filter cannot accidentally hide legitimate global messages. **CONFIRMED**.
- Regression test: `GetGlobalHistory_ExcludesPrivateMessages` (`Tests/IntegrationTests/Chat.Server.Tests/PrivateMessagingIntegrationTests.cs:565-591`) — saves a private message via `SavePrivateAsync` and a global message via `SaveAsync`, then asserts the global page contains the global text and **does not contain** the private text. **CONFIRMED**.
- Corroborating E2E evidence: M4-T5.1 WPF E2E scenario set (see `AgentReport/M4_T5_1_REPORT.md` §5) — before the fix, account `m4v_c` observed private rows 5243–5247 in Global Chat; after the fix, private rows no longer appear. **CONFIRMED** (observed during this milestone's E2E run).

**Finding G2 — Global send cannot be redirected into a conversation. CONFIRMED.**

- `ChatMessageHandler` handles only `chat.send`, calls `SaveAsync(sender, text)` (`ChatMessageHandler.cs:65`), and `SaveAsync` has no conversation parameter (`IMessageRepository.cs`, `EfMessageRepository.cs:27`). There is no code path by which a client can attach a `conversationId` to a global message. **CONFIRMED**.

**Observation (NOT a fix, pre-existing, out of M4-T5.1 scope):** `GetHistoryAsync` fetches only `Take(fetchLimit)` (`EfMessageRepository.cs:88`) while `HistoryMessageHandler` computes `hasMore = history.Count > limit` and drops the oldest row (`HistoryMessageHandler.cs:106-108`). For an exactly-full final page this reports `hasMore=true` incorrectly — the same defect class as private-history D3. The doc comment on `EfMessageRepository` (lines 10–13) still claims "fetches limit+1", which no longer matches the code. Flagged for a future task; **no change made** per investigation-only constraint.

---

## 3. Verification: Private queries enforce participant authorization

**Finding P1 — `private.history_get` authorizes before querying. CONFIRMED.**

- `src/Chat.Server/Handlers/PrivateHistoryHandler.cs`:
  - Authentication check first (unauthenticated → `unauthorized`, before any repository call).
  - Caller resolved from `context.AuthenticatedUsername` (lines ~95–102).
  - `IsParticipantAsync(request.ConversationId, caller.Id)` at lines 106–118; on `false` the handler returns `not_found` **and never calls the message repository**.
  - `GetPrivateHistoryAsync` is called only after the participant check passes (line 122).
- `EfConversationRepository.IsParticipantAsync` (`src/Chat.Server.Infrastructure/EfConversationRepository.cs:165-180`) checks `ConversationMembers` for an active membership (`LeftAt == null`) — i.e., a user who left the conversation is also denied. **CONFIRMED**.
- Non-participant and missing conversation share one generic code (`not_found`) — no conversation-id enumeration oracle. **CONFIRMED**.
- Regression tests (`Tests/IntegrationTests/Chat.Server.Tests/PrivateMessageHandlerTests.cs`):
  - `History_Unauthenticated_Rejects` — unauthenticated request rejected.
  - `History_NonParticipant_ReturnsNotFound` (line 828 area) — returns `not_found` **and asserts `_messages.PrivateHistoryCalls` is empty**, proving no unauthorized query executes.
  - `History_Participant_ReturnsPage`, `History_KeysetPagination_PassesBeforeId`, `History_HasMore_ComesFromRepositoryProbe` (line 877) — authorized paths.
  All **CONFIRMED** by direct read of the test file.

**Finding P2 — `private.send` (conversationId form) authorizes before saving. CONFIRMED.**

- `PrivateMessageHandler.ResolveConversationByIdAsync` (`src/Chat.Server/Handlers/PrivateMessageHandler.cs:381-440`):
  - `FindPrivateByIdAsync` (`EfConversationRepository.cs:139-162`) only returns conversations with `Type == private && DeletedAt == null` — a caller cannot address a group or deleted conversation through this path.
  - `IsParticipantAsync(conversationId, senderId)` must be true; otherwise the handler returns `not_found` and **no message is saved** (the `SavePrivateAsync` call at line 298 is unreachable in that case).
  - `GetOtherMemberUsernameAsync` (`EfConversationRepository.cs:182-199`) only ever returns the *other active member* of a conversation the sender is already proven to participate in.
- **CONFIRMED** by direct code read.

**Finding P3 — `private.send` (username form) cannot cross conversations. CONFIRMED.**

- The username path (`PrivateMessageHandler.cs:154-247`) resolves the recipient account, rejects self-messaging (`self_message`), enforces the bidirectional block check, then calls `FindOrCreatePrivateAsync(sender.Id, recipient.Id)` — the canonical MIN/MAX pair with unique index `UX_conversations_private_pair`. The conversation id used for the save is always the canonical pair of the authenticated sender and the resolved recipient; a client cannot supply a foreign conversation id in this form. **CONFIRMED**.

**Finding P4 — No API returns another conversation's messages. CONFIRMED.**

- The only two read APIs are `history.get` (global-only, filtered per G1) and `private.history_get` (participant-gated per P1, and the repository query filters `ConversationId == conversationId` exactly — `EfMessageRepository.cs:233-235`). There is no "all messages" or cross-conversation endpoint. **CONFIRMED**.
- Soft-deleted rows are excluded from private history (`DeletedAt == null`, line 234). **CONFIRMED**.

---

## 4. Verification: No event broadcasts private messages globally

**Finding B1 — Private forwards are single-session, never broadcast. CONFIRMED.**

- `PrivateMessageHandler` forwards via:
  ```csharp
  var recipientSession = _sessions.Get(recipientUsername);      // line 353
  if (recipientSession is not null)
      recipientSession.TrySend(...PrivateReceived...);          // line 357
  ```
  `SessionManager.Get(username)` returns the single session for that one account. `_hub.Broadcast` is **not** called anywhere in `PrivateMessageHandler` or `PrivateHistoryHandler` (verified by grep of `Broadcast|TrySend|_sessions.Get` across `src/Chat.Server/**` — the only `Broadcast` call sites are `ChatMessageHandler.cs:89` (global chat), `AuthMessageHandler.cs:161` (presence), `LogoutMessageHandler.cs:68` (presence), and `server.cs:240` (shutdown notice) — none carry message content). **CONFIRMED**.
- `ChatHub.Broadcast` (`src/Chat.Server/ChatHub.cs:69-73`) iterates **all** sessions; it is used exclusively for global chat and presence events. **CONFIRMED**.
- The `private.received` event payload contains only the two participants' data (message id, conversation id, sender id/username, text, timestamp) and is addressed to the recipient's session only, with `requestId = string.Empty` (server-initiated). **CONFIRMED** (`PrivateMessageHandler.cs:353-368`; test `Send_RecipientOnline_ForwardsPrivateReceived` asserts the push went to the recipient session and the sender got only the ACK).
- Global chat broadcast (`ChatMessageHandler.cs:89`) carries only rows saved through Q1, which by G1/G2 are always `conversation_id IS NULL`. **CONFIRMED** — no private content can reach the global broadcast.

---

## 5. Concurrent identical `private.send` analysis

Scenario: two requests with the same authenticated sender and the same `operationId` arrive near-simultaneously (e.g., client retry racing the original request).

### 5.1 Exactly one database row is created — CONFIRMED

Mechanism (`EfMessageRepository.SavePrivateAsync`, lines 107–205):

1. Both requests run the fast-path probe (Q3, lines 121–128). If both miss (neither row committed yet), both proceed to INSERT (Q4).
2. The partial unique index `UX_messages_sender_operation` on `(SenderAccountId, OperationId)` (`src/Chat.Server.Infrastructure/ChatDbContext.cs:453-455`, `IsUnique()`) is the final consistency boundary: exactly one INSERT commits; the loser receives a `DbUpdateException` wrapping PostgreSQL SQLSTATE `23505`.
3. The loser's catch block (`when (IsUniqueViolation(ex))`, line 161) re-reads the winner's row (Q5, lines 170–176) and returns it with `WasDuplicate: true`. If the re-read finds nothing (should not happen), it rethrows rather than fabricating a result.
4. NULL `operation_id` legacy rows are unaffected: PostgreSQL unique indexes treat NULLs as distinct (`ChatDbContext.cs:445-448` comment), so global/legacy rows never collide.

Evidence:
- Code read of the full method — **CONFIRMED**.
- Integration test `SavePrivate_ConcurrentIdenticalRetries_PersistOneMessage` (`PrivateMessagingIntegrationTests.cs:432-467`): two `SavePrivateAsync` calls via `Task.WhenAll` with the same `(sender, operationId, text)`; asserts both results share the same `Id`, exactly one has `WasDuplicate`, neither is a conflict, and `GetPrivateHistoryAsync` returns **`Assert.Single(page.Page)`** — exactly one row persisted. **CONFIRMED** (real PostgreSQL, real unique-index race).
- Integration test `SavePrivate_IdenticalRetry_ReturnsOriginalRow_NoDuplicate` (`PrivateMessagingIntegrationTests.cs:363-395`): sequential retry returns the original row id, `WasDuplicate=true`, `IsConflict=false`, single row in history. **CONFIRMED**.

Caveat (rating honesty): `Task.WhenAll` on two repository calls is *near*-simultaneous, not guaranteed to interleave at the exact INSERT boundary on every run. The unique index guarantees the single-row invariant regardless of interleaving (even a fully sequential retry is covered by the fast path), so the invariant holds for **any** timing; only the *exercise of the 23505 catch branch* is timing-dependent. **CONFIRMED** for the invariant; the race-branch coverage is **INFERRED** to occur in at least some runs (the test asserts both results share one id, which is only reachable via fast-path-duplicate or 23505-race paths).

### 5.2 Exactly one `private.received` event is forwarded — CONFIRMED

- The forward is guarded by `if (!saved.WasDuplicate && !string.IsNullOrWhiteSpace(recipientUsername))` (`PrivateMessageHandler.cs:349-352`).
- `WasDuplicate` is `false` for exactly one caller: the request whose INSERT committed (line 197–204 returns `WasDuplicate: false` only on the successful insert path); every duplicate/race loser gets `WasDuplicate: true` (lines 138–141, 187–195). Therefore exactly one handler invocation passes the guard and performs the single-session forward (§4, B1). **CONFIRMED** by code read.
- Regression test: `Send_DuplicateOperationId_DoesNotForwardToRecipient` (`PrivateMessageHandlerTests.cs:494-531`) — repository returns `WasDuplicate: true`; asserts the sender's ACK succeeds **and `Assert.Empty(recipientSession.Sent)`** — no second event. **CONFIRMED**.
- Companion tests: `Send_RecipientOnline_ForwardsPrivateReceived` (exactly one push, `Assert.Single(recipientSession.Sent)`) and `Send_RecipientOffline_AcksWithoutForward` (no forward when recipient offline). **CONFIRMED**.

### 5.3 Both senders receive consistent ACKs — CONFIRMED

- Both racing callers ultimately receive a success ACK carrying the **same** `messageId`, `conversationId`, `operationId`, and `createdAt` (winner's row values), because both the fast path (lines 130–141) and the race path (lines 179–195) return the winner's persisted values. The duplicate's message text reads `"Message already delivered."` vs. `"Message sent."` — a cosmetic difference only; `Success`, ids, and timestamps are identical. **CONFIRMED** by code read + `SavePrivate_ConcurrentIdenticalRetries_PersistOneMessage` asserting `results[0].Id == results[1].Id` with both non-conflict.
- Handler-level ACK ordering: save → ACK → forward (`PrivateMessageHandler.cs:291-347` doc comment and code), so an ACK is never sent for an unpersisted message. **CONFIRMED**.

### 5.4 Operation conflicts never forward events — CONFIRMED

- A reused `operationId` with different text or a different conversation is flagged `IsConflict` in **both** the fast path (lines 134–137: `existing.Content != text || (existing.ConversationId ?? conversationId) != conversationId`) and the race path (lines 182–185, same rule against the winner row).
- The handler checks `saved.IsConflict` **before** the ACK and **before** the forward block (`PrivateMessageHandler.cs:329-336`): it sends `operation_conflict` and `return`s — the forward code at lines 349+ is unreachable for conflicts. **CONFIRMED**.
- Regression tests:
  - `Send_OperationIdConflict_DoesNotForwardToRecipient` (`PrivateMessageHandlerTests.cs:633-669`) — conflict result ⇒ error ACK + `Assert.Empty(recipientSession.Sent)`. **CONFIRMED**.
  - `Send_OperationIdReuse_DifferentText_Rejected` (line 533), `Send_OperationIdReuse_DifferentConversation_Rejected` (line 565), `Send_OperationIdReuse_DifferentRecipient_Rejected` (line 597) — handler rejects with `operation_conflict` for each mismatch dimension. **CONFIRMED**.
  - Repository-level: `SavePrivate_OperationIdReuse_DifferentText_IsConflict` (`PrivateMessagingIntegrationTests.cs:389`) and `SavePrivate_OperationIdReuse_DifferentConversation_IsConflict` (line 409) — real-DB conflict detection. **CONFIRMED**.
  - Client UX mapping: `"operation_conflict"` → Vietnamese message in `src/Chat.Client.Wpf/PrivateChatWindow.xaml.cs` (`ErrorToVietnamese`, commit `8348537`). **CONFIRMED**.

### 5.5 Residual concurrency observations (no action taken)

- **O1 — recipientUsername-form forward race window (INFERRED, benign):** in the username-address form, two racing requests each resolve the recipient independently; only the insert-winner forwards. If the recipient's session disconnects between the winner's `_sessions.Get` and `TrySend`, the event is silently dropped — by design (offline recovery via `private.history_get`). No duplication or cross-user leak is possible from this window.
- **O2 — conversationId-form conflict vs. canonical pair (CONFIRMED safe):** the conflict rule compares the stored row's conversation against the *authorized* conversation (participant check already passed), so a conflict can never be used to probe another conversation's existence or content — the response is identical (`operation_conflict`) whether or not the caller is a participant of the stored conversation... **Correction/precision:** the participant check for the *requested* conversation happens first; a non-participant requesting a foreign conversation id gets `not_found` before any save. The conflict path is only reachable for the caller's own conversation. **CONFIRMED**.
- **O3 — block-check TOCTOU (INFERRED, pre-existing):** the bidirectional block check (lines 253–287) runs before the save; a block committed between the check and the save lets that one message through. This is a standard check-then-act window present in the approved design; noted for awareness, not in M4-T5.1 scope.

---

## 6. Regression-test coverage map

| Finding | Test file | Test name(s) | Status |
|---|---|---|---|
| G1 global excludes private | `Tests/IntegrationTests/Chat.Server.Tests/PrivateMessagingIntegrationTests.cs` | `GetGlobalHistory_ExcludesPrivateMessages` | Present, **CONFIRMED** |
| 5.1 one row (sequential retry) | same | `SavePrivate_IdenticalRetry_ReturnsOriginalRow_NoDuplicate` | Present, **CONFIRMED** |
| 5.1 one row (concurrent) | same | `SavePrivate_ConcurrentIdenticalRetries_PersistOneMessage` | Present, **CONFIRMED** |
| 5.2 no duplicate forward | `Tests/IntegrationTests/Chat.Server.Tests/PrivateMessageHandlerTests.cs` | `Send_DuplicateOperationId_DoesNotForwardToRecipient` | Present, **CONFIRMED** |
| 5.2 exactly one forward / offline | same | `Send_RecipientOnline_ForwardsPrivateReceived`, `Send_RecipientOffline_AcksWithoutForward` | Present, **CONFIRMED** |
| 5.4 conflict rejected (handler) | same | `Send_OperationIdReuse_DifferentText_Rejected`, `Send_OperationIdReuse_DifferentConversation_Rejected`, `Send_OperationIdReuse_DifferentRecipient_Rejected`, `Send_OperationIdConflict_DoesNotForwardToRecipient` | Present, **CONFIRMED** |
| 5.4 conflict detected (repository) | `PrivateMessagingIntegrationTests.cs` | `SavePrivate_OperationIdReuse_DifferentText_IsConflict`, `SavePrivate_OperationIdReuse_DifferentConversation_IsConflict` | Present, **CONFIRMED** |
| P1 history authorization | `PrivateMessageHandlerTests.cs` | `History_Unauthenticated_Rejects`, `History_NonParticipant_ReturnsNotFound`, `History_Participant_ReturnsPage`, `History_KeysetPagination_PassesBeforeId`, `History_HasMore_ComesFromRepositoryProbe` | Present, **CONFIRMED** |
| Pagination hasMore (private) | both files | `History_HasMore_ComesFromRepositoryProbe`; `GetPrivateHistory_EmptyConversation_HasMoreFalse`, `GetPrivateHistory_PartialPage_HasMoreFalse`, `GetPrivateHistory_ExactlyFullFinalPage_HasMoreFalse`, `GetPrivateHistory_MultiplePages_NoMissingOrDuplicate` | Present, **CONFIRMED** |

Coverage gaps identified (observations only, no tests written per investigation-only constraint):

- **Gap 1 (UNKNOWN→INFERRED low risk):** no test exercises the `winner is null → throw` branch in the 23505 catch (`EfMessageRepository.cs:178-179`); it is defensively unreachable under the unique index.
- **Gap 2:** no automated test asserts that `private.received` is never observed by a *third* user (the single-session forward makes this structurally impossible — B1 — but there is no negative test at the session-manager level). Rated **INFERRED-safe** from code, not test-proven.
- **Gap 3:** global `history.get` exactly-full-page `hasMore` flaw (§2 observation) has **no** regression test — it is pre-existing and was explicitly out of M4-T5.1 scope.

---

## 7. Summary of conclusions

| Objective | Result | Rating |
|---|---|---|
| Every `messages` query audited | 6 queries, all in `EfMessageRepository.cs`; 4 handler call sites; no raw SQL | **CONFIRMED** |
| Global queries exclude private messages | `ConversationId == null` filter in `GetHistoryAsync`; global writes never set `ConversationId` | **CONFIRMED** |
| Private queries enforce participant authorization | `IsParticipantAsync` gate before both private read and private write; active-membership semantics | **CONFIRMED** |
| No API returns another conversation's messages | Only two read APIs, both scoped/authorized as above | **CONFIRMED** |
| No event broadcasts private messages globally | Private forward is single-session `_sessions.Get(...).TrySend(...)`; `Broadcast` used only for global chat/presence | **CONFIRMED** |
| Concurrent identical `private.send`: exactly one row | Unique index `UX_messages_sender_operation` + 23505 race re-read | **CONFIRMED** |
| Concurrent identical `private.send`: exactly one forward | `WasDuplicate` guard; only insert-winner forwards | **CONFIRMED** |
| Concurrent identical `private.send`: consistent ACKs | Both callers get winner's ids/timestamp; only message string differs | **CONFIRMED** |
| Conflicts never forward events | `IsConflict` early-return before forward block | **CONFIRMED** |
| Regression tests cover all findings | Coverage map §6 complete for in-scope findings; 3 minor gaps noted | **CONFIRMED** (gaps **INFERRED** low-risk) |

### Observations flagged for future tasks (NO changes made in this investigation)

1. **Global `history.get` hasMore flaw (pre-existing):** `EfMessageRepository.GetHistoryAsync` fetches only `fetchLimit` (line 88) while `HistoryMessageHandler.cs:106-108` computes `hasMore = count > limit` — an exactly-full final page incorrectly reports `hasMore=true`. Same defect class as private D3; the repository doc comment (lines 10–13) is stale. Out of M4-T5.1 scope.
2. **Block-check TOCTOU window** in `private.send` (§5.5 O3) — pre-existing, accepted design.
3. **Test gaps** §6 Gap 1–3 — candidates for a future hardening task.

**No source code, test, configuration, or schema files were modified for this investigation.** The only artifact is this report.

---

## 8. Evidence index (files read during this investigation)

- `src/Chat.Server.Infrastructure/EfMessageRepository.cs` (lines 1–260)
- `src/Chat.Server.Core/IMessageRepository.cs` (grep-verified signatures)
- `src/Chat.Server/Handlers/PrivateMessageHandler.cs` (lines 1–455)
- `src/Chat.Server/Handlers/PrivateHistoryHandler.cs` (lines 95–130 + grep)
- `src/Chat.Server/Handlers/HistoryMessageHandler.cs` (lines 1–130)
- `src/Chat.Server/Handlers/ChatMessageHandler.cs` (lines 40–100)
- `src/Chat.Server/ChatHub.cs` (Broadcast, lines 69–73)
- `src/Chat.Server.Infrastructure/EfConversationRepository.cs` (lines 130–215)
- `src/Chat.Server.Infrastructure/ChatDbContext.cs` (lines 420–460)
- `Tests/IntegrationTests/Chat.Server.Tests/PrivateMessageHandlerTests.cs` (lines 490–930)
- `Tests/IntegrationTests/Chat.Server.Tests/PrivateMessagingIntegrationTests.cs` (lines 355–600)
- Workspace-wide greps: `context.Messages`, `GetHistoryAsync|GetPrivateHistoryAsync|SavePrivateAsync|_messages\.`, `Broadcast|TrySend|_sessions\.Get`, `ExecuteSql|FromSql|SqlQuery`, `MessageEntity`, regression-test name search.
