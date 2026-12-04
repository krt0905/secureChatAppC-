# M2-T3.1 Report: Fix Pending Friend Request Uniqueness

## Objective
Replace the canonical-write-dependent column-based partial unique index on `friend_requests` with a PostgreSQL partial unique **expression index** on `(LEAST(sender_id, receiver_id), GREATEST(sender_id, receiver_id)) WHERE status = 'PENDING'`, so unordered-pair pending uniqueness is enforced entirely by the database. `sender_id`/`receiver_id` keep their directional semantics (who sent / who receives); only the uniqueness becomes unordered.

## Also in this task
- Updated `AGENTS.md` and the three agent skills (`securechat-architecture`, `securechat-feature-development`, `securechat-testing`) with the new mandatory **one-file-per-commit** Git rules. All commits in this task follow those rules (one file per commit, explicit `git add <path>`, staged diff verified before each commit).

## Implementation

### Model change (`Chat.Server.Infrastructure/ChatDbContext.cs`)
- Removed the column-based `UX_friend_requests_pending_pair` index declaration from the EF model. EF Core cannot express expression indexes; keeping the column-based declaration would make every future migration try to recreate it. The expression index is created as raw SQL in the migration and documented in the model comments.
- Restored `IX_friend_requests_receiver_id` (it had been dropped in M2-T3 in favor of the canonical-write rule; it is a useful reverse-lookup index again now that no canonical rule exists).

### Migration (`20261204060028_FixPendingFriendRequestUniqueness`)
- Additive; no previously applied migration modified.
- Up: `DropIndex UX_friend_requests_pending_pair` (column-based) → raw SQL `CREATE UNIQUE INDEX UX_friend_requests_pending_pair ON public.friend_requests (LEAST(sender_id, receiver_id), GREATEST(sender_id, receiver_id)) WHERE status = 'PENDING'`.
- Down: drops the expression index and recreates the original column-based index.
- Note: EF scaffolding produced an empty migration on the first attempts (the model change was made while uncommitted changes were stashed, and one attempt hit a migration-name collision); the final migration was generated from the committed baseline and then hand-edited to add the raw-SQL expression index. The snapshot delta (removal of the column-based index declaration) is EF-generated.

### Database verification (securechat_test)
Applied index definition confirmed via `pg_indexes`:
```
CREATE UNIQUE INDEX ux_friend_requests_pending_pair ON public.friend_requests
  USING btree (LEAST(sender_id, receiver_id), GREATEST(sender_id, receiver_id))
  WHERE ((status)::text = 'PENDING'::text)
```
- Migration applied cleanly; re-running `dotnet ef database update` is idempotent ("Done.", no re-apply).
- No existing data touched; `securechat_dev` not modified.

### Test update (`FriendsBlockingSchemaIntegrationTests.cs`)
- `FriendRequest_ReversePending_Rejected` rewritten: now creates a pending a→b request with natural directional writes and asserts that a pending b→a request is rejected — proving the expression index blocks the reverse direction without any canonical-write rule.
- `FriendRequest_SecondPendingSameDirection_Rejected` still passes (same-direction duplicate also collides with the expression index).
- All other 14 friends/blocking tests unchanged and passing.

## Build / Test Evidence
- `dotnet build ChatApp.sln -p:EnableWindowsTargeting=true` → **Build succeeded, 0 Error(s)**.
- `dotnet test Chat.Server.Tests` (with `CHATAPP_TEST_DB`) → **94/94 passed**.
- `dotnet test Chat.Protocol.Tests` → **30/30 passed**.
- `dotnet test Chat.Client.Tests` → **14/14 passed**.
- Migration idempotency: second `dotnet ef database update` → "Done." with no operations.

## Files changed and commits (one file per commit)
| Commit | File |
|---|---|
| `3191288` | `AGENTS.md` |
| `c52f44d` | `.agents/skills/securechat-architecture/SKILL.md` |
| `da3a79c` | `.agents/skills/securechat-feature-development/SKILL.md` |
| `cf9d60c` | `.agents/skills/securechat-testing/SKILL.md` |
| `42da2a8` | `Chat.Server.Infrastructure/ChatDbContext.cs` |
| `fa6bd25` | `Chat.Server.Infrastructure/Migrations/20261204060028_FixPendingFriendRequestUniqueness.cs` |
| `0477855` | `Chat.Server.Infrastructure/Migrations/20261204060028_FixPendingFriendRequestUniqueness.Designer.cs` |
| `097ff12` | `Chat.Server.Infrastructure/Migrations/ChatDbContextModelSnapshot.cs` |
| `f823e75` | `Chat.Server.Tests/FriendsBlockingSchemaIntegrationTests.cs` |

## Remaining Risks / Notes
- The expression index is invisible to the EF model; if someone regenerates the database purely from the model (e.g. `EnsureCreated` in a fresh environment), the pending-pair uniqueness would be missing until the migration runs. Migrations are the only supported path (consistent with project practice).
- `LEAST`/`GREATEST` are PostgreSQL-specific; the schema is already PostgreSQL-only (Npgsql), so no portability concern.
- The 24-hour cooldown after rejection remains application logic (FriendService, out of scope).
- Per instruction, **FriendService was not implemented** and **M2-T4 was not started**.
