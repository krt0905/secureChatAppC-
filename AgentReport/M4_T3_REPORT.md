# M4-T3 Report — Friend List & Remove Friend

**Task:** Implement P0 Friend List and Remove Friend using the existing friendships database schema.
**Date:** 2026-12-06
**Branch:** `userGUIdev` (base: `6d46f54` "Add M4-T2 final verification report")
**Scope guard:** M4-T4 NOT started; M4 NOT frozen (per task instruction).

---

## 1. Implementation Summary

### Protocol (Chat.Protocol)

- **MessageTypes**: added `FriendsList = "friends.list"`, `FriendsListResult = "friends.list_result"`, `FriendsRemove = "friends.remove"`. `friends.remove` reuses the existing `friends.result` response type; `friends.list` gets its own result type because the row shape (public friend data) differs from pending-request rows.
- **Contracts**: added strongly typed DTOs:
  - `FriendsListRequest()` — empty; the server always returns the CALLER's list.
  - `FriendsListItem(Username, DisplayName, AvatarPath)` — public data only.
  - `FriendsListResult(Success, ErrorCode, Message, IReadOnlyList<FriendsListItem>)`.
  - `FriendsRemoveRequest(Username)` — friend addressed by username; server resolves the id.
  - `FriendRemoveStatus` constants (`ok`, `not_found`, `unauthorized`, `unavailable`).

### Server

- **IFriendRepository** (Chat.Server.Core.Friends): added `FriendSummary(FriendId, Username, DisplayName, AvatarPath)` record, `ListFriendsAsync(userId)` and `RemoveFriendAsync(userId, friendId)`.
- **EfFriendRepository**:
  - `ListFriendsAsync` reads the canonical `friendships` rows where the caller is either `user_id_1` or `user_id_2` (bidirectional visibility), joins `accounts` for username and `user_profiles` for display name (fallback to username) and avatar reference. Each friend appears exactly once — the composite PK admits only one row per unordered pair. Ordered by username.
  - `RemoveFriendAsync` looks up the canonical pair (`Math.Min`/`Math.Max`) and deletes ONLY the friendship row. A non-participant's attempt finds no row and returns `false` (same response as "not friends" — no friendship enumeration). Accounts, messages, attachments and block state are untouched.
- **FriendListMessageHandler** (new, `friends.list`): auth check → resolves caller id from the authenticated identity (never client-supplied) → lists friends → replies `friends.list_result` with public data. Unauthenticated → `unauthorized`; storage failure → `unavailable`.
- **FriendRemoveMessageHandler** (new, `friends.remove`): auth check → payload validation (username 1–100 trimmed) → resolves caller id from identity and friend id from username → self/unknown → `not_found` → repo remove → `ok` or `not_found`. Only the friendship row is deleted (rules 8/9 preserved server-side).
- **ServerServiceConfig**: both handlers registered as singletons AND as `IMessageHandler` (one message type per handler — M3-T3 dispatcher lesson).

### Client

- **IChatTransport**: added `ListFriendsAsync` and `RemoveFriendAsync`.
- **TlsChatConnection**: implements both via `SendProfileRequestAsync` (RequestId correlation, 15 s timeout); `friends.list_result` added to the correlation-map type filter; null-payload fallbacks return `unavailable`.
- **FriendListWindow.xaml / .xaml.cs** (new): dialog "Danh sách bạn bè" with per-row avatar placeholder, username, display name, "Xem hồ sơ" (opens the existing read-only ProfileWindow) and "Xóa kết bạn" (explicit MessageBox confirmation → remove → refresh). Double-click also opens the profile. Clear Vietnamese success/error feedback via `FriendErrorToVietnamese`. Only semantic DynamicResource brushes — Dark/Light theme preserved.
- **ChatWindow.xaml / .xaml.cs**: new sidebar button "Danh sách bạn bè" (`AutomationId=FriendListButton`) opening the window as a modal owned dialog.

### Explicitly NOT implemented (per task)

Blocking, private messaging, group messaging. Direct messaging remains possible without friendship — no block state is created or consulted by this feature.

## 2. Files Changed and Commit Hashes

| Commit | File |
|---|---|
| `746d039` | `src/Chat.Protocol/MessageTypes.cs` |
| `49dcdb1` | `src/Chat.Protocol/Contracts.cs` |
| `2859ac3` | `src/Chat.Server.Core/Friends/IFriendRepository.cs` |
| `af6b2c9` | `src/Chat.Server.Infrastructure/EfFriendRepository.cs` |
| `e145085` | `src/Chat.Server/Handlers/FriendListMessageHandler.cs` (new) |
| `8246691` | `src/Chat.Server/Handlers/FriendRemoveMessageHandler.cs` (new) |
| `940c131` | `src/Chat.Server/ServerServiceConfig.cs` |
| `818e48a` | `src/Chat.Client.Core/IChatTransport.cs` |
| `1e853ab` | `src/Chat.Client.Infrastructure/TlsChatConnection.cs` |
| `23bc907` | `src/Chat.Client.Wpf/FriendListWindow.xaml` (new) |
| `72ae3f4` | `src/Chat.Client.Wpf/FriendListWindow.xaml.cs` (new) |
| `84ce08c` | `src/Chat.Client.Wpf/ChatWindow.xaml` |
| `29f7084` | `src/Chat.Client.Wpf/ChatWindow.xaml.cs` |
| `828281e` | `Tests/IntegrationTests/Chat.Server.Tests/FriendHandlerTests.cs` |
| `7b9df17` | `Tests/IntegrationTests/Chat.Server.Tests/FriendRepositoryIntegrationTests.cs` |
| `6cc0d23` | `Tests/IntegrationTests/Chat.Server.Tests/MessageDispatcherRoutingTests.cs` |
| `70e8965` | `Tests/UnitTests/Chat.Client.Tests/FakeChatTransport.cs` |

Each commit contains exactly one changed file (verified with `git diff --cached --stat` before every commit). No push performed.

## 3. Testing

### New tests

- **FriendHandlerTests** (+11 unit tests, in-memory fakes): list unauthenticated rejected; list returns friends with public data ordered by username and owner id resolved from identity; empty list succeeds; list RequestId preserved; remove unauthenticated rejected; remove resolves caller from identity; unknown username → not_found; self → not_found; no friendship → not_found; empty username → invalid_username; remove RequestId preserved.
- **FriendRepositoryIntegrationTests** (+9 PostgreSQL tests, `CHATAPP_TEST_DB` gated): bidirectional visibility (both participants see the same single row); no duplicates with multiple friends; public profile data included (display name + avatar); empty list; remove by participant deletes row while accounts AND message history remain intact; remove by the other (canonical user_id_2) participant also succeeds; non-participant rejected and friendship preserved; not-friends rejected; self rejected; removal allows a new friend request afterwards (no cooldown for removals). Cleanup extended FK-safely (friend_requests → friendships → user_profiles → messages → accounts).
- **MessageDispatcherRoutingTests** (+4 routing tests): `friends.list` and `friends.remove` route to their handlers and reply; unauthenticated list/remove rejected by the dispatcher path.
- **FakeChatTransport**: simulated `Friends` store, `ListFriendsAsync`/`RemoveFriendAsync` with failure switches (used by the 56 client tests).

### Build and test results

| Suite | Command | Result |
|---|---|---|
| Full solution | `dotnet build ChatApp.sln -p:EnableWindowsTargeting=true` | **0 errors** (61 pre-existing warnings) |
| Chat.Protocol.Tests | `dotnet test Tests\UnitTests\Chat.Protocol.Tests --no-build` | **49/49 passed** |
| Chat.Client.Tests | `dotnet test Tests\UnitTests\Chat.Client.Tests --no-build` | **56/56 passed** |
| Chat.Server.Tests (unit + PostgreSQL integration, `CHATAPP_TEST_DB` set) | `dotnet test Tests\IntegrationTests\Chat.Server.Tests --no-build` | **371/371 passed** |
| **Total** | | **476/476 passed, 0 failed, 0 skipped** |

### Issues found and fixed during development

1. **CS0136** in `RemoveFriend_ByParticipant_DeletesRow_KeepsAccountsAndMessages`: a local named `message` collided with the enclosing scope; renamed to `surviving`.
2. **Integration cleanup failure (DisposeAsync)**: the new tests seed `user_profiles` and `messages` rows referencing the synthetic accounts, so the pre-existing FK-safe cleanup failed on account deletion. Fixed by extending cleanup order: friend_requests → friendships → user_profiles → messages → accounts. Re-run: 371/371 green.

## 4. Business Rule Coverage

| Rule | Where enforced | Verified by |
|---|---|---|
| 1. Only authenticated users view their own list | Handler auth check; owner id from identity | ListFriends_Unauthenticated_IsRejected, dispatcher tests |
| 2. Friendship bidirectional | Canonical row visible to both sides | ListFriends_Bidirectional_VisibleToBothParticipants |
| 3. Each friend exactly once | Composite PK; single row per pair | ListFriends_NoDuplicates_WithMultipleFriends |
| 4. Public profile info (username, display name, avatar) | Repository join with user_profiles | ListFriends_IncludesPublicProfileData |
| 5. Open friend's public Profile | FriendListWindow → existing ProfileWindow | WPF (Xem hồ sơ button + double-click) |
| 6. Either participant may remove | Canonical-pair lookup matches both sides | RemoveFriend_ByParticipant…, RemoveFriend_ByOtherParticipant… |
| 7. Only a participant may remove | Non-participant finds no canonical row | RemoveFriend_NonParticipant_IsRejected |
| 8. Removal deletes nothing else | Only the friendship row is deleted | RemoveFriend_ByParticipant_DeletesRow_KeepsAccountsAndMessages |
| 9. Messaging without friendship unchanged | No block state touched; M4-T2 rule preserved | RemoveFriend_AllowsNewRequestAfterwards + existing messaging suites |

## 5. Remaining Risks

1. **WPF end-to-end smoke with two real clients was not part of this task** (it was the M4-T2 verification pattern); the Friend List window is covered by build + unit/integration suites. A dedicated WPF verification pass can be requested before freezing M4.
2. **Avatar reference is returned but avatars are optional** — `AvatarPath` may be null; the WPF row shows a letter placeholder (same as search results).
3. **No pagination** on the friend list (P0 scope; friend counts are small). A limit can be added with a later approved decision.
4. **`friends.remove` reuses `friends.result`** — intentional (same response shape); the client correlation map already accepted `friends.result`.
5. Pre-existing build warnings (61) are unchanged from before this task; none were introduced by M4-T3.

## 6. Scope Confirmation

- M4-T4 **not** started.
- M4 **not** frozen (no milestone branch, no `MILESTONE_HISTORY.md` update).
- Work done on `userGUIdev` only; no push.
