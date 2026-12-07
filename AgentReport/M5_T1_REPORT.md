# M5-T1 Report — Group Creation (P0 GROUP-01)

**Branch:** `userGUIdev` (M4 frozen at `milestone4` @ `17c7e52`; untouched)
**Status:** COMPLETE — awaiting review. M5 NOT frozen (per instruction).

---

## 1. Requirement IDs and scope

| Requirement | Priority | Status |
|---|---|---|
| GROUP-01 Create group | P0 | Implemented (creation only) |
| SDD-014 50 group members | A | Policy constant + schema-compatibility test |
| SDD-015 Soft delete group | B | Respected (GROUP rows created with `deleted_at = NULL`; soft-delete itself is future scope) |

**Scope exclusions honored:** no Group Invitations, Approval, Messaging, History, Management, M5-T2+ work. No E2EE/MLS. No schema changes, no new migrations.

## 2. Existing-code touchpoints

- `conversations` / `conversation_members` tables (M2-T2 schema) — reused as-is. GROUP rows carry NULL `user_low_id`/`user_high_id` (enforced by existing `CK_conversations_canonical_pair`).
- Role constraint `CK_conversation_members_role` (`role IN ('ADMIN','MEMBER')`) — an OWNER role is impossible at the DB level; no schema change needed.
- `UX_conversation_members_active` (one ACTIVE membership per conversation+user) — reused.
- Handler pattern: `ConversationsListHandler` (M4-T6); repository pattern: `EfConversationRepository` (M4-T5); client pattern: `ListConversationsAsync` + read-loop whitelist.

## 3. Implementation

### Protocol (Chat.Protocol)
- `MessageTypes.GroupsCreate = "groups.create"`, `MessageTypes.GroupsCreateResult = "groups.create_result"`.
- `Contracts.GroupsCreateRequest(string Name)`, `Contracts.GroupsCreateResult(bool Success, string ErrorCode, string Message, long ConversationId, string GroupName, long CreatorAccountId)`, `Contracts.GroupStatus` codes (`ok`, `unauthorized`, `invalid_name`, `invalid_request`, `unavailable`).

### Core (Chat.Server.Core)
- `IGroupRepository`: `CreateGroupAsync`, `FindGroupByIdAsync`, `GetActiveMemberRoleAsync`, `CountActiveMembersAsync`.
- `GroupCreationStatus` enum: `Created`, `InvalidName`, `CreatorNotFound`, `Failed`.
- `GroupRules`: `MaxMembers = 50` (approved decision), `MaxNameLength = 100` (matches `conversations.name varchar(100)`), `NormalizeName` (trim, 1..100 chars, no control characters).

### Infrastructure (Chat.Server.Infrastructure)
- `EfGroupRepository` — **atomic creation**: `BeginTransactionAsync` → INSERT `ConversationEntity` (Type="GROUP", Name, CreatedByAccountId, CreatedAt=now, pair columns NULL) → INSERT `ConversationMemberEntity` (AccountId=creator, Role="ADMIN", JoinedAt=now, LeftAt=NULL) → single `SaveChangesAsync` → `CommitAsync`. Any failure → explicit `RollbackAsync` → **no orphan conversation, no orphan membership** (rules 8/9).
- FK violation (23503) on creator → `CreatorNotFound`; any other failure → `Failed`.
- Registered in `InfrastructureServiceConfig.AddEfInfrastructure`.

### Server (Chat.Server)
- `GroupsCreateHandler` (one message type per handler): unauthenticated → `unauthorized`; missing name field → `invalid_request`; invalid name → `invalid_name`; creator resolved from `context.AuthenticatedUsername` via `IAccountRepository` (never client input); repository failure → `unavailable`; success → conversation id + trimmed name + creator id.
- Registered in BOTH DI lists in `ServerServiceConfig` (concrete + `IMessageHandler`).

### Client (Chat.Client.Core / Infrastructure)
- `IChatTransport.CreateGroupAsync(string name)`; `TlsChatConnection.CreateGroupAsync` uses the 15 s `SendProfileRequestAsync` correlation; `groups.create_result` whitelisted in the read-loop correlation map; `FakeChatTransport` extended for unit tests.

### WPF (Chat.Client.Wpf)
- New `GroupCreationWindow` (XAML + code-behind): name TextBox (`GroupNameBox`), Create button (`CreateGroupButton`), status text (`GroupCreationStatus`), Enter-key submit, Vietnamese feedback, theme-aware via semantic `DynamicResource` brushes only (Dark/Light safe). No existing UI rewritten.
- New sidebar button "Tạo nhóm" in `ChatWindow` (`CreateGroupSidebarButton`) opening the dialog.

## 4. Business rules compliance (task's 10 rules)

1. **Only authenticated users may create groups** — handler rejects unauthenticated/unknown callers (`unauthorized`); creator id from authenticated identity only. ✅
2. **Group type must be GROUP** — `Type = "GROUP"`; verified in integration test (row read back as GROUP). ✅
3. **Creator becomes ADMIN** — role='ADMIN', joined_at=creation, left_at=NULL; verified against PostgreSQL. ✅
4. **No separate OWNER role** — DB constraint allows only ADMIN/MEMBER; test asserts no OWNER possible. ✅
5. **Multiple ADMIN members supported** — schema test creates 2 active ADMINs successfully. ✅
6. **Max group size 50 active members** — `GroupRules.MaxMembers = 50`; creation adds only the creator (1 active member, cannot violate); schema test fills exactly 50 active members successfully. Enforcement point for member-add paths is M5-T2+. ✅
7. **Group name validated** — server-side: trim, 1..100 chars, no control chars (matches `varchar(100)` column; no explicit SRS name rule exists — documented as a decision). ✅
8. **Atomic creation** — single EF transaction wrapping both INSERTs. ✅
9. **Failed creation leaves no orphans** — rollback on all failures; integration test proves no conversation row survives an FK failure. ✅
10. **No automatic member adds** — exactly one membership (creator) created. ✅

## 5. Database transaction details

- Provider: Npgsql via EF Core (`IDbContextFactory<ChatDbContext>`, pooled).
- Isolation: explicit `IDbContextTransaction` (PostgreSQL default Read Committed). Both INSERTs emitted by one `SaveChangesAsync`, committed atomically.
- Rollback paths: FK violation → `CreatorNotFound` + rollback; any other exception → `Failed` + rollback; `DisposeAsync` of the transaction also rolls back uncommitted work.
- No schema changes, no migrations; `securechat_test` only (never `securechat_dev`).

## 6. Files changed (16 files, one commit each)

| Commit | File |
|---|---|
| `1df0854` | `src/Chat.Protocol/MessageTypes.cs` |
| `47b86bc` | `src/Chat.Protocol/Contracts.cs` |
| `ee646d0` | `src/Chat.Server.Core/IGroupRepository.cs` (new) |
| `e66b22b` | `src/Chat.Server.Infrastructure/EfGroupRepository.cs` (new) |
| `5dd57b7` | `src/Chat.Server.Infrastructure/InfrastructureServiceConfig.cs` |
| `eebaddb` | `src/Chat.Server/Handlers/GroupsCreateHandler.cs` (new) |
| `7fa40cd` | `src/Chat.Server/ServerServiceConfig.cs` |
| `c18778e` | `src/Chat.Client.Core/IChatTransport.cs` |
| `08261ff` | `src/Chat.Client.Infrastructure/TlsChatConnection.cs` |
| `36cd2f9` | `Tests/UnitTests/Chat.Client.Tests/FakeChatTransport.cs` |
| `c733df4` | `src/Chat.Client.Wpf/GroupCreationWindow.xaml` (new) |
| `452ee16` | `src/Chat.Client.Wpf/GroupCreationWindow.xaml.cs` (new) |
| `c56f1d9` | `src/Chat.Client.Wpf/ChatWindow.xaml` |
| `1d44140` | `src/Chat.Client.Wpf/ChatWindow.xaml.cs` |
| `1e20baa` | `Tests/IntegrationTests/Chat.Server.Tests/GroupsCreateHandlerTests.cs` (new) |
| `b7c59ca` | `Tests/IntegrationTests/Chat.Server.Tests/GroupCreationIntegrationTests.cs` (new) |

## 7. Build results

```
dotnet build ChatApp.sln -p:EnableWindowsTargeting=true --nologo -v q
→ Build succeeded. 0 Error(s)
```
Warnings are pre-existing (NU1900, CS8602/CS8603, xUnit1031, EF1002) plus one new benign xUnit1031 fixed during the task (blocking `.Wait()` replaced with `await`).

## 8. Test results

| Suite | Command | Result |
|---|---|---|
| Protocol | `dotnet test Tests/UnitTests/Chat.Protocol.Tests/Chat.Protocol.Test.csproj --no-build --nologo` | **49/49 passed** |
| Client | `dotnet test Tests/UnitTests/Chat.Client.Tests/Chat.Client.Tests.csproj --no-build --nologo` | **63/63 passed** |
| Server integration | `$env:CHATAPP_TEST_DB='Host=localhost;Port=5432;Database=securechat_test;Username=postgres;Password=***'; dotnet test Tests/IntegrationTests/Chat.Server.Tests/Chat.Server.Tests.csproj --no-build --nologo` | **525/525 passed, 0 skipped** |
| **Total** | | **637/637** (baseline 607 + 30 new) |

New M5-T1 tests (30, all executed against real PostgreSQL where DB-backed):
- **Handler unit (18)**: unauthenticated rejected; unknown caller rejected; empty/whitespace name rejected; >100 chars rejected; missing name payload → invalid_request; name trimmed before persistence; success mapping (id/name/creator, creator id from identity); repository failure → unavailable; repository throw → unavailable; CreatorNotFound → unauthorized; RequestId correlation preserved; dispatcher routing; `NormalizeName` theory/facts; `MaxMembers == 50`.
- **Integration (12)**: creation persists GROUP row; type=GROUP with NULL pair columns; creator becomes active ADMIN (role/joined_at/left_at verified); no OWNER role possible; multiple ADMINs schema-compatible; 50 active members schema-compatible; unknown creator rolls back with no orphan conversation; invalid name persists nothing; PRIVATE find-or-create regression after group creation; `FindGroupById` rejects PRIVATE/missing ids.

## 9. Remaining risks

1. **Group name policy is a documented decision, not an SRS rule** — SRS has no explicit group-name requirement; 1..100 chars (column bound) + control-char rejection was chosen. If the user wants a different policy (e.g. min length, forbidden words), it is a one-line change in `GroupRules.NormalizeName`.
2. **Max-50 enforcement point** — creation cannot violate the limit (adds 1 member); actual enforcement belongs to the future member-add path (M5-T2+). The constant and schema compatibility are tested now.
3. **No WPF E2E run for the new dialog** — the dialog follows the proven ConversationListWindow pattern and the transport path is unit-tested; a full two-client E2E with group creation is recommended at M5 final verification (group messaging does not exist yet, so the dialog can only demonstrate creation feedback).
4. **`GroupsCreateResult.CreatorAccountId`** is included for testability/UI display; it is the caller's own id, so no data exposure.
5. **Unrelated working-tree changes left untouched** (per rules): user-modified `AgentReport/M4_T5_FINAL_VERIFICATION_REPORT.md` and `AgentReport/M4_T6_REPORT.md` (not committed), plus pre-existing untracked scratch files/dirs.

## 10. Next step

Stopping here per instruction — **M5 is NOT frozen**. Awaiting review of M5-T1 before M5-T2.
