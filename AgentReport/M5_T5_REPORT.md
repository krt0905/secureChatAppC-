# M5-T5 — Group History & Access Control — Report

**Milestone:** M5 · **Task:** T5 · **Branch:** `userGUIdev` · **Date:** 2026-02-14
**Status:** COMPLETED — build green, all suites green (one pre-existing flaky test documented below).

---

## 1. Requirement IDs and scope

Implemented: authorized Group History Retrieval (`groups.history_get` / `groups.history_result`).

- Only authenticated callers; only ACTIVE members of an existing, non-soft-deleted GROUP.
- History boundary per decision **M5-T3-D02**: `share_all_history = true` → `history_access_from = group.created_at`; `false` → latest membership `joined_at`. Rejoin creates a new interval; no permission combining.
- Boundary enforced **on the Server** (DB query), never in WPF.
- Keyset pagination mirroring private history; PRIVATE conversations and Global Chat untouched.
- Explicitly out of scope (not implemented): Group Leave, Remove Member, Soft Delete, Role Management, Attachments, Reactions, Read Receipts, any P1 items. M5-T6 not started; M5 not frozen.

## 2. Authorization design

`GroupHistoryHandler` (one class per message type, `MessageHandlerBase` subclass, registered in both DI lists in `ServerServiceConfig.cs`):

1. **Auth check** — unauthenticated → `unauthorized` (generic, no enumeration).
2. **Payload validation** — `TryGetPayload<GroupHistoryRequest>`; `ConversationId` required and must be > 0 → `invalid_request`.
3. **Caller resolution** — `FindByUsernameAsync(caller)`.
4. **Group lookup** — `FindGroupByIdAsync` returns null for missing, PRIVATE, or soft-deleted conversations → `group_not_found` (single generic code, no enumeration of which case failed).
5. **Membership + boundary** — `GetActiveMemberHistoryAccessFromAsync(conversationId, accountId)`:
   - returns `null` boundary **and** no active membership → rejected via `HasActiveMembershipAsync` cross-check → `not_member` (covers non-members AND former members identically);
   - returns `null` boundary **with** active membership (creator) → full history (boundary `null` passed to the query = no lower bound);
   - returns a timestamp → inclusive lower bound `message.created_at >= history_access_from`.
6. **Query** — `GetGroupHistoryAsync` applies the boundary **inside the DB query**, so messages below the boundary never leave PostgreSQL.
7. All repository calls wrapped in `catch (Exception ex) when (ex is InvalidOperationException or DbException)` → `unavailable`.

No permission combining: a single active-membership row decides everything; former intervals are ignored.

## 3. History boundary semantics

- Inclusive rule: `created_at >= history_access_from` — a message posted at the exact join instant is visible.
- Creator membership has `HistoryAccessFrom = NULL` in the DB (full access); the handler distinguishes "null boundary = full access" from "no membership" via the active-role cross-check.
- Approval path (`ReviewInvitationAsync`) already sets `shareAllHistory ? group.CreatedAt : now` (M5-T3 code, unchanged).

### Timestamp precision investigation (task item 5)

- PostgreSQL `timestamptz` has **microsecond** precision; .NET `DateTimeOffset` has 100-ns ticks. Npgsql **truncates the last digit** on write, so a round-tripped boundary value can differ from the in-memory value by a few ticks.
- Consequence: a test that pins a message exactly at an in-memory boundary timestamp can observe the stored value a few ticks *earlier* than the boundary, flipping an inclusive comparison.
- Verification performed: before/at/after-join behavior verified against real PostgreSQL (`ExactTimestampBoundary_Inclusive_MessageAtBoundaryIncluded` — message at boundary included, one microsecond before excluded).
- Resolution: **no schema change needed**. Enforcement is reliable at microsecond granularity; tests align boundaries with `TruncateToMicroseconds(value) => new(value.Ticks - value.Ticks % 10, value.Offset)`. The production comparison itself is exact and leak-free at stored precision. (Alternative — message-id-based boundaries — would be stricter but requires a schema/protocol change and was **not** introduced without approval, per task constraints.)

## 4. Pagination implementation

Mirrors the private-history keyset convention exactly:

- `limit` clamped `Math.Clamp(limit, 1, 50)`, default 50 when omitted.
- Keyset predicate `id < beforeMessageId` (optional); deterministic `OrderByDescending(Id).Take(limit + 1).OrderBy(Id)` — pages are oldest→newest within a page.
- `hasMore = rows.Count > fetchLimit`; the probe row is dropped (`RemoveAt(0)`), so `nextCursor` = oldest delivered id and `hasMore` is exact (including the exactly-full-final-page case).
- Response: `conversationId`, `messages` (`GroupMessageItem`: messageId, senderAccountId, senderUsername, text, createdAtUtc), `hasMore`; request: `conversationId`, `beforeMessageId?`, `limit?`.

## 5. Files changed (18) and commit per file

| # | File | Commit |
|---|------|--------|
| 1 | `src/Chat.Protocol/MessageTypes.cs` | `7d462ad` |
| 2 | `src/Chat.Protocol/Contracts.cs` | `8b5bd4c` |
| 3 | `src/Chat.Server.Core/IGroupRepository.cs` | `a979fcf` |
| 4 | `src/Chat.Server.Core/IMessageRepository.cs` | `9bda78d` |
| 5 | `src/Chat.Server.Infrastructure/EfGroupRepository.cs` | `640c9a0` |
| 6 | `src/Chat.Server.Infrastructure/EfMessageRepository.cs` | `bf6828b` |
| 7 | `src/Chat.Server/Handlers/GroupHistoryHandler.cs` (new) | `d67472c` |
| 8 | `src/Chat.Server/ServerServiceConfig.cs` | `98816ff` |
| 9 | `src/Chat.Client.Core/IChatTransport.cs` | `5236e05` |
| 10 | `src/Chat.Client.Infrastructure/TlsChatConnection.cs` | `c724999` |
| 11 | `src/Chat.Client.Wpf/GroupChatWindow.xaml` | `c20a227` |
| 12 | `src/Chat.Client.Wpf/GroupChatWindow.xaml.cs` | `dda2cf2` |
| 13 | `Tests/IntegrationTests/Chat.Server.Tests/GroupsCreateHandlerTests.cs` | `5dd7750` |
| 14 | `Tests/IntegrationTests/Chat.Server.Tests/GroupMessageHandlerTests.cs` | `22e8e68` |
| 15 | `Tests/IntegrationTests/Chat.Server.Tests/Fakes.cs` | `b7eb69a` |
| 16 | `Tests/UnitTests/Chat.Client.Tests/FakeChatTransport.cs` | `d19c100` |
| 17 | `Tests/IntegrationTests/Chat.Server.Tests/GroupHistoryHandlerTests.cs` (new) | `d105fd5` |
| 18 | `Tests/IntegrationTests/Chat.Server.Tests/GroupHistoryIntegrationTests.cs` (new) | `3bb24c3` |
| 19 | `AgentReport/M5_T5_REPORT.md` (this report) | *(committed separately after this file)* |

Every commit stages exactly one file (explicit `git add <path>`, verified `git diff --cached --stat` before each commit). No push performed.

## 6. Implementation summary

- **Protocol**: `GroupsHistoryGet`/`GroupsHistoryResult` message types; `GroupHistoryRequest`, `GroupMessageItem`, `GroupHistoryResult`, `GroupHistoryStatus` contracts.
- **Server**: `GroupHistoryHandler` (authorization flow above); `IGroupRepository.GetActiveMemberHistoryAccessFromAsync`; `IMessageRepository.GetGroupHistoryAsync` + `GroupHistoryPage` record (reuses `PrivateMessageRow`); EF implementations with boundary filter in the SQL query.
- **Client**: `IChatTransport.GetGroupHistoryAsync`; `TlsChatConnection` typed request via the `SendProfileRequestAsync` pattern (15 s timeout, RequestId correlation) with `GroupsHistoryResult` added to the receive whitelist (push events untouched).
- **WPF** (`GroupChatWindow`, extended, not rewritten): history loads on window open; "Tải tin nhắn cũ hơn" button (AutomationId `GroupHistoryButton`) loads older pages via keyset cursor and inserts them at the top; timestamps `dd/MM HH:mm` in each line; empty-history and exhausted-history states ("Đã tải hết lịch sử"); errors cleared on new actions; Vietnamese error mapping (`not_member` → "Chỉ thành viên đang hoạt động của nhóm mới có thể xem hoặc gửi tin nhắn."); button disabled on disconnect; existing theme/styling preserved.

## 7. Tests

New tests (31):

- `GroupHistoryHandlerTests` (16, fake repositories + dispatcher): unauthenticated, missing/non-positive conversationId, unknown conversation, non-member, former member, admin full access (null boundary), member join boundary passed to repository, repository boundary filtering, default limit 50, beforeMessageId passthrough, hasMore probe, empty history, repository throw → unavailable, RequestId correlation, dispatcher routing.
- `GroupHistoryIntegrationTests` (15, real PostgreSQL `securechat_test`): creator full history, join boundary excludes pre-join messages, exact-timestamp inclusive boundary, share_all_history=true → group.created_at boundary, rejoin uses latest interval only (no combining), former member rejected, soft-deleted group, PRIVATE conversation, cross-group isolation, pagination (empty / partial / exactly-full final page / multi-page walk with no missing or duplicate ids), private-history regression, global-chat regression.

Existing fakes extended for the two new interface members (`FakeMessageRepository`, `FakeGroupMessagingGroupRepository`, `GroupsCreateHandlerTests.FakeGroupRepository`, `FakeChatTransport`).

### Build / test evidence (exact commands and counts)

```
dotnet build ChatApp.sln -p:EnableWindowsTargeting=true --nologo -v q
  → 0 Error(s)

dotnet test Tests/UnitTests/Chat.Protocol.Tests/Chat.Protocol.Test.csproj --no-build --nologo
  → Passed! - Failed: 0, Passed: 49,  Skipped: 0, Total: 49

dotnet test Tests/UnitTests/Chat.Client.Tests/Chat.Client.Tests.csproj --no-build --nologo
  → Passed! - Failed: 0, Passed: 63,  Skipped: 0, Total: 63

$env:CHATAPP_TEST_DB='Host=localhost;Port=5432;Database=securechat_test;Username=postgres;Password=***'
dotnet test Tests/IntegrationTests/Chat.Server.Tests/Chat.Server.Tests.csproj --no-build --nologo
  → Passed! - Failed: 0, Passed: 698, Skipped: 0, Total: 698
```

**Total: 810 tests (49 + 63 + 698), 0 failures** in the final run. Baseline before M5-T5 was 779; +31 new tests. Only `securechat_test` was used; `securechat_dev` untouched.

## 8. Remaining risks

1. **Pre-existing flaky test (NOT introduced by M5-T5)**: `GroupApprovalIntegrationTests.Review_VsInvite_Concurrent_AtMostOneActiveInvitation` fails intermittently (~1 in 5–8 runs, also in isolation) with "Unexpected invite status Created". Root cause (M5-T3 race, both test and code predate this task): `InviteUserAsync` is deliberately lock-free — its BR-07 pre-check (target active?) runs before a concurrent `ReviewInvitationAsync` commits the approval; the invite INSERT then lands after the commit, when the original invitation is already APPROVED (terminal, outside the partial unique index `UX_group_join_requests_active`), so no unique violation fires and the invite returns `Created`. Invariant "never both a membership AND a second active invitation" still holds (the new invitation is terminal, not active); only the returned status is racy. Reproduced 1 FAIL in 6 isolated runs during this task. **Proposed smallest fix (not implemented — out of M5-T5 scope, needs approval):** inside `InviteUserAsync`'s transaction, re-check target-active membership after the INSERT, or take the conversations `FOR UPDATE` lock per the M5-T3 locking convention.
2. **In-flight push race** from M5-T4 remains documented and unchanged.
3. **Timestamp-only boundary**: per approved design the boundary is `created_at >= history_access_from`. Reliable at microsecond precision (verified), but a message-id-based boundary would be stricter against same-microsecond writes; requires schema/protocol approval and was not introduced.
4. Unrelated pre-existing working-tree modifications left unstaged and uncommitted: `AgentReport/M4_T5_FINAL_VERIFICATION_REPORT.md`, `AgentReport/M4_T6_REPORT.md`. Untracked scratch (logs, `*.sql`, `server-storage/`, `M5T3FinalVerification/`, screenshots, etc.) was never staged.
