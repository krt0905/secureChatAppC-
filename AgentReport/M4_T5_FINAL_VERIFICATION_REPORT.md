# M4-T5 Final Verification Report — Bidirectional Communication Blocking Policy

**Milestone:** M4 · **Task:** T5 (policy change) · **Branch:** `userGUIdev` · **Date:** 2026-12-07
**Status:** COMPLETED — awaiting review. M4-T6 NOT started; M4 NOT frozen.

---

## 1. Approved policy change

Blocking now prevents private communication in **BOTH directions**:

- A private message is rejected (`blocked`) when **either** user has blocked the other:
  `IsBlockedAsync(senderId, recipientId) OR IsBlockedAsync(recipientId, senderId)`.
- The `blocked_users` table remains **dairectional** (schema unchanged).
- No reverse block row is ever created automatically.
- Unblock still removes only the blocker's own row; friendships are never restored.
- Existing conversations and message history are untouched.
- The policy applies to **both address forms**: `recipientUsername` and `conversationId`.
- Preserved invariants: save → ACK → forward, `operationId` idempotency, RequestId correlation, TLS validation.

Recorded in `docs/DECISION_OVERRIDES.md` (row "Communication blocking (approved 2026-12-07)").

## 2. Existing-code touchpoints

| Touchpoint | Change |
|---|---|
| `src/Chat.Server/Handlers/PrivateMessageHandler.cs` | Block check now queries BOTH directions before any write — once in the `recipientUsername` path (after recipient resolution + self-check) and once in the `conversationId` path (after participant authorization, other member id derived from the canonical pair `UserLowId`/`UserHighId`). Rejection happens before `FindOrCreatePrivateAsync`/`SavePrivateAsync`, so a blocked message is never persisted or forwarded. |
| `src/Chat.Server.Core/Friends/IFriendRepository.cs` | `IsBlockedAsync` contract doc updated (method signature and directional semantics unchanged). |
| `src/Chat.Server.Infrastructure/EfFriendRepository.cs` | Comment updated; implementation unchanged — still matches only the exact `(blocker → blocked)` row. |
| `docs/DECISION_OVERRIDES.md` | New approved-decision row. |

No schema changes. No client/WPF changes required (the `blocked` error code and its Vietnamese mapping already exist).

## 3. Test coverage added

**Unit (in-memory, `PrivateMessageHandlerTests.cs`)** — fake upgraded to a directional `BlockedPairs` set + `BlockChecks` log:
- `Send_RecipientBlockedSender_RejectsWithBlocked` — asserts BOTH directions were checked, nothing persisted, no conversation created.
- `Send_SenderBlockedRecipient_RejectsWithBlocked` — sender-blocks-recipient now also rejects (policy change).
- `Send_BothBlocked_RejectsWithBlocked`.
- `Send_NoBlock_Succeeds`.
- `Send_ByConversationId_BidirectionalBlockEnforced` — conversationId form checks both directions against the other member; nothing persisted.
- `Send_ByConversationId_NoBlock_Succeeds`.

**PostgreSQL integration (`PrivateMessagingIntegrationTests.cs`)**:
- `IsBlocked_Directional_OnlyExactDirectionMatches` — the table itself stays directional.
- `BidirectionalBlockPolicy_AllScenarios_Enforced` — full lifecycle: no block (both directions OK) → A blocks B (both rejected) → B blocks A too (both rejected) → A unblocks B while B still blocks A (both rejected) → no remaining blocks (both directions OK again).
- `BidirectionalBlockPolicy_BlocksB_BothDirectionsRejected` — A blocks B only; B → A still rejected by the policy.
- `BidirectionalBlockPolicy_BlockedMessageNotPersisted_HistoryIntact` — pre-block message remains in history; the policy gate rejects after the block.

## 4. Build results

```
dotnet build ChatApp.sln -p:EnableWindowsTargeting=true
Build succeeded. 0 Error(s)   (76 warnings — all pre-existing)
```

## 5. Test results

| Suite | Command | Result |
|---|---|---|
| Protocol | `dotnet test Tests/UnitTests/Chat.Protocol.Tests/Chat.Protocol.Test.csproj --no-build --nologo` | **Passed: 49/49** |
| Client | `dotnet test Tests/UnitTests/Chat.Client.Tests/Chat.Client.Tests.csproj --no-build --nologo` | **Passed: 63/63** |
| Server (incl. PostgreSQL) | `$env:CHATAPP_TEST_DB='…'; dotnet test Tests/IntegrationTests/Chat.Server.Tests/Chat.Server.Tests.csproj --no-build --nologo` | **Passed: 452/452** |

**Total: 564 passed, 0 failed, 0 skipped** (was 557 before the policy change; +7 net new tests).

## 6. Commits (one file each)

| Commit | File |
|---|---|
| e53ee27 | src/Chat.Server/Handlers/PrivateMessageHandler.cs |
| 07098ca | src/Chat.Server.Core/Friends/IFriendRepository.cs |
| 29db70e | src/Chat.Server.Infrastructure/EfFriendRepository.cs |
| 44fa620 | Tests/IntegrationTests/Chat.Server.Tests/PrivateMessageHandlerTests.cs |
| 6490318 | Tests/IntegrationTests/Chat.Server.Tests/PrivateMessagingIntegrationTests.cs |
| cae7aca | docs/DECISION_OVERRIDES.md |
| *(this report)* | AgentReport/M4_T5_FINAL_VERIFICATION_REPORT.md |

## 7. Remaining risks

1. The bidirectional check issues **two sequential queries** per send (username path) — negligible at the 50-concurrent-user target; could be collapsed into one query later if needed.
2. `PrivateChatWindow` still opens from SearchWindow by username; the conversationId path is exercised by handler/integration tests but has no dedicated WPF entry point yet (M4-T6 conversation list will add one).
3. Untracked scratch files (logs, probe scripts, `server-storage/`) remain uncommitted, as required.
