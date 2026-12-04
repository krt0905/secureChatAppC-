# M2-T3 Report: Friends & Blocking Schema (+ M2-T2 Conditional-Approval Fix)

## Part 1: Conversation Schema Check (conditional approval item)

### Finding
`ConversationEntity`'s shadow pair columns `UserLowId`/`UserHighId` were declared as non-nullable `long`, producing globally NOT NULL `user_low_id`/`user_high_id` columns. GROUP conversations were therefore forced to carry pair values — violating the requirement that pair columns be NULL for GROUP rows.

### Fix (new additive migration — no applied migration modified)
- Model: shadow props changed to `long?`; check constraint `CK_conversations_canonical_pair` strengthened to:
  `(type = 'PRIVATE' AND user_low_id IS NOT NULL AND user_high_id IS NOT NULL AND user_low_id < user_high_id) OR (type = 'GROUP' AND user_low_id IS NULL AND user_high_id IS NULL)`
- The already-applied `20261204052819_AddConversations` migration was NOT touched; the fix is delivered in the new `20261204053527_AddFriendshipsAndBlocking` migration (DropCheckConstraint → AlterColumn ×2 → AddCheckConstraint).

### Part 1 tests (in `ConversationSchemaIntegrationTests.cs`)
1. `PrivatePair_CanonicalPair_Succeeds` — PRIVATE with canonical (min, max) pair succeeds.
2. `PrivatePair_UniqueConstraint_RejectsDuplicatePair` — duplicate PRIVATE pair rejected (existing, still passing).
3. `GroupConversation_NullPair_Succeeds` — GROUP with NULL pair succeeds.
4. `GroupConversation_NonNullPair_Rejected` — GROUP with non-NULL pair rejected by check constraint.
5. `PrivateConversation_NullPair_Rejected` — PRIVATE with NULL pair rejected (bonus symmetry check).

Existing GROUP-based tests were updated to use NULL pair columns (previously they used placeholder 0/0 values).

## Part 2: Friends & Blocking Schema

### Schema changes (all additive, no existing data touched)

**friend_requests**
- `id` bigint identity PK; `sender_id`, `receiver_id` bigint NOT NULL, FK→accounts ON DELETE RESTRICT
- `status` varchar(16) NOT NULL, check `CK_friend_requests_status IN ('PENDING','ACCEPTED','REJECTED','CANCELLED')`
- `created_at`, `updated_at` timestamptz NOT NULL default NOW(); `reviewed_at` timestamptz NULL
- `CK_friend_requests_no_self`: `sender_id <> receiver_id`
- `UX_friend_requests_pending_pair`: unique on `(sender_id, receiver_id)` WHERE `status = 'PENDING'` — one pending request per unordered pair (application writes pending pairs canonically, so a reverse pending request collides with the same index)
- Indexes: `IX_friend_requests_sender_id`, `IX_friend_requests_receiver_id`
- 24-hour cooldown: rejected rows are preserved (nothing deletes them); cooldown enforcement reads `reviewed_at` and is application logic (FriendService, out of scope)

**friendships**
- Composite PK `(user_id_1, user_id_2)`; both FK→accounts ON DELETE RESTRICT
- `CK_friendships_canonical`: `user_id_1 < user_id_2` (enforces canonical order and rejects self-friendship)
- `created_at` timestamptz NOT NULL default NOW()
- Index: `IX_friendships_user_id_2`

**blocked_users**
- Composite PK `(blocker_id, blocked_id)`; both FK→accounts ON DELETE RESTRICT
- `CK_blocked_users_no_self`: `blocker_id <> blocked_id`
- Blocking is directional: a→b and b→a are independent rows (verified by test)
- `created_at` timestamptz NOT NULL default NOW()
- Index: `IX_blocked_users_blocked_id`

### Migration
- `20261204053527_AddFriendshipsAndBlocking` — additive: 3 CreateTable operations + the Part-1 conversation column fix. No DropTable, no data loss. Verified: legacy messages (2 rows) preserved with `conversation_id = NULL` after apply; re-running `dotnet ef database update` is idempotent ("Done.", no re-apply).
- `securechat_dev` was not touched.

### Tests (`FriendsBlockingSchemaIntegrationTests.cs`, 16 tests)
- Friend requests: pending succeeds; self-request rejected; invalid status rejected; second pending same direction rejected; reverse pending rejected; rejected request preserved + new pending allowed after leaving PENDING state; review fields persist; account FK restrict prevents account deletion.
- Friendships: canonical pair succeeds; non-canonical order rejected; self-friendship rejected; duplicate pair rejected by composite PK.
- Blocked users: directional block succeeds; reverse direction is a separate row; self-block rejected; duplicate block rejected by composite PK.
- All gated on `CHATAPP_TEST_DB` (skipped when unset); synthetic data with per-run tag and FK-safe cleanup.

## Build / Test Evidence
- `dotnet build ChatApp.sln -p:EnableWindowsTargeting=true` → **Build succeeded, 0 Error(s)** (2 transient NU1900 NuGet-network warnings only).
- `dotnet test Chat.Server.Tests` (with `CHATAPP_TEST_DB`) → **94/94 passed** (61 prior + 33 schema integration tests: 17 in `ConversationSchemaIntegrationTests` + 16 in `FriendsBlockingSchemaIntegrationTests`).
- `dotnet test Chat.Protocol.Tests` → **30/30 passed**.
- `dotnet test Chat.Client.Tests` → **14/14 passed**.
- Migration idempotency: second `dotnet ef database update` → "Done." with no operations.

## Commits
- `852888d` — Add friends and blocking schema with nullable conversation pair
- `232a5db` — Add M2-T3 report

## Remaining Risks / Notes
- Pending friend-request uniqueness relies on the application writing pending pairs canonically (min, max) into `(sender_id, receiver_id)`; the DB cannot express an unordered-pair partial unique index directly. This rule must be implemented in FriendService (next milestone, out of scope here).
- The 24-hour cooldown after rejection is application logic reading `reviewed_at`; the schema only preserves rejected rows.
- `temp*.sql` files deleted from the workspace root as instructed (`temp.txt` remains — it predates this task and was not in scope).
- Per instruction, **FriendService was not implemented** and **M2-T4 was not started**.
