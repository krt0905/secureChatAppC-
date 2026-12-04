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

---

# Corrective Pass: Spec-Deviation Fixes (final M2-T5 spec)

The fuller final M2-T5 spec revealed three deviations in the first pass. All fixes are **additive** — no applied migration was modified (requirement 12).

## Spec deviations found and fixed

| # | Spec requirement | First pass | Corrective fix |
|---|---|---|---|
| 1 | `message_reactions` PK = `(message_id, user_id)`; **one reaction per user per message** | PK `(message_id, user_id, emoji)` — allowed multiple reactions per user | PK changed to `(message_id, user_id)`; `IX_message_reactions_message_id` dropped (covered by PK); `IX_message_reactions_user_id` kept |
| 2 | `emoji` **VARCHAR(32)** | varchar(16) | Altered to varchar(32) |
| 3 | **Reply must belong to the same conversation as the referenced message** | Simple self-FK `reply_to_id` only — no conversation scoping | Trigger `trg_messages_reply_same_conversation` (BEFORE INSERT OR UPDATE OF reply_to_id, conversation_id) rejects replies whose `conversation_id` differs from the target's, or that have no `conversation_id` at all. Plus unique partial index `UX_messages_conversation_id_Id` on `(conversation_id, Id) WHERE conversation_id IS NOT NULL` to support the trigger lookup |

### Why a trigger instead of a CHECK constraint or composite FK
- **CHECK with subquery**: PostgreSQL rejects subqueries in CHECK constraints (`0A000: cannot use subquery in check constraint` — verified during development; the failed migration rolled back transactionally, leaving the DB untouched).
- **Composite FK** `(reply_to_id, conversation_id) → (Id, conversation_id)`: EF scaffolds it by making `conversation_id` NOT NULL with default 0, which would destroy legacy NULL semantics (the 2 legacy Global Chat rows). Rejected.
- **Trigger function** `fn_check_reply_same_conversation()`: enforces the rule exactly, treats NULL `conversation_id` as its own bucket (legacy Global Chat rows can still be replied to within Global Chat), and is the standard PostgreSQL-compatible solution.

## Corrective migration — `20261204085535_RefineMessagingSchema`

Up(): DropPrimaryKey `PK_message_reactions`; DropIndex `IX_message_reactions_message_id`; AlterColumn `emoji` varchar(16)→varchar(32); AddPrimaryKey `(message_id, user_id)`; create trigger function + trigger; create unique partial index `UX_messages_conversation_id_Id`. Down() reverses all of it.

## Corrective commits (one file per commit)

| Commit | File |
|---|---|
| `d46b81f` | `src/Chat.Server.Infrastructure/ChatDbContext.cs` |
| `c341c28` | `src/Chat.Server.Infrastructure/Migrations/20261204085535_RefineMessagingSchema.cs` |
| `e146d89` | `src/Chat.Server.Infrastructure/Migrations/20261204085535_RefineMessagingSchema.Designer.cs` |
| `1131f42` | `src/Chat.Server.Infrastructure/Migrations/ChatDbContextModelSnapshot.cs` |
| `c1dbc6f` | `Tests/IntegrationTests/Chat.Server.Tests/MessagingSchemaIntegrationTests.cs` |
| *(this commit)* | `AgentReport/M2_T5_REPORT.md` |

## Database verification after corrective migration (securechat_test; securechat_dev untouched)

| Check | Result |
|---|---|
| `PK_message_reactions` | ✅ `PRIMARY KEY (message_id, user_id)` |
| `emoji` length | ✅ 32 |
| Trigger | ✅ `trg_messages_reply_same_conversation` present on messages |
| `UX_messages_conversation_id_Id` | ✅ `CREATE UNIQUE INDEX ... (conversation_id, "Id") WHERE conversation_id IS NOT NULL` |
| Legacy rows | ✅ 2 rows unchanged: `message_type='TEXT'`, `operation_id` NULL, `conversation_id` NULL |
| Idempotency | ✅ Re-run: "Done." (no-op) |
| Failed CHECK-constraint attempt | ✅ Rolled back transactionally; DB untouched before trigger approach applied |

## Test updates (MessagingSchemaIntegrationTests.cs)

- **Renamed/fixed**: `MessageReaction_DuplicateTriple_RejectedByCompositePk` → `MessageReaction_DuplicatePerUser_RejectedByCompositePk` (duplicate `(message, user)` rejected).
- **Inverted**: `MessageReaction_SameUserDifferentEmoji_Allowed` → `MessageReaction_SameUserDifferentEmoji_Rejected_OneReactionPerUser` (different emoji from same user now rejected).
- **Updated for same-conversation rule**: `Message_Reply_SelfFk_Enforced` and `Message_ReplyFk_Restrict_PreventsDeletingRepliedMessage` now create replies inside a conversation.
- **New tests (5)**: `Message_Reply_SameConversation_Succeeds`; `Message_Reply_CrossConversation_Rejected` (spec 8); `Message_Reply_WithoutConversation_Rejected`; `Message_History_Pagination_Functional` (spec 15 — 5 messages, pages of 2, newest-first, no gaps/dupes); `ExistingAccountsAndConversations_Unchanged_AfterMigration` (spec 17).
- Cleanup extended to remove synthetic conversations (FK-safe order: messages → conversations → accounts).

## Final build and test results

| Check | Command | Result |
|---|---|---|
| Build | `dotnet build ChatApp.sln -p:EnableWindowsTargeting=true` | ✅ **0 errors** |
| Server tests | `dotnet test Tests/IntegrationTests/Chat.Server.Tests/Chat.Server.Tests.csproj --no-build` (CHATAPP_TEST_DB set) | ✅ **139/139 passed** (was 134; +5 new, 2 renamed/inverted) |
| Protocol tests | `dotnet test ChatApp.sln --no-build` (all projects) | ✅ 30/30 passed |
| Client tests | `dotnet test ChatApp.sln --no-build` (all projects) | ✅ 14/14 passed |
| **Total** | | ✅ **183/183 passed, 0 failed** |

## Updated remaining risks

1. **Legacy NULL-conversation rows and replies**: legacy Global Chat rows can be reply targets only within Global Chat (NULL = own bucket). Replies to them from a conversation-scoped context are rejected by design.
2. **One reaction per user**: changing a reaction is now delete + insert at the application layer (future M3 work); the schema enforces uniqueness, not replacement semantics.
3. **Trigger vs EF model**: the same-conversation rule lives in the database only; EF Core model cannot express it, so a future MessagingService must rely on the DB error (mapped to `DbUpdateException`) for feedback.
4. All first-pass risks 1–4, 7–8 remain applicable; risk 6 (emoji length) is resolved by the varchar(32) widening.
