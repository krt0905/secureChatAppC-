# M6 PRIVATE TEXT BLOCK RACE FIX REPORT

**Milestone:** M6 — Final security correction (authorized task)
**Branch:** `userGUIdev`
**Date:** 2026-12-14
**Status:** COMPLETE. M6 NOT frozen (per task §7 — stop after reporting).

---

## 1. Root Cause

`PrivateMessageHandler` enforced the bidirectional block policy as a
**plain read outside any transaction** (`IFriendRepository.IsBlockedAsync`
in both directions) before calling `IMessageRepository.SavePrivateAsync`,
which persisted the message in its own implicit transaction with **no
lock coupling to block operations**.

Race window: the sender passes both block checks → a block transaction
(`EfFriendRepository.BlockUserAsync`) commits → the sender's persist
commits anyway. The message lands after a conflicting block committed,
authorized only by a stale read. The PRIVATE attachment path had the
identical race and was closed in M6-T3 Phase C; the TEXT path was
reported as a documented limitation in
`AgentReport/M6_FINAL_COMPLETION_REPORT.md` §7.1 and is now closed with
the user's authorization (this task).

## 2. Implementation

The smallest consistent correction — the TEXT path now uses the **same
authorization consistency semantics as the PRIVATE attachment path**
(Phase C), via a new dedicated repository method:

- **`IMessageRepository.SavePrivateTextAsync`** (new): persists a
  PRIVATE TEXT message inside ONE transaction containing:
  1. `FOR SHARE` on the live PRIVATE conversation row
     (`type = 'PRIVATE' AND deleted_at IS NULL`) — the serialization
     boundary; missing row → `ConversationNotFound`.
  2. The idempotency fast path **FIRST** — a retry with the same
     `(sender, operationId)` returns the ORIGINAL row and **skips the
     block re-check** (the original authorization wins; same rule as
     the attachment path). OperationId reuse for a different
     text/conversation → `OperationConflict`.
  3. The **bidirectional block re-check INSIDE the transaction, AFTER
     the FOR SHARE lock** — the other participant's id is read from the
     canonical `user_low_id`/`user_high_id` columns; both directions
     probed through the existing `BlockChecker` delegate (backed by the
     shared `IFriendRepository.IsBlockedAsync`, same `blocked_users`
     aggregate). Block found → rollback, `Blocked`, nothing written.
  4. The insert (unique index `UX_messages_sender_operation` as the
     final idempotency boundary; unique-violation path re-reads the
     winner's row with the same conflict rule).
  5. **COMMIT — the authorization linearization point.**
- **New contract types:** `PrivateSendAuthorization(Status, Message)`
  and `PrivateSendAuthorizationStatus` (`Saved`, `Duplicate`,
  `OperationConflict`, `ConversationNotFound`, `Blocked`,
  `SenderNotFound`, `Failed`) — mirroring
  `AttachmentSendAuthorization`/`GroupSendAuthorization`.
- **`PrivateMessageHandler`** now calls `SavePrivateTextAsync` instead
  of `SavePrivateAsync`. The pre-write block checks remain as a
  fast-fail (unchanged wire behavior for the common cases); the
  in-transaction re-check is the binding one. Status mapping preserved:
  `Blocked` → `blocked`, `ConversationNotFound` → `not_found`,
  `Failed`/null → `unavailable`, `IsConflict` → `operation_conflict`,
  success paths unchanged (same ACK shape, same single forward, no
  forward on duplicate).
- **`EfFriendRepository.BlockUserAsync` unchanged** — it already takes
  `FOR UPDATE` on the pair's PRIVATE conversation row (Phase C), which
  is the compatible lock partner.
- **GROUP messaging untouched** — `GroupSendMessageHandler` still uses
  `SaveGroupMessageAsync`; the block re-check is PRIVATE-only.
- **No migrations, no protocol changes, no client changes.**

## 3. Lock Ordering

Unchanged from the approved S4 pattern:

```
DB row lock (FOR SHARE persist / FOR UPDATE block)
  → delivery gate (group events)
  → outbound channel
```

- Persist: `FOR SHARE` on the PRIVATE conversation row (compatible with
  concurrent sends — both hold FOR SHARE; conflicts with a committing
  block's FOR UPDATE).
- Block: `FOR UPDATE` on the same row (Phase C, unchanged).
- Single lock, consistent order → **no deadlock possible** (verified by
  T07, 5 repeated concurrent rounds).
- **No database locks are held during network I/O**: the handler
  persists and commits first; the ACK and the `private.received` push
  happen strictly after `SavePrivateTextAsync` returns (save → ACK →
  forward, unchanged).

## 4. Authorization Linearization Point

The **COMMIT of the persist transaction**. A send and a block are
totally ordered by the FOR SHARE / FOR UPDATE pair on the PRIVATE
conversation row:

- Block commits first → the persist's in-transaction re-check (which
  runs after lock acquisition, before commit) sees the committed block
  → rollback, `Blocked`, nothing written.
- Persist commits first → the block's FOR UPDATE waits for the commit;
  the message was authorized at its linearization point and stays
  (history is never rewritten by a later block).

A block can never slip between the persist's lock acquisition and its
commit — the window that constituted the original race is closed.

## 5. Idempotency Behavior

Preserved exactly:

- Retry with the same `(sender, operationId)` after a block returns the
  ORIGINAL committed message (`Duplicate`, original id) — the block
  re-check is **skipped** on the fast path (original authorization
  wins), tested by T05.
- Concurrent identical retries persist exactly one row (unique index +
  violation re-read), tested by T06.
- OperationId reuse for a different text/conversation →
  `OperationConflict` → wire code `operation_conflict` (unchanged).
- Duplicates are never re-forwarded to the recipient (unchanged).

## 6. Targeted Tests

New file `Tests/IntegrationTests/Chat.Server.Tests/PrivateTextBlockRaceTests.cs`
(real PostgreSQL `securechat_test`, deterministic barriers — no sleeps):

| Test | Task | Verifies |
|---|---|---|
| `T01_BlockCommittedBeforeSend_IsRejected` | T01 | Block commits → send returns `Blocked`, nothing written |
| `T02_SendCommittedBeforeBlock_MessageStays` | T02 | Send commits → later block leaves the message row |
| `T03_ConcurrentSendAndBlock_BarrierSerialization_NoUnauthorizedCommit` | T03 | Deterministic barrier: the send's re-check is paused INSIDE its transaction (gated `BlockChecker`) while it holds FOR SHARE; the block's FOR UPDATE is locked out until the send commits — proving no block can slip between lock and commit |
| `T03b_FreeConcurrentSendAndBlock_ExactlyOneLinearization` | T03 | Free race: exactly one of Saved/Blocked, never both |
| `T04_BlockInEitherDirection_IsRejected` | T04 | Bidirectional policy (sender-blocks and receiver-blocks both reject) |
| `T05_DuplicateOperationIdAfterBlock_ReturnsOriginalMessage` | T05 | Retry after block → `Duplicate` with the original id, never `Blocked` |
| `T06_ConcurrentIdenticalRetries_PersistExactlyOneMessage` | T06 | One row, one history entry, same id for both callers |
| `T07_ConcurrentSendAndBlock_NoDeadlock` | T07 | 5 repeated concurrent send+block rounds, no fault/hang |
| `T08_GroupMessaging_UnaffectedByBlockRecheck` | T08 | Block between GROUP members does not affect `SaveGroupMessageAsync` |
| `T08b_PrivateTextPath_StillSavesWithoutBlock` | — | No false positive; `TEXT` message type and ordering unchanged |

Plus handler-level coverage: `Send_InTransactionBlockDetected_RejectsWithoutForward`
(generic `blocked` wire code, no recipient forward) and the existing
`PrivateMessageHandlerTests` updated to the new persist path.

**Targeted results (real PG):**

| Suite | Result |
|---|---|
| `PrivateTextBlockRaceTests` | **10/10 Passed** |
| `PrivateMessagingIntegrationTests` + `PrivateMessageHandlerTests` + `BlockRepositoryIntegrationTests` + `AttachmentLifecycleTests` | **89/89 Passed** |

## 7. Full Regression

One run, after all changes (exact commands: `dotnet test <csproj>
--no-build --nologo`; server with `CHATAPP_TEST_DB` → `securechat_test`):

| Suite | Result |
|---|---|
| `Chat.Protocol.Test` | **49/49 Passed** |
| `Chat.Client.Tests` | **99/99 Passed** |
| `Chat.Server.Tests` (real PostgreSQL) | **895/895 Passed** (0 skipped) |

Build: `dotnet build ChatApp.sln -p:EnableWindowsTargeting=true` —
succeeded (only pre-existing offline-NuGet `NU1900` warnings).

(Server count rose 884 → 895: +10 new race tests, +1 new handler test.)

## 8. Remaining Risks

1. **Idempotency-vs-block semantics are by design:** a retry of a
   pre-block authorized send still returns the original message
   (Duplicate). This matches the approved attachment-path rule ("the
   original authorization wins") and the task's requirement 4.
2. **History is not rewritten:** a message committed before a block
   stays in history (T02). Recipients recover it via authorized
   history; the block prevents future sends only. Unchanged policy.
3. **The wire `blocked` code remains generic** — the sender cannot
   distinguish a pre-write rejection from an in-transaction rejection
   (no information leak about who blocked them; requirement 5).
4. **`SavePrivateAsync` (legacy method) is retained** — still used
   directly by ~40 existing integration tests and as the underlying
   shape for group sends; production handlers no longer call it for
   PRIVATE text.

## 9. Files Changed + Commits

| Commit | File |
|---|---|
| `512bd7d` | `src/Chat.Server.Core/IMessageRepository.cs` |
| `ba09995` | `src/Chat.Server.Infrastructure/EfMessageRepository.cs` |
| `98ea4c5` | `src/Chat.Server/Handlers/PrivateMessageHandler.cs` |
| `642730a` | `Tests/IntegrationTests/Chat.Server.Tests/Fakes.cs` |
| `b480b44` | `Tests/IntegrationTests/Chat.Server.Tests/PrivateMessageHandlerTests.cs` |
| `fda4a66` | `Tests/IntegrationTests/Chat.Server.Tests/PrivateTextBlockRaceTests.cs` (new) |

**Total: 6 commits** (report commit excluded). Every commit contains
exactly one file, staged explicitly with `git add <path>` and verified
with `git diff --cached --stat` (= 1 file) before committing. Nothing
pushed; no milestone branches touched.

## 10. Final HEAD

`fda4a66` on `userGUIdev` — "Add private text block race concurrency tests"

Parent chain: `f7cf19e` (M6 final completion report) → `512bd7d` →
`ba09995` → `98ea4c5` → `642730a` → `b480b44` → `fda4a66`.

## 11. Stop

Per task §7: no `milestone6` branch, no `MILESTONE_HISTORY.md` update,
M6 not frozen. Awaiting user review.
