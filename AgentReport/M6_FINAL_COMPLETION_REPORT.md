# M6 FINAL COMPLETION REPORT

**Milestone:** M6 — Final completion task (4 authorized areas)
**Branch:** `userGUIdev`
**Date:** 2026-12-08
**Status:** All four phases COMPLETE. M6 NOT frozen — awaiting user review.

---

## 1. Status of the Four Authorized Phases

| Phase | Scope | Status |
|---|---|---|
| A | NOTI-04 — Unread count | ✅ COMPLETE (implemented, tested, committed) |
| B | O3 — Group management push events | ✅ COMPLETE (implemented, tested, committed) |
| C | PRIVATE block/commit authorization race | ✅ COMPLETE (smallest consistent correction applied) |
| D | Attachment message rendering | ✅ COMPLETE (implemented, tested, committed) |

---

## 2. Implementation Summary

### Phase A — NOTI-04 Unread Count (14 commits)

- `IMessageRepository`: `MarkConversationReadAsync` (monotonic cursor advance) + `GetUnreadCountAsync`; `MarkReadStatus` enum.
- `EfMessageRepository`: FOR SHARE on the live conversation row → ACTIVE membership check → atomic monotonic UPDATE of `conversation_members.last_read_message_id` (never regresses; concurrent mark-reads converge on the highest id). Unread count = messages with `id > cursor`, `sender != caller`, not soft-deleted, respecting the `history_access_from` boundary.
- Protocol: `private.mark_read`, `private.unread_count_get`, `private.unread_count_result` + `MarkReadRequest` / `UnreadCountRequest` / `UnreadCountResult` / `UnreadStatus`.
- Handlers: `MarkReadHandler`, `UnreadCountHandler` (auth → payload → caller resolution → repository → status mapping).
- Client: `IChatTransport` + `TlsChatConnection` methods; `FakeChatTransport` stubs.
- WPF: unread badge on the conversation list (per-row count, "99+" cap, hidden on transport errors); opening a conversation fires a fire-and-forget mark-read with `messageId: long.MaxValue`.

### Phase B — O3 Group Management Push Events (17 commits)

- Protocol: new message type `groups.event`; `Contracts.GroupEvent(EventType, ConversationId, GroupName, ActorUsername, TargetUsername, NewRole)` + `GroupEventTypes` (`member_added`, `member_removed`, `member_left`, `role_changed`, `group_deleted`).
- New `GroupEventPublisher` (singleton, shared by all management handlers): reads the ACTIVE member list INSIDE the per-group delivery gate AFTER the commit, pushes `groups.event` to every ONLINE ACTIVE member except the actor via `SessionManager.TrySend`. Fire-safe: `InvalidOperationException`/`DbException` are swallowed — a delivery failure never fails a committed operation.
- Wired into: `GroupLeaveHandler` (member_left), `GroupRemoveMemberHandler` (member_removed), `GroupSetRoleHandler` (role_changed, carries the normalized new role), `GroupDeleteHandler` (group_deleted via a dedicated `PublishGroupDeletedAsync` — the group row is already soft-deleted so the live-group check would suppress the push), `GroupReviewInvitationHandler` (member_added on approval only; rejections never notify).
- New read-only `IGroupInvitationRepository.FindInvitationDetailAsync` (+ `GroupInvitationDetail` record, EF implementation) so the review handler can address the member_added event from the invitation id.
- WPF: `ChatWindow` renders `groups.event` as a Vietnamese system notification line per event type.

### Phase C — PRIVATE Block/Commit Race (6 commits)

**Finding (reported as required):** private TEXT messaging has the SAME race — `PrivateMessageHandler` performs the bidirectional block check as a plain read before `SavePrivateAsync` (no transaction), so a block committing between the check and the persist is missed. This is a **documented limitation**, unchanged: closing it requires either a new locking policy for the text path or moving the block check into `SavePrivateAsync` — both are broader changes than the authorized "smallest consistent correction" for the attachment path, so per the task instruction this phase was NOT stopped, but the text-path race is reported here for a decision.

**Correction applied (attachment path only):**
- `AttachmentSendAuthorizationStatus` gained a `Blocked` outcome.
- `SaveAttachmentMessageAsync` now re-checks the bidirectional block state INSIDE the persist transaction, AFTER the FOR SHARE lock on the PRIVATE conversation row (mirroring the existing membership check). The other participant's id is read from the canonical `user_low_id`/`user_high_id` columns.
- `BlockUserAsync` now takes FOR UPDATE on the pair's PRIVATE conversation row (when one exists) as the serialization point — the same approved S4 lock pattern as the group revocation gate. Whichever transaction commits first wins: a block that commits first makes the persist's re-check fail; a persist that commits first was authorized at its linearization point. No deadlock is possible (single lock, consistent order).
- `AttachmentTransferServer.FinalizeUploadAsync` maps `Blocked` to the existing compensation path (promoted file deleted, generic rejected byte — the wire cannot carry the distinction, task §17).
- DI: `EfMessageRepository` gained an optional `BlockChecker` delegate backed by the shared `IFriendRepository` (legacy single-arg ctor preserved for existing tests).

### Phase D — Attachment Message Rendering (10 commits)

- Protocol (additive, backward-compatible): optional `MessageType = "TEXT"` appended as the LAST positional parameter of `PrivateMessageItem`, `GroupMessageItem`, `PrivateReceivedEvent`, `GroupReceivedEvent`. Legacy payloads missing the field deserialize as TEXT.
- `PrivateMessageRow` gained `MessageType`; both history queries select it; both history handlers map it; text pushes are tagged `"TEXT"`, attachment pushes `"ATTACHMENT"`.
- WPF: `PrivateLine`/`GroupLine` records carry `IsAttachment`; ATTACHMENT lines render with a `📎 ` marker (Text = original filename); double-click starts a download ONLY for attachment lines (the previous heuristic that fired a doomed token request on every line is removed); live pushes and history rows render identically.

---

## 3. Schema / Protocol Changes

**Schema:** NONE. No migration was needed — `conversation_members.last_read_message_id` already existed (Phase A uses it); Phases B/C/D use existing tables/columns.

**Protocol (all additive, backward-compatible):**
- New message type: `groups.event`.
- New payloads: `GroupEvent`, `MarkReadRequest`, `UnreadCountRequest`, `UnreadCountResult`.
- Optional trailing `MessageType` field (default `"TEXT"`) on `PrivateMessageItem`, `GroupMessageItem`, `PrivateReceivedEvent`, `GroupReceivedEvent`.
- New client transport methods: `MarkConversationReadAsync`, `GetUnreadCountAsync`.

---

## 4. Security / Concurrency Guarantees

- **O5 preserved:** group events read the member list INSIDE the per-group delivery gate AFTER the commit — a removed member is never a recipient of the member_removed event; former members never receive live pushes. `GroupManagementConcurrencyTests` U1/U2 still pass.
- **Post-commit only:** events are emitted only on `GroupManagementOutcome.Success`; a failed/rolled-back operation never notifies anyone (tested).
- **No duplicate push:** idempotent retries never reach the publisher (retries produce NotActiveMember/GroupNotFound, not Success); the actor is always excluded (they already got the management_result ACK) (tested).
- **No membership leak:** each event names exactly one target member; recipients never receive a member list.
- **Block/commit linearization:** the FOR UPDATE (block) / FOR SHARE (persist) pair on the PRIVATE conversation row makes block-vs-persist exactly-once linearizable — tested with a forced concurrent race (exactly one of Saved/Blocked, no deadlock, no partial state).
- **Idempotency preserved:** the block re-check runs AFTER the idempotency fast path, so a retry of a pre-block authorized upload still returns Duplicate (original authorization wins) — tested.
- **GROUP unaffected:** the block re-check is PRIVATE-only; group attachments still authorize via ACTIVE membership — tested.
- **Lock ordering unchanged:** DB lock → delivery gate → outbound channel; no new lock cycles introduced.

---

## 5. Targeted Test Results

| Suite | Command filter | Result |
|---|---|---|
| `UnreadCountTests` (real PG) | `FullyQualifiedName~UnreadCountTests` | 10/10 Passed |
| `GroupEventPublisherTests` (new, in-memory) | `FullyQualifiedName~GroupEventPublisherTests` | 10/10 Passed |
| Group handler suites | `GroupManagementConcurrencyTests\|GroupApprovalHandlerTests\|GroupInvitationHandlerTests\|GroupMessageHandlerTests` | 79/79 Passed |
| `AttachmentLifecycleTests` (real PG, incl. 7 new Phase C race tests) | `FullyQualifiedName~AttachmentLifecycleTests` | 15/15 Passed |
| Private/group messaging + history + lifecycle (real PG) | 4-suite filter | 67/67 Passed |
| Client unit tests | full project | 99/99 Passed |

New Phase C tests: block-before-persist rejected (both directions), no-block no-false-positive, block-after-commit message stays, concurrent block+persist exactly-one-linearization (5/5 stable), GROUP unaffected, retry-after-block returns Duplicate.

---

## 6. Full Regression Results (run once, after all phases)

| Suite | Result |
|---|---|
| `Chat.Protocol.Test` | **49/49 Passed** |
| `Chat.Client.Tests` | **99/99 Passed** |
| `Chat.Server.Tests` (with `CHATAPP_TEST_DB` → securechat_test) | **884/884 Passed** |

Exact commands: `dotnet test <csproj> --no-build --nologo` per project; server run with `CHATAPP_TEST_DB=Host=localhost;Port=5432;Database=securechat_test;...`.

**Pre-existing flaky test fixed (1 commit):** `GroupApprovalIntegrationTests.ThreeWay_RespondApproveReject_ExactlyOneTerminalOutcome` asserted `ReviewedBy != null ⇔ APPROVED`, but a REJECTED review also sets `ReviewedBy` — the test only passed when respond/approve won the three-way race. Verified failing on the pre-task codebase (commit `0b5fede`, ancestor of session-start HEAD `fd1e256`) before correcting the assertion to `ReviewedBy != null ⇔ status != WAITING_APPROVAL`; 5/5 stable afterwards. Test-assertion fix only — no production code touched.

---

## 7. Remaining Known Issues

1. **Private TEXT block/commit race (reported, NOT fixed):** `PrivateMessageHandler` checks blocks outside any transaction; a block committing between the check and `SavePrivateAsync` is missed. Closing it requires a locking-policy decision (e.g., FOR UPDATE on the pair's conversation row in the text path, or moving the check into `SavePrivateAsync`). Per the task instruction this was reported instead of redesigned; the attachment path (Phase C) is closed.
2. **Group events are push-only:** offline members do not receive group-management events on reconnect (no event replay/persistence). Membership state is recoverable via the conversation list; this matches the approved push-notification scope.
3. **Wire limitation (task §17, unchanged):** the attachment upload status byte cannot carry the message id or the Blocked/Duplicate distinction; clients learn details via history reads.
4. **`groups.event` has no WPF GroupChatWindow refresh:** events surface as notification lines in `ChatWindow`; the open `GroupChatWindow` does not live-reload its member list (pre-existing behavior for membership changes).

---

## 8. Files Changed + Commit Hashes

### Phase A — NOTI-04 (14 commits)
| Commit | File |
|---|---|
| `0a81294` | `src/Chat.Server.Core/IMessageRepository.cs` |
| `db3a46a` | `src/Chat.Server.Infrastructure/EfMessageRepository.cs` |
| `16f785b` | `src/Chat.Protocol/MessageTypes.cs` |
| `916c64e` | `src/Chat.Protocol/Contracts.cs` |
| `6d296bd` | `src/Chat.Server/Handlers/MarkReadHandler.cs` |
| `1a7b370` | `src/Chat.Server/Handlers/UnreadCountHandler.cs` |
| `daa0115` | `src/Chat.Server/ServerServiceConfig.cs` |
| `6bbc90f` | `src/Chat.Client.Core/IChatTransport.cs` |
| `b5f3a78` | `src/Chat.Client.Core/TlsChatConnection.cs` |
| `d0f2508` | `Tests/UnitTests/Chat.Client.Tests/FakeChatTransport.cs` |
| `e4c8957` | `Tests/IntegrationTests/Chat.Server.Tests/Fakes.cs` |
| `95482df` | `Tests/IntegrationTests/Chat.Server.Tests/UnreadCountTests.cs` |
| `c2838fe` | `src/Chat.Client.Wpf/ConversationListWindow.xaml` |
| `fd1e256` | `src/Chat.Client.Wpf/ConversationListWindow.xaml.cs` |

### Phase B — O3 (17 commits)
| Commit | File |
|---|---|
| `133257b` | `src/Chat.Protocol/MessageTypes.cs` |
| `ecbecd9` | `src/Chat.Protocol/Contracts.cs` |
| `fd53147` | `src/Chat.Server/Handlers/GroupEventPublisher.cs` (new) |
| `f0d3354` | `src/Chat.Server/Handlers/GroupLeaveHandler.cs` |
| `8139dc7` | `src/Chat.Server/Handlers/GroupRemoveMemberHandler.cs` |
| `1ec470a` | `src/Chat.Server/Handlers/GroupSetRoleHandler.cs` |
| `3f466f5` | `src/Chat.Server/Handlers/GroupDeleteHandler.cs` |
| `33c191f` | `src/Chat.Server/Handlers/GroupReviewInvitationHandler.cs` |
| `8dd95a9` | `src/Chat.Server.Core/Groups/IGroupInvitationRepository.cs` |
| `6581ebf` | `src/Chat.Server.Infrastructure/EfGroupRepository.cs` |
| `ed1c8d1` | `src/Chat.Server/ServerServiceConfig.cs` |
| `b83a95e` | `src/Chat.Client.Wpf/ChatWindow.xaml.cs` |
| `637c7de` | `Tests/IntegrationTests/Chat.Server.Tests/GroupEventPublisherTests.cs` (new) |
| `d5abfbe` | `Tests/IntegrationTests/Chat.Server.Tests/GroupApprovalHandlerTests.cs` |
| `984db7b` | `Tests/IntegrationTests/Chat.Server.Tests/GroupInvitationHandlerTests.cs` |
| `1e9b5f7` | `Tests/IntegrationTests/Chat.Server.Tests/GroupManagementConcurrencyTests.cs` |

### Phase C — Block/commit race (6 commits)
| Commit | File |
|---|---|
| `b43ecad` | `src/Chat.Server.Core/IMessageRepository.cs` |
| `b5808a9` | `src/Chat.Server.Infrastructure/EfMessageRepository.cs` |
| `2ef755e` | `src/Chat.Server.Infrastructure/EfFriendRepository.cs` |
| `89e1021` | `src/Chat.Server.Infrastructure/InfrastructureServiceConfig.cs` |
| `a7d4ee7` | `src/Chat.Server/FileTransfer/AttachmentTransferServer.cs` |
| `f2206ab` | `Tests/IntegrationTests/Chat.Server.Tests/AttachmentLifecycleTests.cs` |

### Phase D — Attachment rendering (10 commits)
| Commit | File |
|---|---|
| `f232b3b` | `src/Chat.Protocol/Contracts.cs` |
| `498264e` | `src/Chat.Server.Core/IMessageRepository.cs` |
| `e25d619` | `src/Chat.Server.Infrastructure/EfMessageRepository.cs` |
| `53bf38a` | `src/Chat.Server/Handlers/PrivateHistoryHandler.cs` |
| `ee45bc3` | `src/Chat.Server/Handlers/GroupHistoryHandler.cs` |
| `da9ff83` | `src/Chat.Server/Handlers/PrivateMessageHandler.cs` |
| `3abc706` | `src/Chat.Server/Handlers/GroupSendMessageHandler.cs` |
| `0a052af` | `src/Chat.Server/FileTransfer/AttachmentTransferServer.cs` |
| `455f388` | `src/Chat.Client.Wpf/PrivateChatWindow.xaml.cs` |
| `e80bf3c` | `src/Chat.Client.Wpf/GroupChatWindow.xaml.cs` |

### Regression fix (1 commit)
| Commit | File |
|---|---|
| `ec42239` | `Tests/IntegrationTests/Chat.Server.Tests/GroupApprovalIntegrationTests.cs` |

**Total: 48 commits** (14 + 17 + 6 + 10 + 1). Every commit contains exactly one file; each was staged explicitly and verified with `git diff --cached --stat` before committing. Nothing pushed.

---

## 9. M6 Freeze Recommendation

**Recommendation: M6 is functionally complete and NOT frozen.** All four authorized areas are implemented, tested (targeted + full regression green: 49 Protocol / 99 Client / 884 Server), and committed on `userGUIdev`. Per the standing instruction, this report is the stopping point — **do not create the `milestone6` branch or update `docs/MILESTONE_HISTORY.md` until the user reviews this report and explicitly approves the freeze.**

Open decision for the user (from §7.1): whether to authorize closing the private TEXT block/commit race with the same S4 lock pattern applied in Phase C (small, consistent with the attachment fix), or to accept it as a documented limitation for M6.
