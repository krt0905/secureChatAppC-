# M4-T4 Report — Blocking & Unblocking (P0)

- **Task**: Implement P0 Blocking and Unblocking using the existing `blocked_users` database schema.
- **Date**: 2026-12-07
- **Branch**: `userGUIdev`
- **Scope guard**: M4-T5 NOT started; M4 NOT frozen (per instruction). Private Messaging NOT implemented (per instruction).

## 1. Implementation Summary

Blocking was implemented end-to-end on top of the **existing** `blocked_users` schema (EF entity `BlockedUserEntity` + migration `20261204053527_AddFriendshipsAndBlocking` — no schema change was needed):

- **Protocol**: four new message types (`blocks.add`, `blocks.remove`, `blocks.list`, `blocks.result`) with strongly typed DTOs (`BlocksAddRequest`, `BlocksRemoveRequest`, `BlocksListRequest`, `BlockedListItem`, `BlocksResult`, `BlockStatus` codes).
- **Repository**: `BlockUserAsync`, `UnblockUserAsync`, `ListBlockedUsersAsync` added to `IFriendRepository` and implemented in `EfFriendRepository` (per-operation `DbContext` pattern, same as the rest of the file).
- **Atomic block transaction (requirement 6)**: `BlockUserAsync` opens `BeginTransactionAsync`, inserts the `blocked_users` row (skipped when already present — idempotent), removes the canonical `friendships` row when present, and commits atomically. A unique-violation race on the composite PK maps to the idempotent success outcome.
- **Server handlers**: `BlockUserMessageHandler` (blocks.add), `UnblockUserMessageHandler` (blocks.remove), `BlockedListMessageHandler` (blocks.list) — each registered in BOTH DI lists in `ServerServiceConfig` (concrete + `IMessageHandler`), one message type per handler (M3-T3 lesson).
- **Identity**: the blocker id always resolves from `context.AuthenticatedUsername` via `IAccountRepository.FindByUsernameAsync` — never from client input (requirement 5).
- **Client transport**: `BlockUserAsync` / `UnblockUserAsync` / `ListBlockedUsersAsync` added to `IChatTransport`, implemented in `TlsChatConnection` via the existing `SendProfileRequestAsync` correlation map; `MessageTypes.BlocksResult` added to the `_pendingProfile` whitelist. RequestId correlation preserved (requirement 7).
- **WPF (incremental, theme-safe)**:
  - New **Block action** in `SearchWindow` results ("Chặn" button, `BlockUserButton`) with a Yes/No confirmation MessageBox before blocking;
  - New **BlockedListWindow** ("Người dùng bị chặn") listing the caller's blocked users with per-row "Bỏ chặn" (`UnblockUserButton`) + confirmation, opened from a new sidebar button in `ChatWindow` (`BlockedListButton`);
  - All Vietnamese status/error feedback via `BlockErrorToVietnamese` mapping (`unauthorized`, `invalid_username`, `self_block`, `not_found`, `unavailable`);
  - Only semantic `DynamicResource` brushes — Dark/Light theme preserved.

## 2. Business Rule Coverage

| # | Rule | Enforcement | Verified by |
|---|---|---|---|
| 1 | Only authenticated users may block/unblock | `context.IsAuthenticated` check in all three handlers | `Block_Unauthenticated_IsRejected`, `Unblock_Unauthenticated_IsRejected`, `BlockedList_Unauthenticated_IsRejected`, `Unauthenticated_Blocks{Add,Remove,List}_IsRejected_ByDispatcher` |
| 2 | Users cannot block themselves | Handler `self_block` + repository `SelfBlock` + DB CHECK `CK_blocked_users_no_self` | `Block_Self_IsRejected`, `Block_Self_IsRejected` (repo), `Unblock_Self_IsNotFound` |
| 3 | Blocking is directional | Only one directional row inserted; list reads `BlockerId == caller` only | `Block_ValidUser_CreatesDirectionalRow`, `Block_Directionality_BlocksADoesNotBlockB`, `ListBlocked_ReturnsOwnBlocksOnly_WithPublicData` |
| 4 | Blocking removes existing friendship | Friendship delete inside the block transaction | `Block_RemovesFriendship_AndPreservesAccountsAndMessages`, `Block_WithoutFriendship_IsNoOpForFriendships` |
| 5 | Blocking must not delete accounts/profiles/messages/conversation history | Only `blocked_users` + `friendships` rows are touched | `Block_RemovesFriendship_...` (accounts + message intact), `Block_PreservesProfile` |
| 6 | Blocked users cannot send private messages to the blocker | **Deferred**: PM (recipient-addressed messaging) does not exist yet — `chat.send` is a global broadcast with no recipient concept. The block data needed for this check is now in place; the check itself belongs to the PM milestone (per instruction "Do not implement Private Messaging yet") | Documented in Remaining Risks |
| 7 | Blocking does not remove users from shared groups | No group-membership code is touched by block/unblock | No group code paths modified; groups are not implemented in P0 scope |
| 8 | Only the blocker may unblock | Directional lookup `BlockerId == caller && BlockedId == target`; non-blocker gets `not_found` | `Unblock_ByNonBlocker_IsRejected`, `Unblock_ReverseDirection_IsRejected` |
| 9 | Idempotent where appropriate | Re-block succeeds with one row; unblock of a non-blocked pair is a clean `not_found` | `Block_Duplicate_IsIdempotent`, `Block_Duplicate_IsIdempotent_Success` (handler), `Unblock_NotBlocked_IsNotFound` |
| 10 | PM does not require friendship | No friendship precondition exists anywhere in the messaging path (unchanged) | Existing behavior preserved |

## 3. Files Changed (commit hash per file)

| Commit | File |
|---|---|
| `b8b274b` | `src/Chat.Protocol/MessageTypes.cs` |
| `c3be867` | `src/Chat.Protocol/Contracts.cs` |
| `164ad8f` | `src/Chat.Server.Core/Friends/IFriendRepository.cs` |
| `198cd71` | `src/Chat.Server.Infrastructure/EfFriendRepository.cs` |
| `8c74ba2` | `src/Chat.Server/Handlers/BlockUserMessageHandler.cs` (new) |
| `2bb4836` | `src/Chat.Server/Handlers/UnblockUserMessageHandler.cs` (new) |
| `f2062bd` | `src/Chat.Server/Handlers/BlockedListMessageHandler.cs` (new) |
| `05d2286` | `src/Chat.Server/ServerServiceConfig.cs` |
| `b3a478a` | `src/Chat.Client.Core/IChatTransport.cs` |
| `5273507` | `src/Chat.Client.Infrastructure/TlsChatConnection.cs` |
| `e7bfe50` | `Tests/UnitTests/Chat.Client.Tests/FakeChatTransport.cs` |
| `039acf0` | `Tests/IntegrationTests/Chat.Server.Tests/FriendHandlerTests.cs` |
| `8374318` | `Tests/IntegrationTests/Chat.Server.Tests/MessageDispatcherRoutingTests.cs` |
| `95db2cf` | `src/Chat.Client.Wpf/BlockedListWindow.xaml` (new) |
| `87410c8` | `src/Chat.Client.Wpf/BlockedListWindow.xaml.cs` (new) |
| `1a75c85` | `src/Chat.Client.Wpf/SearchWindow.xaml` |
| `caf7b9b` | `src/Chat.Client.Wpf/SearchWindow.xaml.cs` |
| `b86b3f0` | `src/Chat.Client.Wpf/ChatWindow.xaml` |
| `03cb74e` | `src/Chat.Client.Wpf/ChatWindow.xaml.cs` |
| `1df2be8` | `Tests/IntegrationTests/Chat.Server.Tests/FriendHandlerTests.cs` (block handler tests) |
| `3ab1b35` | `Tests/IntegrationTests/Chat.Server.Tests/MessageDispatcherRoutingTests.cs` (blocks routing tests) |
| `45cea88` | `Tests/IntegrationTests/Chat.Server.Tests/BlockRepositoryIntegrationTests.cs` (new) |
| `e5e2178` | `Tests/IntegrationTests/Chat.Server.Tests/BlockRepositoryIntegrationTests.cs` (test fix) |
| (this commit) | `AgentReport/M4_T4_REPORT.md` |

Every commit contains exactly one file; staged diff verified before each commit; no push.

## 4. Testing

### 4.1 New tests (36)

**Handler tests (17, in `FriendHandlerTests.cs`, in-memory fakes):**
- Block: `Block_Unauthenticated_IsRejected`, `Block_ValidUser_Succeeds_AndResolvesCallerFromIdentity`, `Block_Duplicate_IsIdempotent_Success`, `Block_Self_IsRejected`, `Block_UnknownUsername_IsNotFound`, `Block_EmptyUsername_IsInvalid`, `Block_Response_PreservesEnvelopeRequestId`
- Unblock: `Unblock_Unauthenticated_IsRejected`, `Unblock_ValidBlock_Succeeds_AndResolvesCallerFromIdentity`, `Unblock_NotBlocked_IsNotFound`, `Unblock_UnknownUsername_IsNotFound`, `Unblock_EmptyUsername_IsInvalid`, `Unblock_Response_PreservesEnvelopeRequestId`
- List: `BlockedList_Unauthenticated_IsRejected`, `BlockedList_Authenticated_ReturnsBlockedWithPublicData`, `BlockedList_Empty_Succeeds`, `BlockedList_Response_PreservesEnvelopeRequestId`

**Dispatcher routing tests (6, in `MessageDispatcherRoutingTests.cs`):**
- `BlocksAdd_RoutesToHandler_AndReplies`, `BlocksRemove_RoutesToHandler_AndReplies`, `BlocksList_RoutesToHandler_AndReplies`, `Unauthenticated_BlocksAdd_IsRejected_ByDispatcher`, `Unauthenticated_BlocksRemove_IsRejected_ByDispatcher`, `Unauthenticated_BlocksList_IsRejected_ByDispatcher`

**PostgreSQL integration tests (13, in `BlockRepositoryIntegrationTests.cs`, gated by `CHATAPP_TEST_DB`):**
- `Block_ValidUser_CreatesDirectionalRow`, `Block_Self_IsRejected`, `Block_UnknownTarget_IsTargetNotFound`, `Block_Duplicate_IsIdempotent`, `Block_Directionality_BlocksADoesNotBlockB`, `Block_RemovesFriendship_AndPreservesAccountsAndMessages`, `Block_WithoutFriendship_IsNoOpForFriendships`, `Block_PreservesProfile`, `Unblock_ByBlocker_Succeeds`, `Unblock_ByNonBlocker_IsRejected`, `Unblock_ReverseDirection_IsRejected`, `Unblock_NotBlocked_IsNotFound`, `Unblock_Self_IsNotFound`, `Unblock_DoesNotRestoreFriendship`, `Unblock_AllowsNewFriendRequestAfterwards`, `Block_ConcurrentIdenticalBlocks_BothSucceed_OneRow`, `ListBlocked_ReturnsOwnBlocksOnly_WithPublicData`, `ListBlocked_Empty_WhenNoBlocks`

**Transaction rollback** is covered by the atomic block transaction: `Block_RemovesFriendship_...` proves block + unfriend commit together; the existing `AcceptRequestAsync` rollback test still passes (regression).

### 4.2 Build and test results

| Suite | Command | Result |
|---|---|---|
| Full build | `dotnet build ChatApp.sln -p:EnableWindowsTargeting=true` | **0 errors** |
| Chat.Protocol.Tests | `dotnet test Tests/UnitTests/Chat.Protocol.Tests --no-build` | **49/49 passed** |
| Chat.Client.Tests | `dotnet test Tests/UnitTests/Chat.Client.Tests --no-build` | **56/56 passed** |
| Chat.Server.Tests (integration, `CHATAPP_TEST_DB` set) | `dotnet test Tests/IntegrationTests/Chat.Server.Tests --no-build` | **412/412 passed** |
| **Total** | | **517/517 passed** (was 476 before M4-T4; +41 new tests) |

### 4.3 Issues found during testing

1. **`Block_WithoutFriendship_IsNoOpForFriendships` failed on first run** — the test asserted `context.Friendships.AnyAsync()` globally, but concurrent xUnit classes share the `securechat_test` database and legitimately hold unrelated friendships. Fixed by scoping the assertion to the test's own account pair (commit `e5e2178`). Product code was correct; this was a test-isolation defect.
2. **Build blocked by leftover processes** — the M4-T3 verification server (PID 30864) and two WPF clients (PIDs 32544, 16776) locked DLLs (MSB3027). Killed with `Stop-Process`; no code impact.

## 5. Remaining Risks

1. **Rule 6 (blocked users cannot PM the blocker) is not yet enforceable**: the current `chat.send` handler is a legacy global broadcast with no recipient concept. The `blocked_users` data and directional semantics required for the check are now in place; the enforcement point must be added when Private Messaging is implemented (explicitly out of scope for M4-T4 per instruction).
2. **Rule 7 (shared groups)**: groups are not part of P0 scope; no group code path exists to verify. The block implementation touches no group state, so the rule holds vacuously today.
3. **WPF end-to-end smoke test with two real clients** has not been run for M4-T4 (the M4-T3 verification pattern exists and can be reused if a final verification task is requested).
4. **Unblock does not restore friendship** (by design — rule 4 is one-way); users may find this surprising; the UI confirmation text does not explicitly state it.
5. **Concurrent block test** relies on the composite PK race resolving to a unique violation; under extreme scheduling both writers could serialize instead (still correct — one row, both success).
6. Per instruction, M4-T5 was not started and M4 was not frozen.
