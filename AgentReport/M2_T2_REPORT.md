# M2-T2 Report: Unified Conversation Database Schema

## Objective
Introduce the database foundation for PRIVATE and GROUP conversations without implementing new messaging features.

## Requirement Coverage
| Requirement | Status |
|---|---|
| `ConversationEntity` (conversations table) | Done |
| `ConversationMemberEntity` (conversation_members table) | Done |
| PRIVATE / GROUP types with check constraint | Done (`CK_conversations_type`) |
| One private conversation per unordered pair | Done (canonical pair design, see below) |
| Membership history (joined_at, left_at, history_access_from, last_read_message_id) | Done |
| Role ADMIN / MEMBER with check constraint | Done (`CK_conversation_members_role`) |
| At most one active membership per (conversation, user) | Done (`UX_conversation_members_active` partial unique index, `WHERE left_at IS NULL`) |
| Preserve messages table + legacy Global Chat | Done (additive migration, no destructive change) |
| Additive migration for `conversation_id` on messages | Done (nullable column, legacy rows keep NULL) |
| Test against `securechat_test` | Done (13 schema integration tests) |
| Verify migration with existing message data | Done (seeded legacy rows, verified NULL conversation_id preserved) |
| Do not modify `securechat_dev` | Respected |
| No private/group messaging, friends, file transfer features | Respected (schema only) |

## Implementation

### Changed files
- `Chat.Server.Infrastructure/ChatDbContext.cs` — added `ConversationEntity`, `ConversationMemberEntity`, `DbSet`s, and `MessageEntity.ConversationId` (nullable, FK Restrict, index `(conversation_id, Id)`).
- `Chat.Server.Infrastructure/Migrations/20261204052819_AddConversations.cs` (+ Designer) — full additive migration.
- `Chat.Server.Infrastructure/Migrations/ChatDbContextModelSnapshot.cs` — updated snapshot.
- `Chat.Server.Tests/ConversationSchemaIntegrationTests.cs` — 13 schema integration tests (gated on `CHATAPP_TEST_DB`).

### Schema design
- **conversations**: `id` (identity PK), `type` varchar(16) NOT NULL with check `IN ('PRIVATE','GROUP')`, `name` varchar(100) NULL, `created_by` NULL FK→accounts ON DELETE SET NULL, `created_at` timestamptz default NOW(), `deleted_at` NULL, `user_low_id`/`user_high_id` bigint NOT NULL (shadow pair columns).
- **conversation_members**: `id` identity PK, `conversation_id` FK→conversations ON DELETE CASCADE, `account_id` FK→accounts ON DELETE RESTRICT, `role` varchar(16) check `IN ('ADMIN','MEMBER')`, `joined_at` default NOW(), `left_at` NULL, `history_access_from` NULL, `last_read_message_id` NULL.
- **messages**: additive nullable `conversation_id` bigint, FK→conversations ON DELETE RESTRICT, index `IX_messages_conversation_id_Id (conversation_id, Id)`.

### Pair-uniqueness design (important)
Unordered-pair uniqueness for PRIVATE conversations is enforced by a **canonical CHECK constraint + single unique index**:
- `CK_conversations_canonical_pair`: `type != 'PRIVATE' OR (user_low_id IS NOT NULL AND user_high_id IS NOT NULL AND user_low_id < user_high_id)`
- `UX_conversations_private_pair`: unique on `(user_low_id, user_high_id)` WHERE `type = 'PRIVATE'`

An earlier design with two symmetric indexes — `(low, high)` and `(high, low)` — was **empirically proven insufficient**: rows `(211,210)` and `(210,211)` coexisted because each index tuple differs between the two rows. With the canonical design, a reversed insert violates the CHECK constraint and a canonical duplicate violates the unique index. **Application code must write pairs in canonical (min, max) order** — this will be the responsibility of the future ConversationService (out of M2-T2 scope).

### Migration verification with existing data
- Seeded 2 accounts and 2 legacy Global Chat messages in `securechat_test`, then applied the migration: both messages preserved with `conversation_id = NULL`.
- Re-running `dotnet ef database update` is idempotent ("Done.", no re-apply).
- `__EFMigrationsHistory` contains `20261203194436_InitialCreate` + `20261204052819_AddConversations`.

## Build / Test Evidence
- `dotnet build ChatApp.sln -p:EnableWindowsTargeting=true` → **0 errors**.
- `dotnet test Chat.Server.Tests` (with `CHATAPP_TEST_DB` set) → **74/74 passed** (61 prior + 13 new schema tests).
- `dotnet test Chat.Protocol.Tests` → **30/30 passed**.
- `dotnet test Chat.Client.Tests` → **14/14 passed**.

## Commit
- `08bb168` — Add unified conversation database schema

## Remaining Risks / Notes
- Application layer must write PRIVATE pairs in canonical (min, max) order; no service-layer enforcement exists yet (schema-only scope).
- Self-pairs (`user_low_id = user_high_id`) are rejected by the canonical check; a private conversation requires two distinct users.
- `securechat_dev` was not touched. Temporary `temp-*.sql` probe scripts remain untracked in the workspace root and are not committed.
- Per instruction, **M2-T3 was not started**.
