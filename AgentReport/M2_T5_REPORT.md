# M2-T5 Report: Messaging and Attachment Database Schema

## Task
Complete the database foundation for messages, attachments, reactions and per-user deletions. Database schema only — no messaging or file-transfer features implemented.

## 1. Files changed and commits

| Commit | File |
|---|---|
| `e44b939` | `src/Chat.Server.Infrastructure/ChatDbContext.cs` |
| `696f89f` | `src/Chat.Server.Infrastructure/Migrations/20261204081422_AddMessagingAttachmentsReactions.cs` |
| `82e39ef` | `src/Chat.Server.Infrastructure/Migrations/20261204081422_AddMessagingAttachmentsReactions.Designer.cs` |
| `285bcdf` | `src/Chat.Server.Infrastructure/Migrations/ChatDbContextModelSnapshot.cs` |
| `96bfcff` | `Tests/IntegrationTests/Chat.Server.Tests/MessagingSchemaIntegrationTests.cs` |
| *(this commit)* | `AgentReport/M2_T5_REPORT.md` |

Each commit contains exactly one changed file.

## 2. Migration details — `20261204081422_AddMessagingAttachmentsReactions`

### messages table extensions (additive columns)
| Column | Type | Notes |
|---|---|---|
| `operation_id` | uuid, NULL | Client idempotency token; **legacy rows keep NULL** (requirement 6: no synthetic operation IDs assigned to legacy rows — Postgres unique indexes treat NULLs as distinct, so multiple legacy rows coexist) |
| `message_type` | varchar(20), NOT NULL | Backfilled to `'TEXT'` for existing rows via a temporary column default, then the default is dropped so the column matches the EF model exactly |
| `reply_to_id` | bigint, NULL | Self-FK → messages(Id), ON DELETE RESTRICT |
| `updated_at` | timestamptz, NULL | Edit marker |
| `deleted_at` | timestamptz, NULL | Soft-delete marker |

### Constraints and indexes added
- `UX_messages_sender_operation` — UNIQUE `(sender_account_id, operation_id)` (requirement 3).
- `CK_messages_message_type` — `message_type IN ('TEXT', 'ATTACHMENT')` (requirement 2).
- `FK_messages_messages_reply_to_id` — reply references an existing message (requirement 3), RESTRICT.
- `IX_messages_reply_to_id` — reply lookups.

### New tables
**`attachments`** — `Id` (identity PK), `message_id` (FK → messages, CASCADE), `original_name` varchar(255), `storage_name` varchar(255) UNIQUE (`UX_attachments_storage_name`), `content_type` varchar(100), `size_bytes` bigint with `CK_attachments_size_positive` (`size_bytes > 0`), `created_at` default NOW(). Index `IX_attachments_message_id`.

**`message_deletions`** — composite PK `(message_id, user_id)`; `deleted_at` default NOW(); FKs: message CASCADE, user RESTRICT. Index `IX_message_deletions_user_id`.

**`message_reactions`** — composite PK `(message_id, user_id, emoji)`; `emoji` varchar(16) with `CK_message_reactions_emoji_not_empty`; `created_at` default NOW(); FKs: message CASCADE, user RESTRICT. Indexes `IX_message_reactions_message_id`, `IX_message_reactions_user_id`.

### Legacy-row safety (requirements 4–6)
- `message_type` added with temporary default `'TEXT'` → both legacy Global Chat rows backfilled correctly, then default dropped.
- `operation_id` left NULL for legacy rows — no synthetic IDs, and the unique index permits multiple NULLs.
- Conversation schema untouched (requirement 11); no applied migration modified (requirement 12); snapshot diff is additive (200 insertions, 2 deletions — the 2 deletions are the replaced `HasIndex("SenderAccountId")`/`ToTable` lines for the messages entity, part of the model diff, not a migration rewrite).

## 3. Database verification (securechat_test; securechat_dev untouched)

| Check | Result |
|---|---|
| `dotnet ef database update` | ✅ Applied `20261204081422_AddMessagingAttachmentsReactions` |
| Legacy rows | ✅ 2 rows preserved: `message_type='TEXT'`, `operation_id` NULL, `conversation_id` NULL |
| `\d messages` | ✅ 5 new columns, unique index, check constraint, self-FK confirmed |
| New tables | ✅ `attachments`, `message_deletions`, `message_reactions` created empty with all constraints |
| Idempotency | ✅ Re-run: "No migrations were applied. The database is already up to date." |

## 4. Build and test results

| Check | Command | Result |
|---|---|---|
| Build | `dotnet build ChatApp.sln -p:EnableWindowsTargeting=true` | ✅ **0 errors** |
| Server tests | `dotnet test Tests/IntegrationTests/Chat.Server.Tests/Chat.Server.Tests.csproj --no-build` (CHATAPP_TEST_DB set) | ✅ **134/134 passed** (111 prior + 23 new M2-T5 tests) |
| Protocol tests | `dotnet test Tests/UnitTests/Chat.Protocol.Tests/Chat.Protocol.Test.csproj --no-build` | ✅ **30/30 passed** |
| Client tests | `dotnet test Tests/UnitTests/Chat.Client.Tests/Chat.Client.Tests.csproj --no-build` | ✅ **14/14 passed** |
| Test discovery | `dotnet test ChatApp.sln --no-build --list-tests` | ✅ **178 tests** (was 155; +23 new) |

### New tests (23, in `MessagingSchemaIntegrationTests.cs`)
- **Messages (8)**: TEXT with operation_id succeeds; invalid type rejected; duplicate (sender, operation_id) rejected; same operation_id from different senders allowed; multiple NULL operation_ids per sender allowed (legacy semantics); reply self-FK enforced + reply to missing message rejected; reply FK RESTRICT blocks deleting replied-to message; updated_at/deleted_at persist.
- **Attachments (5)**: valid insert; duplicate storage_name rejected; zero size rejected; invalid message FK rejected; cascade with message.
- **Deletions (4)**: per-user deletion succeeds; duplicate (message, user) rejected by composite PK; same message deleted by two users allowed; invalid message FK rejected.
- **Reactions (5)**: valid insert (unicode emoji); duplicate (message, user, emoji) rejected; same user different emoji allowed; empty emoji rejected; invalid message FK rejected.
- **Preservation (1)**: legacy rows still TEXT + NULL operation_id after migration.

## 5. Remaining risks / notes

1. **No messaging/file-transfer logic** — handlers, storage backend, and transfer protocol are future tasks (per instructions).
2. **`message_type` vs attachments consistency** — the schema does not enforce that ATTACHMENT messages have ≥1 attachment row (and TEXT messages have none); that invariant belongs to application logic.
3. **`deleted_at` soft delete vs `message_deletions`** — two deletion models coexist by design: `deleted_at` is a global (sender-initiated) soft delete; `message_deletions` is per-user "hide from my view". Application code must define their interaction.
4. **`operation_id` uniqueness is per sender only** — the same UUID from different senders is allowed (verified by test); client-side ID generation must still be globally sensible for dedup UX.
5. **No CHECK that `reply_to_id <> Id`** — a message cannot reply to itself in practice because the self-FK requires the referenced row to exist first (the row's own Id is not yet visible during insert), but a later UPDATE could theoretically set it; low risk, application-guarded.
6. **Emoji length** — varchar(16) holds most single grapheme clusters but not all multi-codepoint ZWJ sequences; may need widening if reaction UI requires richer emoji.
7. **Untracked junk files** (`build-log.txt`, `compile-items.json`, `diag-output.txt`, `infra-log.txt`, `server-preprocessed.txt`, `snap2.txt`, `snap3.txt`, `test-output.txt`) remain uncommitted.
8. **Process note**: two earlier migration generations were discarded during development — one incomplete, one empty (snapshot-already-updated gotcha). Neither was ever applied to any database; the final migration `20261204081422` was generated from a clean snapshot and is the only one committed.

## 6. Scope boundary
- Messaging/file-transfer features: **NOT implemented** (per instructions).
- M3: **NOT started** (per instructions).
