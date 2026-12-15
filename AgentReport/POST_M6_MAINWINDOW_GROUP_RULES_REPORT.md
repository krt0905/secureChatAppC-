# POST-M6 MAINWINDOW GROUP RULES REPORT (ROUND 3)

**Branch:** `debug` · **Initial HEAD:** `f500f95` · **Final HEAD:** `cf86b37`
**Date:** 2026-12-16
**Scope:** Round 3 GROUP rule correction — no minimum-member constraint; PRIVATE/GROUP isolation verification with targeted tests G01–G14.

---

## 1. Existing group creation workflow

The existing workflow was **preserved unchanged** — no production code was modified in this round.

- `GroupsCreateHandler` (`src/Chat.Server/Handlers/`) accepts `groups.create` from an authenticated user and calls `IGroupRepository.CreateGroupAsync(creatorAccountId, name)`.
- `EfGroupRepository.CreateGroupAsync` (`src/Chat.Server.Infrastructure/EfGroupRepository.cs:71-137`) inserts the GROUP conversation row **and** the creator's active ADMIN membership row in ONE transaction. A failed creation leaves no orphan conversation or membership.
- The creator is the only member at creation (M5-T1 rule 10) and holds the `ADMIN` role (`left_at = NULL`, `history_access_from = NULL` → full history).
- Invitation workflow (`groups.invite` → `INVITED` → admin approval `WAITING_APPROVAL` → `APPROVED`) and join requests are untouched; all `PENDING`-family states belong to the invitation workflow, **not** to any member-count-driven conversation state.
- Role-based authorization (`GetActiveMemberRoleAsync`), last-admin protection (`GroupRules.MinActiveAdmins = 1`), upper caps (`MaxMembers = 50`, `MaxActiveAdmins = 3`) are all unchanged.

## 2. GROUP identity and membership semantics

- A GROUP conversation is a distinct row in `conversations` with `type = 'GROUP'` and `NULL` canonical pair columns (`CK_conversations_canonical_pair`). A PRIVATE conversation is a separate row with `type = 'PRIVATE'` and the canonical `(user_low_id, user_high_id)` pair. **The two are never the same entity and never convert into each other.**
- Membership lives in `conversation_members` (`role ∈ {ADMIN, MEMBER}`, `joined_at`, `left_at`, `history_access_from`). "ACTIVE member" means `left_at IS NULL`; `UX_conversation_members_active` guarantees at most one ACTIVE membership per (conversation, user).
- **No minimum-member constraint exists anywhere.** A full audit of `src/` (grep for minimum/MinMembers/memberCount/activation/convert/PENDING/threshold patterns) found only:
  - `MinActiveAdmins = 1` — last-ACTIVE-ADMIN protection (O1/O2), not a usability constraint;
  - `MaxMembers = 50`, `MaxActiveAdmins = 3` — upper caps;
  - unrelated thresholds (file-orphan age, login rate limit, log level).
- Consequently: a group with **one** ACTIVE member (creator-only) is valid and usable, a group with **two** ACTIVE members is valid and usable, and reducing membership from 3 to 2 (or to 1) never disables the group, never converts it, and never puts it into a PENDING state. `GroupSendMessageHandler` gates only on authentication, live GROUP type, and ACTIVE membership — never on member count.
- When a group loses members: the group row, its history, and its identity are preserved; remaining ACTIVE members keep sending; former members (`left_at != NULL`) lose sends, pushes, history access, and attachment authorization, and a rejoin starts a NEW membership interval whose `history_access_from` never combines with previous intervals (M5-T3-D02).

## 3. PRIVATE/GROUP message isolation

Verified airtight at every layer; **no code changes were required**:

1. **Canonical ConversationId per message** — every message row carries `conversation_id` (FK + index `(conversation_id, id)`); `MessageEntity.ConversationId` is set on every insert path (`SavePrivateTextAsync`, `SaveGroupMessageAsync`, `SaveAttachmentMessageAsync`). Global-chat legacy rows (`conversation_id IS NULL`) are a separate, deprecated path.
2. **ConversationType preserved and enforced** — both S4 send paths take a `FOR SHARE` lock on the conversation row **with the type in the WHERE clause** (`type = 'PRIVATE'` in `SavePrivateTextAsync`, `type = 'GROUP'` in `SaveGroupMessageAsync`, both `deleted_at IS NULL`). A PRIVATE id passed to the group path returns `GroupNotFound`; a GROUP id passed to the private path returns `ConversationNotFound` (proven by tests G06b/G07b).
3. **History queries are strictly conversation-scoped** — `GetPrivateHistoryAsync` and `GetGroupHistoryAsync` both filter `WHERE conversation_id = @id AND deleted_at IS NULL` (group adds the `history_access_from` boundary in SQL). Since PRIVATE and GROUP messages live under different conversation ids, cross-contamination is impossible; the handlers additionally pre-check type (`FindPrivateByIdAsync` returns null for GROUP; `FindGroupByIdAsync` returns null for PRIVATE).
4. **No participant-count-based typing** — `ConversationType` comes exclusively from the `conversations.type` column; no code path derives type from member count.
5. **No conversion at 2 members, no history merging** — no such logic exists (see §2); the same user pair's PRIVATE and GROUP conversations are independent rows with independent message sets (proven by G06/G07).
6. **Message IDs and ordering preserved** — keyset pagination on `(conversation_id, id)`; removal/rejoin never deletes or reorders rows (G05, G14).
7. **Attachment conversation scope** — `FindAttachmentMessageScopeAsync` resolves the message's own conversation id, `Conversation.Type`, canonical pair ids, message timestamp and storage name server-side; `AttachmentAuthorizationService` authorizes PRIVATE downloads by participation + block check and GROUP downloads by ACTIVE membership + `history_access_from` boundary against the message timestamp (G11).
8. **Unread counts per conversation** — `GetUnreadCountAsync` computes per (conversation, caller) from the caller's ACTIVE membership row (`last_read_message_id`, `history_access_from`); `MarkConversationReadAsync` advances one conversation's cursor monotonically under `FOR SHARE` + ACTIVE-membership check (G12).
9. **Authorization boundaries preserved** — caller identity always resolves from the authenticated session, never client input; former members and non-members receive generic error codes with no enumeration.

## 4. History and live-push routing

**History:**
- `PrivateHistoryHandler` (`private.history_get`): authenticated caller → `IsParticipantAsync(conversationId, caller)` → `GetPrivateHistoryAsync(conversationId, beforeId, limit)`.
- `GroupHistoryHandler` (`groups.history_get`): authenticated caller → `FindGroupByIdAsync` (live GROUP only) → `GetActiveMemberHistoryAccessFromAsync` + ACTIVE-membership cross-check → `GetGroupHistoryAsync(..., historyAccessFrom)` with the boundary applied in SQL.
- WPF: `PrivateChatWindow` loads via `GetPrivateHistoryAsync(_conversationId)` and `GroupChatWindow` via `GetGroupHistoryAsync(_conversationId)`; each window's `_conversationId` comes from its own construction (selected list item / typed entry dialog) and is refreshed from the send ACK. No cross-type call exists.

**Live push:**
- PRIVATE: `PrivateMessageHandler` pushes `private.received` to **only the other member's session** (`_sessions.Get(recipientUsername)`), carrying the PRIVATE `conversationId`. No broadcast.
- GROUP: `GroupSendMessageHandler` reads `GetActiveMemberUsernamesAsync` **inside the per-group delivery gate** (`GroupDeliveryCoordinator`) and pushes `groups.received` to each online ACTIVE member except the sender, carrying the GROUP `conversationId`. Former members are excluded because the member list is read with `left_at IS NULL` after any revocation commits (revocation takes `FOR UPDATE` under `WithRevocationGateAsync`).
- WPF: both chat windows subscribe to the shared `MessageReceived` event but double-filter — first by message **type** (`PrivateReceived` vs `GroupsReceived`), then by **conversationId equality** with the window's own conversation (`PrivateChatWindow.xaml.cs:83-119`, `GroupChatWindow.xaml.cs:85-121`). A private push can never append to a group window or vice versa, even when the same pair shares both a PRIVATE and a GROUP conversation (G10). The conversation list is PRIVATE-only (`ListPrivateConversationsAsync`) and group entry is a separate typed dialog, so windows are never constructed from the wrong list row.

## 5. Targeted test evidence

New file: `Tests/IntegrationTests/Chat.Server.Tests/GroupRuleIsolationTests.cs` (commit `cf86b37`) — 21 tests in two classes:

- `GroupRuleHandlerTests` (in-memory, no DB): G01, G02, G03, G04, G08, G09, G10, G13.
- `GroupRuleIsolationIntegrationTests` (real PostgreSQL `securechat_test`, skipped without `CHATAPP_TEST_DB`): G01, G02, G03, G04, G05, G06, G06b, G07, G07b, G11, G12, G14.

| Test | Requirement | Result |
|---|---|---|
| G01 (handler + integration) | Creator-only group valid & usable (1 ACTIVE member, ADMIN role, send succeeds) | PASS |
| G02 (handler + integration) | Two-member GROUP can send (ADMIN + MEMBER; push delivered) | PASS |
| G03 (handler + integration) | Three-member GROUP can send (all members; pushes to both others) | PASS |
| G04 (handler + integration) | Group reduced 3→2 remains usable (no conversion/disable; former member gets no push) | PASS |
| G05 (integration) | GROUP history preserved after removal (3 rows intact, IDs ordered, former member has no ACTIVE role) | PASS |
| G06 (integration) | PRIVATE A-B messages never appear in GROUP A-B history (and vice versa) | PASS |
| G06b (integration) | Group send to a PRIVATE conversation id → `GroupNotFound` (type enforced at write) | PASS |
| G07 (integration) | GROUP A-B messages never appear in PRIVATE A-B history | PASS |
| G07b (integration) | Private send to a GROUP conversation id → `ConversationNotFound` | PASS |
| G08 (handler) | Live PRIVATE push routes to recipient's session only, with PRIVATE conversationId; unrelated user gets nothing | PASS |
| G09 (handler) | Live GROUP push routes to online ACTIVE members only, with GROUP conversationId; non-member gets nothing | PASS |
| G10 (handler) | Same pair with PRIVATE P + GROUP G: two pushes reach the recipient, each with its own type and conversationId — no mixing | PASS |
| G11 (integration) | Attachment messages scoped to their conversation (`FindAttachmentMessageScopeAsync` returns correct id + `ConversationType` for both types; histories contain only their own attachment row) | PASS |
| G12 (integration) | Unread counts per conversation (marking PRIVATE read leaves GROUP unread at 1, then 0 after group mark-read) | PASS |
| G13 (handler) | Former member online with live session receives NO group push | PASS |
| G14 (integration) | Rejoining member follows history boundary (latest interval only; pre-rejoin message hidden for them, intact for full-boundary creator) | PASS |

**Commands and results:**

```
dotnet build Tests/IntegrationTests/Chat.Server.Tests/Chat.Server.Tests.csproj --nologo -v q
  → Build succeeded. EXIT=0 (NU1900 NuGet-index warnings only — network noise)

$env:CHATAPP_TEST_DB='Host=localhost;Port=5432;Database=securechat_test;Username=postgres;Password=nhom9@123_abc'
dotnet test Tests/IntegrationTests/Chat.Server.Tests/Chat.Server.Tests.csproj --no-build `
  --filter "FullyQualifiedName~GroupRule" --nologo
  → Passed! - Failed: 0, Passed: 21, Skipped: 0, Total: 21, Duration: 2 s — EXIT=0
```

Targeted tests only, per instruction. **Full regression remains scheduled once at the end of Round 3.**

## 6. Any previous minimum-member changes removed

**None — nothing to revert.** A full audit of `src/` (server handlers, repositories, protocol, WPF client) found no minimum-3-ACTIVE-members requirement, no GROUP activation threshold, no GROUP→PRIVATE conversion, no disabling of GROUP messaging below a member count, and no member-count-based PENDING state. No such changes were introduced in Round 2 either (Round 2 touched only registration flow, global-chat removal, online-user private chat, block, media preview, and per-row invite buttons — none of which added member-count logic). The only count-based rules in the codebase are the approved upper caps (`MaxMembers = 50`, `MaxActiveAdmins = 3`) and the last-admin protection (`MinActiveAdmins = 1`), all of which predate this round and remain correct.

## Changed files / commits

| Commit | File |
|---|---|
| `cf86b37` | `Tests/IntegrationTests/Chat.Server.Tests/GroupRuleIsolationTests.cs` (new, 1159 lines) |

No production code was modified — the audit confirmed the required behavior already holds end-to-end.

## Remaining risks

- G08–G10/G13 are handler-level tests with fakes (per the testing rules: no DB required); the real-socket push path is covered indirectly by the existing M5-T4/M4-T5 suites and manual GUI testing.
- Full regression (Protocol 49 / Client 103 / Server 895) is intentionally deferred to the end of Round 3 per instruction.
- Untracked `build_log.txt` and `server-storage/` remain uncommitted (build artifacts / runtime storage — never committed).
