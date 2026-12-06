# M4-T2 Report — Friend Requests

**Milestone:** M4 — Task 2 (Friend Requests)
**Branch:** `userGUIdev`
**Date:** 2026-12-06
**Scope:** P0 friend-request workflows (SRS FRIEND-02/03/04) on the existing `friend_requests` / `friendships` schema.

---

## 1. Implementation Summary

A vertical slice through all layers, reusing the M2-T3 schema with **no
migration** (the tables, check constraints and the partial expression
index `UX_friend_requests_pending_pair` already exist):

- **Protocol** (`Chat.Protocol`): 4 new message types
  (`friends.request`, `friends.list_incoming`, `friends.respond`,
  `friends.result`) and strongly typed DTOs
  (`FriendsSendRequest`, `FriendsRespondRequest`,
  `FriendsListIncomingRequest`, `FriendsRequestItem`, `FriendsResult`,
  `FriendRequestActions`).
- **Core** (`Chat.Server.Core`): new `IFriendRepository` contract with
  explicit `FriendRequestSendStatus` / `FriendRequestRespondStatus`
  enums and a `FriendRequestSummary` record; `IUserProfileRepository`
  gained `GetSettingsAsync` (privacy visibility read).
- **Infrastructure** (`Chat.Server.Infrastructure`): `EfFriendRepository`
  — business rules + transactional accept; `EfUserProfileRepository`
  implements `GetSettingsAsync`; DI registration.
- **Server** (`Chat.Server`): three handlers (one message type each,
  per the M3-T3 dispatcher lesson), registered in both DI lists;
  authorization resolved from the authenticated identity only.
- **Client** (`Chat.Client.Core/Infrastructure`): three new
  `IChatTransport` methods implemented in `TlsChatConnection`;
  `friends.result` joins the existing RequestId correlation map.
- **WPF** (`Chat.Client.Wpf`): "Kết bạn" button on every search result
  row; new `FriendRequestsWindow` (list + Chấp nhận/Từ chối per row);
  "Lời mời kết bạn" sidebar button in `ChatWindow`; all Vietnamese
  status/error feedback; semantic DynamicResource brushes only
  (Dark/Light theme preserved).

## 2. Business Rules (all verified by tests)

| # | Rule | Where enforced | Tests |
|---|---|---|---|
| 1 | Authenticated users can send | Handler rejects `unauthorized` before any data access | `Send_Unauthenticated_IsRejected`, dispatcher `Unauthenticated_FriendsRequest_IsRejected_ByDispatcher` |
| 2 | No self-requests | Handler (id compare, case-variant safe) + `CK_friend_requests_no_self` | `Send_SelfRequest_IsRejected`, `FriendRequest_SelfRequest_Rejected` (M2 schema test) |
| 3 | Duplicate pending rejected | Repo query + expression index race mapping | `Send_DuplicatePendingSameDirection_IsRejected`, `Send_ConcurrentRequests_OnlyOneSucceeds` |
| 4 | Reverse pending rejected, no auto-accept | Repo checks both directions of the unordered pair | `Send_ReversePending_IsRejected_NoAutoAccept`, `Send_ConcurrentReverseRequests_OnlyOneSucceeds` |
| 5 | Receiver must explicitly Accept/Reject | Only `friends.respond` mutates status; receiver-only authorization | `Accept_ByReceiver_Succeeds_AndCreatesFriendship`, `Accept_BySender_IsForbidden`, `Reject_ByThirdParty_IsForbidden` |
| 6 | 24-hour cooldown after rejection | Repo checks latest REJECTED `reviewed_at` | `Send_AfterReject_WithinCooldown_IsRejected`, `Send_AfterCooldownExpired_IsAllowed` |
| 7 | Accept creates bidirectional friendship | Canonical row `user_id_1 < user_id_2` in one transaction | `Accept_ByReceiver_Succeeds_AndCreatesFriendship` |
| 8 | Friendship not required for messaging | No messaging code touched; approved override (direct messaging) unchanged | Existing 346-test regression suite |
| 9 | sender_id/receiver_id never reordered | Directional fields preserved everywhere; only the friendship pair is canonicalized | `Send_ValidRequest_Succeeds_AndPreservesDirection` |
| 10 | Expression index for unordered pending-pair uniqueness | Relied on (`UX_friend_requests_pending_pair`); races map to `ConcurrencyConflict` | `Send_ConcurrentRequests_OnlyOneSucceeds`, `Send_ConcurrentReverseRequests_OnlyOneSucceeds` |

Additional policy: the receiver's `friend_request_visibility` setting is
honored (`NOBODY` blocks; `FRIENDS` allows only existing friends;
missing row defaults to `EVERYONE`).

## 3. Transaction Atomicity (requirement 6)

`AcceptRequestAsync` opens an explicit `BeginTransactionAsync`: the
status update (`ACCEPTED` + `reviewed_at`) and the friendship INSERT
commit atomically. Proven by
`Accept_RollsBackStatus_WhenFriendshipInsertFails`: a pre-existing
friendship row forces the INSERT to fail and the request status is
verified to remain `PENDING`.

## 4. Files Changed (commit hash per file)

| Commit | File |
|---|---|
| `267e64f` | `src/Chat.Protocol/MessageTypes.cs` |
| `11a96a2` | `src/Chat.Protocol/Contracts.cs` |
| `41d131c` | `src/Chat.Server.Core/Friends/IFriendRepository.cs` (new) |
| `993f7a5` | `src/Chat.Server.Infrastructure/EfFriendRepository.cs` (new) |
| `ec3bc89` | `src/Chat.Server.Core/Profiles/IUserProfileRepository.cs` |
| `1e73e79` | `src/Chat.Server.Infrastructure/EfUserProfileRepository.cs` |
| `8bf1a65` | `src/Chat.Server.Infrastructure/InfrastructureServiceConfig.cs` |
| `2222574` | `src/Chat.Server/Handlers/FriendRequestMessageHandler.cs` (new) |
| `4bb454b` | `src/Chat.Server/Handlers/FriendListIncomingMessageHandler.cs` (new) |
| `ee3fe8a` | `src/Chat.Server/Handlers/FriendRespondMessageHandler.cs` (new) |
| `934fd59` | `src/Chat.Server/ServerServiceConfig.cs` |
| `6a99456` | `src/Chat.Client.Core/IChatTransport.cs` |
| `3360f71` | `src/Chat.Client.Infrastructure/TlsChatConnection.cs` |
| `04f170e` | `src/Chat.Client.Wpf/FriendRequestsWindow.xaml` (new) |
| `e44b829` | `src/Chat.Client.Wpf/FriendRequestsWindow.xaml.cs` (new) |
| `c4916a7` | `src/Chat.Client.Wpf/SearchWindow.xaml` |
| `1a870f8` | `src/Chat.Client.Wpf/SearchWindow.xaml.cs` |
| `cbbcf13` | `src/Chat.Client.Wpf/ChatWindow.xaml` |
| `5b90c8d` | `src/Chat.Client.Wpf/ChatWindow.xaml.cs` |
| `ab27131` | `Tests/IntegrationTests/Chat.Server.Tests/FriendHandlerTests.cs` (new) |
| `5d9afec` | `Tests/IntegrationTests/Chat.Server.Tests/FriendRepositoryIntegrationTests.cs` (new) |
| `ebfbffe` | `Tests/IntegrationTests/Chat.Server.Tests/MessageDispatcherRoutingTests.cs` |
| `310940c` | `Tests/IntegrationTests/Chat.Server.Tests/UserProfileHandlerTests.cs` |
| `a3e6152` | `Tests/UnitTests/Chat.Client.Tests/FakeChatTransport.cs` |
| `00bd933` | `Tests/UnitTests/Chat.Client.Tests/FileTransferLoopbackTests.cs` |

## 5. Build / Test Results

| Suite | Command | Result |
|---|---|---|
| Full solution build | `dotnet build ChatApp.sln -p:EnableWindowsTargeting=true` | **0 errors** (pre-existing warnings only) |
| Chat.Protocol.Tests | `dotnet test` | **49/49 passed** |
| Chat.Client.Tests | `dotnet test` | **56/56 passed** |
| Chat.Server.Tests (with `CHATAPP_TEST_DB` set) | `dotnet test` | **346/346 passed** (was 302; +44 new: 18 handler unit, 5 dispatcher routing, 17 PostgreSQL integration, 4 shared-fake adjustments) |

New-test coverage mapping to the requested test list: valid send ✓,
self-request ✓, duplicate pending ✓, reverse pending ✓, accept by
receiver ✓, reject by receiver ✓, unauthorized accept/reject ✓,
24-hour cooldown ✓, transaction rollback ✓, concurrent requests ✓,
RequestId correlation ✓ (`Send_Response_PreservesEnvelopeRequestId`,
`Friends_Response_PreservesRequestId`), dispatcher routing ✓,
PostgreSQL integration ✓, existing-feature regression ✓ (346 green).

## 6. Remaining Risks

- **Cancel pending request (FRIEND-05)** is P1 and intentionally not
  implemented; a sender currently waits for the receiver's decision.
- The `ConcurrencyConflict` status is surfaced to the user as
  `duplicate_pending` (same user-visible meaning); a distinct retry
  hint could be added later.
- `FriendRequestVisibility` is enforced for sends; a settings UI to
  change it is a separate task (M3-T3 shipped the column only).
- WPF friend flows were implemented but not UI-automation smoke-tested
  in this task (M4-T1 style verification can be run on request).
- No push performed; milestone not frozen.

## 7. Constraints Honored

- Did **not** implement Friend List, Remove Friend, Blocking, or
  Private Messaging (explicitly out of scope for M4-T2).
- Did **not** proceed to M4-T3; did **not** freeze M4.
- One file per commit; explicit staging; no push; `userGUIdev` only.
- No schema changes, no secrets, no build artifacts committed.
