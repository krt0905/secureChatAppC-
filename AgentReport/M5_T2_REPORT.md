# M5-T2 Report — Group Invitations (P0 GROUP-01)

**Milestone:** M5 · **Task:** T2 · **Branch:** `userGUIdev` · **Date:** 2026-12-08
**Scope:** P0 Group Invitation workflows only. No admin approval, no membership creation, no M5-T3 work.

---

## 1. Requirement IDs and Scope

Implemented from the M5-T2 task specification (§2 objective, §3–§14 business rules BR-01…BR-18, §15 unit tests, §16 integration tests):

| Requirement | Status |
|---|---|
| Invite user into existing GROUP (ADMIN **and** MEMBER) | ✅ |
| List incoming invitations (inbox) | ✅ |
| Accept invitation → `WAITING_APPROVAL` | ✅ |
| Decline invitation → `DECLINED` (history preserved) | ✅ |
| Authorization + state-machine enforcement (server-side) | ✅ |
| Duplicate active-invitation prevention (DB unique index) | ✅ |
| No membership creation on accept (M5-T3 boundary) | ✅ |

**Explicitly out of scope (not implemented):** admin approval of `WAITING_APPROVAL`, membership creation, cancel workflow, group messaging/history/management UI, E2EE, MLS, mobile/web.

## 2. Existing-Code Touchpoints

- `group_join_requests` table + constraints (M2-T4 migration `20261204072045_AddGroupJoinRequests`) — **reused, no migration**.
- `EfGroupRepository` (M5-T1) — extended with `IGroupInvitationRepository`.
- `IAccountRepository.FindByUsernameAsync` — target/inviter resolution.
- `MessageDispatcher` + `IMessageHandler` registry (M3-T3) — 3 new handlers.
- `TlsChatConnection.SendProfileRequestAsync` correlation pattern — 3 new client methods.
- WPF `FriendRequestsWindow` styling pattern — new `GroupInvitationsWindow`.

## 3. Architecture Changes

- **New Core contract:** `src/Chat.Server.Core/Groups/IGroupInvitationRepository.cs` — `GroupInviteStatus` / `GroupInvitationRespondStatus` enums, `GroupInvitationSummary` record, 3 async methods.
- **Persistence:** `EfGroupRepository` now implements both `IGroupRepository` and `IGroupInvitationRepository` (same aggregate: conversations/members/join requests).
- **Handlers:** `GroupInviteHandler`, `GroupListInvitationsHandler`, `GroupRespondInvitationHandler` — one message type each, registered in **both** DI lists in `ServerServiceConfig` (concrete + `IMessageHandler`).
- **Client:** 3 new `IChatTransport` methods; `TlsChatConnection` implements them via the 15 s request/response correlation map; `GroupsInvitationResult` whitelisted in the read loop.
- **WPF:** new `GroupInvitationsWindow` (inbox with Accept/Decline), invite flow embedded in `GroupCreationWindow` (post-creation, client knows `CreatedConversationId`), sidebar button in `ChatWindow`.

## 4. State Machine (M5-T2 scope)

```
                 accept (target only)
  INVITED ─────────────────────────────► WAITING_APPROVAL   [terminal for M5-T2]
     │
     └──────── decline (target only) ──► DECLINED             [terminal, preserved]
```

- Only `INVITED` rows can be answered; `DECLINED` / `APPROVED` / `REJECTED` / `CANCELLED` / `WAITING_APPROVAL` are never re-answerable (`invalid_state`).
- `CANCELLED` remains an existing terminal status — untouched, no new cancel workflow.
- Terminal rows are preserved as history (never deleted).

## 5. Business-Rule Enforcement (BR-01…BR-18)

| Rule | Enforcement point |
|---|---|
| BR-01 authentication before mutations | All 3 handlers: unauthenticated → `unauthorized` |
| BR-02 only ACTIVE members invite (left_at IS NULL) | `InviteUserAsync`: membership check `LeftAt == null` → `NotMember` |
| BR-03 ADMIN and MEMBER may invite | No role filter — any active member passes |
| BR-04 only active GROUP conversations | `IsActiveGroupAsync`: `Type == "GROUP" && DeletedAt == null` → else `GroupNotFound` (PRIVATE/nonexistent/soft-deleted indistinguishable) |
| BR-05 no self-invitation (resolved ids, not strings) | Handler resolves inviter + target via `FindByUsernameAsync`, compares `Id`s → `self_invite` (case-variant usernames rejected) |
| BR-06 target account must exist | Handler: `target_not_found`; repository re-checks → `TargetNotFound` |
| BR-07 already-ACTIVE member not invitable | Repository: active membership check → `AlreadyMember` (past membership with `left_at != NULL` does not block) |
| BR-08 one active invitation per (conversation, target) | Repository pre-check + **`UX_group_join_requests_active`** partial unique index as final boundary (23505 → `DuplicateInvitation`) |
| BR-09 direction preserved (`requested_by`=inviter, `target_user_id`=target) | Insert uses resolved ids; verified by integration test |
| BR-10 only target may Accept | Conditional UPDATE guarded on `TargetUserId == targetId` → else `NotFound` (no enumeration) |
| BR-11 Accept: INVITED→WAITING_APPROVAL, `responded_at` = server time, reviewer fields NULL | `RespondToInvitationAsync(accept: true)`; verified by integration test |
| BR-12 only target may Decline | Same conditional UPDATE path |
| BR-13 terminal rows preserved | No delete path exists in the repository |
| BR-14 invalid transitions rejected | Guard `Status == 'INVITED'` in the UPDATE → `InvalidState` |
| BR-15 Accept creates NO membership | No membership write anywhere in the invitation code path; verified structurally + by integration test |
| BR-16 admin approval NOT in M5-T2 | No handler touches `WAITING_APPROVAL` rows |
| BR-17 max 50 active members | Not enforced here (pending invitations not counted; membership cap belongs to M5-T3 join flow) |
| BR-18 server-side authorization | All checks in handlers/repository; client sends only username/ids |

## 6. Authorization Design

- Caller identity comes from the authenticated session (`TryGetAuthenticated`), never from the payload.
- Target is resolved from a client-supplied **username** through `AccountNormalizer` normalization (`FindByUsernameAsync`) — client-supplied ids are never trusted.
- Non-authorized actors receive `invitation_not_found` (respond) or `not_member` / `unauthorized` (invite/list) — no existence disclosure beyond what the operation requires.

## 7. Concurrency Handling

- **Respond:** a single conditional `ExecuteUpdateAsync` guarded on `Id == invitationId && TargetUserId == targetId && Status == 'INVITED'`. Two contradictory responses (accept vs decline) race at the row level; exactly one wins (affected > 0), the loser re-reads and maps to `InvalidState`. Verified by `Respond_ConcurrentAcceptAndDecline_ExactlyOneWins`.
- **Invite:** the partial unique index `UX_group_join_requests_active (conversation_id, target_user_id) WHERE status IN ('INVITED','WAITING_APPROVAL')` is the final consistency boundary; a losing concurrent insert raises 23505, mapped to `DuplicateInvitation`. Verified by `Invite_ConcurrentInvitations_ExactlyOneActiveRow`.
- **Group-still-active check on respond:** after the UPDATE commits, the row is re-read and the group is re-verified as an active GROUP; if not, the response is rolled back (status restored to `INVITED`, `responded_at` cleared) and `GroupNotFound` is returned (fail-closed).

## 8. DB Transaction Behavior

- No new migration; all writes go through the existing `group_join_requests` table and its constraints (`CK_..._status`, `CK_..._no_self`, `CK_..._review`, `UX_..._active`).
- Single-statement writes (insert / conditional update) are atomic by themselves; the rollback-on-inactive-group path is two sequential updates in one logical operation (best-effort restore, fail-closed result regardless).
- `Migration history unchanged` — verified: no new migration files added.

## 9. Protocol Changes

- New message types: `groups.invite`, `groups.list_invitations`, `groups.respond_invitation`, `groups.invitation_result` (all in `MessageTypes.cs`, documented).
- New contracts in `Contracts.cs`: `GroupInviteRequest`, `GroupListInvitationsRequest`, `GroupRespondInvitationRequest`, `GroupInvitationItem`, `GroupsInvitationResult`, `GroupInvitationStatus` (error-code constants).
- Additive only — no existing message type, field, or envelope semantics changed. Unknown types still get an error envelope from the dispatcher (never silent drop).

## 10. WPF Implementation

- `GroupInvitationsWindow`: inbox dialog listing incoming invitations (group name, inviter, timestamp) with Đồng ý / Từ chối buttons; theme-aware styles; AutomationIds: `GroupInvitationsStatus`, `GroupInvitationsList`, `AcceptGroupInvitationButton`, `DeclineGroupInvitationButton`, `CloseGroupInvitationsButton`.
- `GroupCreationWindow`: after successful creation, an invite panel appears (`InviteToGroupButton`, `InviteUsernameBox`) — the client knows `CreatedConversationId` at that point.
- `ChatWindow`: sidebar button `GroupInvitationsButton` opens the inbox.
- Error codes mapped to Vietnamese messages client-side; server messages remain canonical.

## 11. Files Changed (20 files, one commit each)

| Commit | File |
|---|---|
| `c798b50` | `src/Chat.Protocol/MessageTypes.cs` |
| `d3c587c` | `src/Chat.Protocol/Contracts.cs` |
| `3f83492` | `src/Chat.Server.Core/Groups/IGroupInvitationRepository.cs` |
| `5f53c01` | `src/Chat.Server.Infrastructure/EfGroupRepository.cs` |
| `36741bd` | `src/Chat.Server.Infrastructure/InfrastructureServiceConfig.cs` |
| `8bc9abb` | `src/Chat.Server/Handlers/GroupInviteHandler.cs` |
| `192f9c6` | `src/Chat.Server/Handlers/GroupListInvitationsHandler.cs` |
| `d8937c5` | `src/Chat.Server/Handlers/GroupRespondInvitationHandler.cs` |
| `5e4bc12` | `src/Chat.Server/ServerServiceConfig.cs` |
| `0d4eb51` | `src/Chat.Client.Core/IChatTransport.cs` |
| `b8e108b` | `src/Chat.Client.Infrastructure/TlsChatConnection.cs` |
| `cc0cb33` | `Tests/UnitTests/Chat.Client.Tests/FakeChatTransport.cs` |
| `0f88c32` | `src/Chat.Client.Wpf/GroupInvitationsWindow.xaml` |
| `50d3c1e` | `src/Chat.Client.Wpf/GroupInvitationsWindow.xaml.cs` |
| `aed0671` | `src/Chat.Client.Wpf/GroupCreationWindow.xaml` |
| `fe62d77` | `src/Chat.Client.Wpf/GroupCreationWindow.xaml.cs` |
| `7d8df1c` | `src/Chat.Client.Wpf/ChatWindow.xaml` |
| `021bd34` | `src/Chat.Client.Wpf/ChatWindow.xaml.cs` |
| `a9ac8a1` | `Tests/IntegrationTests/Chat.Server.Tests/GroupInvitationHandlerTests.cs` |
| `cc8d2bb` | `Tests/IntegrationTests/Chat.Server.Tests/GroupInvitationIntegrationTests.cs` |

Each commit was verified with `git diff --cached --stat` to contain exactly one file. No secrets, certificates, `bin/`, `obj/`, or scratch files committed. Pre-existing user modifications (`AgentReport/M4_T5_FINAL_VERIFICATION_REPORT.md`, `AgentReport/M4_T6_REPORT.md`) were left **unstaged** and untouched.

## 12. Build Results

Command (port 5000 verified free first):

```
dotnet build ChatApp.sln -p:EnableWindowsTargeting=true --nologo -v q
```

**Result: Build succeeded. 0 errors.** Warnings are pre-existing only (NU1900 nuget vulnerability feed unreachable offline, CS8602, xUnit1031, EF1002).

## 13. Unit Test Results (no PostgreSQL required)

| Suite | Command | Result |
|---|---|---|
| Protocol | `dotnet test Tests/UnitTests/Chat.Protocol.Tests/Chat.Protocol.Test.csproj --no-build --nologo` | **49/49 passed** |
| Client | `dotnet test Tests/UnitTests/Chat.Client.Tests/Chat.Client.Tests.csproj --no-build --nologo` | **63/63 passed** |
| Server handler tests (new, M5-T2) | `dotnet test Tests/IntegrationTests/Chat.Server.Tests/Chat.Server.Tests.csproj --no-build --nologo --filter "FullyQualifiedName~GroupInvitation"` | **53/53 passed** (26 handler unit tests + 27 integration tests, all against PostgreSQL) |

New M5-T2 unit coverage: unauthenticated rejection ×3, ADMIN/MEMBER invite id forwarding, non-member, former member, self-invite (case-variant), unknown target, PRIVATE, soft-deleted, existing member, duplicate, repository failure, missing payload, RequestId correlation ×2, dispatcher routing ×3 + unknown-type error envelope, empty list, inbox isolation mapping, unknown caller, accept/decline transitions, wrong target, invalid transition, no-membership contract, repository failure.

## 14. PostgreSQL Integration Results (securechat_test only)

Command:

```
$env:CHATAPP_TEST_DB='Host=localhost;Port=5432;Database=securechat_test;Username=postgres;Password=***'
dotnet test Tests/IntegrationTests/Chat.Server.Tests/Chat.Server.Tests.csproj --no-build --nologo
```

**Result: 578/578 passed, 0 failed, 0 skipped** (525 pre-existing + 53 new M5-T2). Full-solution total: **49 + 63 + 578 = 690/690 passed.**

Key integration scenarios verified against real PostgreSQL: ADMIN and MEMBER invitations persist with correct direction; non-member/former-member/self/active-member/duplicate rejection; concurrent invitations → exactly one active row (unique index); inbox filtered by `target_user_id`, terminal rows excluded; accept → `WAITING_APPROVAL` with `responded_at` set and `reviewed_by`/`reviewed_at` NULL and **no** `conversation_members` row; decline → `DECLINED` row preserved; wrong target → `NotFound` with row untouched; repeated response → `InvalidState`; concurrent accept-vs-decline → exactly one wins; PRIVATE and soft-deleted rejection; PRIVATE-messaging and group-creation regression; FK-safe cleanup leaves no orphan rows.

One test was fixed during development (`ListIncoming_FiltersByTarget` asserted the inviter username, not the account id) — final run is green.

## 15. Remaining Risks

1. **Admin approval (M5-T3)** — `WAITING_APPROVAL` rows accumulate until M5-T3 implements the approval flow; by design for this task.
2. **50-member cap** — not enforced at invitation time (pending invitations are not members); must be enforced when membership is created in M5-T3.
3. **Rollback path on group deletion race** — the restore-after-inactive-group path is best-effort; if the restore itself fails the row stays answered, but the API result remains fail-closed (`GroupNotFound`).
4. **WPF invite entry point** — inviting is only offered right after group creation (client has no "list my groups" transport method yet); a group-browser invite flow would need a new client method in a later task.
5. **No automated WPF UI tests** — window logic is covered indirectly by transport-level client tests only, consistent with prior milestones.

## 16. Scope Confirmation

- ✅ Implemented M5-T2 only; **did not** start M5-T3, did not freeze M5, did not create `milestone5`, did not modify frozen milestone branches (`milestone0`–`milestone4`).
- ✅ No schema migration; existing `group_join_requests` constraints reused.
- ✅ No changes to private conversations, existing memberships, message history, friendships, or blocked users.
- ✅ No secrets committed; TLS validation untouched; authorization never bypassed.
- ✅ All reported test results are actual executed runs (commands and counts above); no skipped test counted as passed.
