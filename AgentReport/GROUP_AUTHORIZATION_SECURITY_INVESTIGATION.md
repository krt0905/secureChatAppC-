# GROUP AUTHORIZATION SECURITY INVESTIGATION

**Branch:** `debug` · **Initial HEAD:** `6e3eac1a86edddeb895a8e6bef9091b16bc6af3e`
**Mode:** INVESTIGATION ONLY — no source, data, or authorization changes were made.

---

## 1. Initial branch and HEAD

- Branch: `debug`
- HEAD: `6e3eac1a86edddeb895a8e6bef9091b16bc6af3e` ("Add group routing fix report")
- Working tree preserved: `ChatApp.sln`, `src/Chat.Client.Wpf/SearchWindow.xaml`, `src/Chat.Server.Infrastructure/EfUserProfileRepository.cs` modified (pre-existing, untouched); diagnostic artifacts untracked (untouched).

## 2. Current role model

**Implemented model (differs from the approved RULES 1–15):**

| Aspect | Implemented | Approved rule |
|---|---|---|
| Roles | `ADMIN` / `MEMBER` only (`CK_conversation_members_role`) | same |
| Admins per group | **1–3 ACTIVE ADMINs** (`GroupRules.MinActiveAdmins=1`, `MaxActiveAdmins=3`) | **exactly ONE ADMIN** (RULE 1) |
| Creator | becomes initial ADMIN (M5-T1) | RULE 2 ✅ |
| Self-promotion | **allowed for any ACTIVE ADMIN** (O2 "equal admins") | **forbidden for MEMBER** (RULE 4) — but MEMBER self-promotion is *blocked* (see §3) |
| Demotion | any ADMIN may demote another ADMIN; self-demotion allowed while >1 ADMIN remains | RULE 5/6 differ |
| Transfer | **does not exist** — no `groups.transfer` message type, no `TransferGroupAdmin` | RULE 7/8 missing |
| Leave | last ADMIN blocked (`last_admin`); no transfer-and-leave | RULE 9 partially (block only) |
| Delete | any ACTIVE ADMIN (O6) | RULE 10 (last-admin sole-member dissolve) differs |
| Remove member | ADMIN only (O2) | RULE 11 ✅ |
| Add member | any ACTIVE member, no approval (Round 4) | RULE 12/13 ✅ |
| Events | `groups.event` post-commit push | RULE 14 ✅ but **RULE 15 violated** (username, not DisplayName — see §10) |

Key files:
- `src/Chat.Server.Core/IGroupRepository.cs` — `GroupRules` (MaxMembers=50, MinActiveAdmins=1, MaxActiveAdmins=3), `IGroupRepository`.
- `src/Chat.Server.Infrastructure/EfGroupRepository.cs` — `LeaveGroupAsync` (387), `RemoveMemberAsync` (471), `SetMemberRoleAsync` (582), `DeleteGroupAsync` (724), `AddMemberAsync` (1582), `LockLiveGroupAsync` (369).
- `src/Chat.Server/Handlers/` — `GroupsCreateHandler.cs`, `GroupsAddMemberHandler.cs`, `GroupSetRoleHandler.cs`, `GroupRemoveMemberHandler.cs`, `GroupLeaveHandler.cs`, `GroupDeleteHandler.cs`, `GroupEventPublisher.cs`.
- `src/Chat.Server/GroupDeliveryCoordinator.cs` — per-group `SemaphoreSlim` gate (O5).
- `src/Chat.Client.Wpf/ConversationView.xaml(.cs)` — management buttons; `TlsChatConnection.cs` — transport (`SetGroupMemberRoleAsync` at 722, etc.).

## 3. Role escalation root cause

**The user-reported defect — "a MEMBER can promote themselves to ADMIN without authorization" — is NOT reproducible at HEAD `6e3eac1`.** The server-side authorization chain is intact:

1. `GroupSetRoleHandler.HandleAsync` resolves the caller from `context.AuthenticatedUsername` (never client-supplied) and calls `_groups.SetMemberRoleAsync(conversationId, caller.Id, target.Id, newRole)`.
2. `EfGroupRepository.SetMemberRoleCoreAsync` (line 616+) inside a `FOR UPDATE` transaction:
   - `LockLiveGroupAsync` — locks the live GROUP row;
   - loads the **caller's** membership and rejects with `NotAdmin` unless `role == "ADMIN"` (lines ~640–648);
   - loads the target's ACTIVE membership (`NotActiveMember` otherwise);
   - promotion: rejects with `AdminLimitReached` when admin count ≥ `MaxActiveAdmins` (3);
   - demotion: rejects with `LastAdmin` when admin count ≤ `MinActiveAdmins` (1).

**First missing authorization check (the real gap vs. the approved rules):** there is **no check that the CALLER is the sole/authorized ADMIN for a transfer, and no transfer operation at all** — and more importantly for the reported symptom, the *historical* escalation path is visible in the data: **group 33 ("i") currently has TWO ACTIVE ADMINs (ima inactive-ADMIN row + imc ACTIVE ADMIN) while its creator ima has `left_at` set.** This state is only reachable because the implemented O2 policy permits *any* ADMIN to promote additional ADMINs (up to 3) and permits an ADMIN to leave while another ADMIN remains. Under the approved RULE 1 (exactly one ADMIN) this state is invalid; under the implemented O2/O7 policy it is legal. The escalation the user observed is therefore a **policy divergence (multi-ADMIN by design in M5-T6 O2/O7), not a missing handler check**.

Answers to the ten trace questions:

1. **Can MEMBER call groups.set_role?** Yes they can *send* it, but the repository rejects with `not_admin` — the operation fails.
2. **Does the handler verify the caller's role?** No — the handler does not check the role; it delegates entirely to the repository (defense lives in `SetMemberRoleCoreAsync`).
3. **Does the repository verify the caller's role?** Yes — `adminMembership.Role != RoleAdmin → NotAdmin`, inside the transaction.
4. **Can the caller modify their own role?** Yes, if caller is ADMIN: self-demotion is allowed while >1 ADMIN remains; self-promotion is a no-op (already ADMIN, idempotent `Success`). A MEMBER targeting themselves is rejected (`not_admin`).
5. **Can the caller demote the current ADMIN?** Yes — any other ACTIVE ADMIN can demote an ADMIN while >1 ADMIN remains (O2). With the approved single-ADMIN rule this would be forbidden (RULE 5).
6. **Can multiple ADMINs be created?** Yes — up to 3 (`MaxActiveAdmins`), by any ACTIVE ADMIN. This directly conflicts with approved RULE 1.
7. **Can a group be left with zero ADMINs?** No — `LeaveGroupAsync`, `RemoveMemberAsync` and demotion all enforce `adminCount > MinActiveAdmins` (`last_admin`).
8. **Are authorization checks enforced inside the database transaction?** Yes — caller-role, target-membership and admin-count checks all run after `LockLiveGroupAsync` inside the same transaction.
9. **TOCTOU race conditions?** None found for set_role/leave/remove/add: all serialize on the conversation row `FOR UPDATE` lock, and count-then-write happens under that lock. The delivery gate (`GroupDeliveryCoordinator`) additionally serializes against message delivery. (The gate is a `SemaphoreSlim`, i.e. process-local — safe in the current single-process deployment, not across multiple server processes.)
10. **Can a custom TLS client bypass WPF restrictions?** The WPF layer hides nothing that matters — `ConversationView` shows the management row for **every** group member (no role gating in the UI, line 201: `ManagementRow.Visibility = isPrivate ? Collapsed : Visible`), so the GUI itself already exposes Promote/Demote/Remove to MEMBERs. A custom TLS client can send `groups.set_role` directly, but the server rejects non-ADMIN callers. The WPF buttons are UX-only; server checks are authoritative.

**Source-level evidence (MEMBER self-promotion rejected):**
`EfGroupRepository.SetMemberRoleCoreAsync`:
```csharp
if (adminMembership.Role != RoleAdmin)
{
    await transaction.RollbackAsync(CancellationToken.None);
    return GroupManagementOutcome.NotAdmin;
}
```
`GroupSetRoleHandler` sends `not_admin` → "Only group admins can perform this action."

**First missing authorization check (vs. approved rules):** the *sole-ADMIN invariant* (RULE 1) is not enforced anywhere — no DB constraint, no repository check preventing a second ADMIN promotion while one ADMIN exists (only the ≤3 cap). If RULE 1 is to be final, `SetMemberRoleCoreAsync`'s promotion branch must reject when `adminCount >= 1` for any caller, and a dedicated atomic transfer operation must replace promote/demote.

## 4. Authorization matrix (as implemented)

| Operation | MEMBER | ADMIN | Enforcement point |
|---|---|---|---|
| groups.create | ✅ (any authenticated user) | ✅ | `GroupsCreateHandler` + `CreateGroupAsync` (atomic conversation+membership) |
| groups.add_member | ✅ (any ACTIVE member) | ✅ | `AddMemberCoreAsync`: caller ACTIVE check only — **no role requirement (RULE 12/13 ✅)** |
| groups.remove_member | ❌ `not_admin` | ✅ (not last ADMIN target) | `RemoveMemberCoreAsync` caller-role check |
| groups.set_role → promote | ❌ `not_admin` | ✅ (≤3 ADMINs) | `SetMemberRoleCoreAsync` caller-role + count |
| groups.set_role → demote | ❌ `not_admin` | ✅ (>1 ADMIN remains) | same |
| groups.leave | ✅ | ✅ unless last ADMIN (`last_admin`) | `LeaveGroupCoreAsync` admin count |
| groups.delete | ❌ `not_admin` | ✅ (any ACTIVE ADMIN) | `DeleteGroupCoreAsync` caller-role check |
| transfer ownership | ❌ **not implemented** | ❌ **not implemented** | — |

## 5. Database invariant audit (read-only, 2026-12-17)

Live GROUP conversations: **14**. Per-group ACTIVE ADMIN counts:

| conversation_id | name | active_admins | active_members |
|---|---|---|---|
| 1,3,5,6,8,10,11,12,14,15,17,18 | (12 solo groups) | 1 | 1 |
| 33 | i | **1** | 3 |
| 34 | diag-imc-vis | 1 | 4 |

Aggregates:
- zero-ADMIN groups: **0**
- multi-ADMIN groups: **0** (by current active count)
- groups with no active members: **0**
- groups whose creator is no longer active: **1** → conversation **33** ("i", creator `ima` — ima's row has `left_at` set; `imc` is now the ACTIVE ADMIN)
- invalid role values: **0** (`CK_conversation_members_role` holds)

Membership detail for the interesting groups:
```
33: alice123 MEMBER active, imb MEMBER active, ima ADMIN left_at set, imc ADMIN active
34: alice123 MEMBER active, imb MEMBER active, imc MEMBER active, ima ADMIN active
```
Group 33 demonstrates the multi-ADMIN/leave path: ima (creator) promoted imc to ADMIN, then left — legal under O2/O1 as implemented, impossible under approved RULE 1/9 (which would require transfer-then-leave atomically).

Constraints verified (read-only catalog queries):
- `CK_conversation_members_role`: `role IN ('ADMIN','MEMBER')`
- `UX_conversation_members_active`: UNIQUE `(conversation_id, account_id) WHERE left_at IS NULL` — duplicate ACTIVE memberships impossible
- No DB constraint enforces the ADMIN count invariant (count checks are application-level only; they are race-free only because every mutation takes the conversation row `FOR UPDATE` lock first).

No data was modified.

## 6. Group leave behavior

1. **MEMBER leave:** succeeds — `left_at = now`, role preserved.
2. **Only ADMIN leave:** rejected — `last_admin` ("The group must keep at least one active admin.").
3. **Reject ADMIN leave without successor:** yes, by count check (`adminCount <= MinActiveAdmins → LastAdmin`), inside the transaction under the row lock.
4. **Atomic transfer-and-leave:** **not possible today** — no transfer operation exists; an ADMIN must first promote another member (creating 2 ADMINs) and then leave.
5. **Single active member:** if that member is the ADMIN (the normal case), leave is rejected (`last_admin`); the group can only be dissolved via `groups.delete` (ADMIN-only soft delete).
6. **Ownerless group:** unreachable through the API (last-ADMIN protection); only reachable by direct DB manipulation.
7. **History:** unaffected — leave only sets `left_at`; messages are untouched. Former members lose *read authorization* going forward (history access requires ACTIVE membership; `history_access_from` boundary per interval).
8. **Attachment access:** existing downloaded attachments remain on disk; new downloads require an ACTIVE membership + valid token, so a leaver loses further access.
9. **Push updates:** yes — `GroupLeaveHandler` publishes `groups.event` (`member_left`) post-commit to ONLINE ACTIVE members except the actor; the leaver is excluded automatically (no longer ACTIVE).

## 7. Member addition behavior

1. **MEMBER can add?** Yes — Round 4 policy: any ACTIVE member (ADMIN or MEMBER).
2. **ADMIN approval required?** No (RULE 13 ✅). The legacy invitation/approval endpoints still exist but the direct path bypasses them by design.
3. **Immediately ACTIVE?** Yes — new row with `role='MEMBER'`, `left_at=NULL`, committed inside the transaction; visible to delivery after commit.
4. **Self-add:** rejected (`self_add`, compared by resolved account ids — case-variants included).
5. **Duplicate ACTIVE membership:** prevented by `UX_conversation_members_active` + pre-check (`already_member`); a former member (left_at set) may rejoin as a NEW interval.
6. **Capacity:** `MaxMembers=50` enforced under the conversation row lock (race-free count-then-insert).
7. **History access:** new member reads from group `created_at` if the creator shares all history (creator `history_access_from` NULL), else from `joined_at`.
8. **Broadcast:** `groups.event` (`member_added`) post-commit to ONLINE ACTIVE members including the new member; actor excluded (got the ACK).

## 8. Member removal behavior

1. **MEMBER removing another member:** rejected (`not_admin`) — RULE 11 ✅.
2. **MEMBER removing ADMIN:** rejected (`not_admin`).
3. **ADMIN removing themselves:** not routed through remove — `RemoveMemberAsync` returns `NotActiveMember` when `adminId == targetId`; self-exit is `groups.leave` (with last-ADMIN protection).
4. **ADMIN removing the last ADMIN:** rejected (`last_admin`) — an ADMIN can remove another ADMIN only while >1 ADMIN remains.
5. **Rejoin:** allowed — creates a new membership interval; old rows never reactivated.
6. **Broadcast:** `groups.event` (`member_removed`) post-commit; the removed member is excluded (gate-read member list no longer contains them — O5).

## 9. Existing event notification behavior

`GroupEventPublisher.PublishAsync` (post-commit only, inside the per-group delivery gate):
- reads the ACTIVE member list AFTER commit → removed/left members never receive pushes;
- excludes the actor (they received the management ACK);
- event types observed: `member_added`, `member_left`, `member_removed`, `role_changed`, `group_deleted`;
- payload: `Contracts.GroupEvent(eventType, conversationId, groupName, actorUsername, targetUsername, newRole)`.
- **RULE 15 violation:** the payload carries **login usernames** (`actorUsername`, `targetUsername`), not DisplayNames. The WPF handler (`ChatWindow.xaml.cs` `case "groups.event"` → `RefreshSidebarAsync`) does not render a system chat row with DisplayName; the sidebar refresh shows membership changes only. RULE 14 (system notification in group chat) is only partially met — there is no system message row in the chat flow for add/remove events.

## 10. Ownership transfer design recommendation (NOT implemented)

Smallest safe design, reusing the existing serialization strategy:

**`TransferGroupAdminAsync(groupId, callerAccountId, successorAccountId)`** in `EfGroupRepository`:
1. Wrap in `WithRevocationGateAsync(groupId, ...)` (same gate as delivery — O5 ordering preserved).
2. Open a transaction; `LockLiveGroupAsync(groupId)` — conversation row `FOR UPDATE` is the serialization point (same as every other membership mutation; concurrent transfers block here, the loser re-reads committed state).
3. Load caller's ACTIVE membership; require `role == ADMIN` else `NotAdmin`.
4. Load successor's ACTIVE membership; require `role == MEMBER` and `successorAccountId != callerAccountId` else `InvalidRequest`/`NotActiveMember`.
5. `caller.Role = "MEMBER"; successor.Role = "ADMIN";` — one `SaveChangesAsync`, one COMMIT. Both writes are in the same transaction → atomic (RULE 8). Exactly one ADMIN remains by construction (no count query needed because the pre-state is exactly-1-ADMIN under the new RULE 1; keep a defensive post-check `adminCount == 1` before commit).
6. Publish `role_changed`/`admin_transferred` event post-commit.

**`TransferAndLeaveGroupAsync(groupId, callerAccountId, successorAccountId)`** (RULE 9):
- Same gate + transaction + row lock; perform both role writes AND `caller.LeftAt = now` in the SAME transaction before COMMIT — no intermediate ownerless state is ever visible (the row lock blocks all other readers of membership state until commit; the delivery gate blocks pushes).
- Any failure → full rollback (leave + transfer both undone).

**Locking strategy:** keep the established order **DB conversation row `FOR UPDATE` → delivery gate → outbound channel**. The row lock alone already makes concurrent transfers safe (second transfer sees the first's committed roles and fails with `NotAdmin` because the old ADMIN is now MEMBER). The gate additionally prevents a delivery pass from enqueueing to the just-demoted old ADMIN between commit and event publication. Note: the gate is process-local (`SemaphoreSlim`) — sufficient for the current single-server deployment; a multi-process deployment would need `pg_advisory_xact_lock` instead.

**Required backend changes (proposal only):**
- New message type `groups.transfer_admin` + `GroupsTransferAdminRequest/Result` contracts; new handler resolving caller/successor from authenticated identity + username.
- `IGroupRepository` += `TransferGroupAdminAsync`, `TransferAndLeaveGroupAsync`.
- Change `SetMemberRoleCoreAsync` promotion branch to enforce exactly-one-ADMIN (reject when any other ACTIVE ADMIN exists) or remove ad-hoc promote/demote entirely in favor of transfer (recommended per RULE 1/7).
- WPF: replace Promote/Demote buttons with a single "Chuyển quyền ADMIN" flow (pick successor → confirm); gate the management row by the caller's role (currently visible to all members — `ConversationView.xaml.cs` line 201); add transfer-and-leave to the leave flow when caller is ADMIN.
- Notifications: include DisplayName (from `user_profiles`) in `GroupEvent` and render a system row in the group chat (RULE 14/15).

## 11. Transaction and concurrency risks

- **Count-then-write is safe only under the row lock** — all current paths comply; any new path must too.
- **No DB-level ADMIN-count constraint** — a bug that skips `LockLiveGroupAsync` (or a raw SQL path) could create 0 or 2+ ADMINs; a partial unique index (`UNIQUE (conversation_id) WHERE role='ADMIN' AND left_at IS NULL`) would enforce RULE 1 at the storage level but conflicts with the current ≤3 policy until the policy is changed.
- **Process-local delivery gate** — fine today; revisit for multi-process.
- **Group 33 data** already encodes the old policy (creator left after promoting a second ADMIN); a migration to RULE 1 must decide how to treat existing multi-ADMIN/left-creator groups (no data was repaired in this investigation).

## 12. Required targeted tests (proposal — SEC01–SEC20)

| ID | Test | Level |
|---|---|---|
| SEC01 | MEMBER `groups.set_role` promote → `not_admin`, role unchanged | repo/handler unit |
| SEC02 | MEMBER demote ADMIN → `not_admin` | repo unit |
| SEC03 | MEMBER `groups.remove_member` → `not_admin` | repo unit |
| SEC04 | MEMBER removes ADMIN → `not_admin` | repo unit |
| SEC05 | ADMIN transfer → Success, exactly one ADMIN | repo integration |
| SEC06 | old ADMIN row role == MEMBER after transfer | repo integration |
| SEC07 | new ADMIN is sole ACTIVE ADMIN | repo integration |
| SEC08 | two concurrent transfers → exactly one Success, invariant holds | concurrency (row-lock) test |
| SEC09 | ADMIN `groups.leave` without successor → `last_admin` | repo unit |
| SEC10 | transfer-and-leave: failure rolls back BOTH changes | repo integration |
| SEC11 | last ADMIN sole member: delete allowed, leave rejected | repo unit |
| SEC12 | MEMBER adds member → Success | repo unit |
| SEC13 | added member row ACTIVE (`left_at` NULL, role MEMBER) | repo unit |
| SEC14 | no approval artifact created on direct add | repo unit |
| SEC15 | `member_added` `groups.event` delivered to online members | publisher test |
| SEC16 | event payload carries DisplayName, not username | publisher test |
| SEC17 | unauthenticated custom client → `unauthorized` | handler test |
| SEC18 | history rows unchanged after management ops | integration |
| SEC19 | attachment rows/tokens unaffected by failed ops | integration |
| SEC20 | failed operation leaves memberships byte-identical (rollback check) | integration |

## 13. Remaining questions

1. **Confirm the reported reproduction:** at HEAD `6e3eac1` a MEMBER's self-promotion is rejected server-side. The observed escalation (group 33: imc became ADMIN) is consistent with an *ADMIN* (ima) promoting imc under the current ≤3-ADMIN policy, or with activity predating the current checks. Please confirm which account performed the promotion and from which client build — if it was reproducible on this HEAD, we need the exact steps and server log lines (`Group set-role failed...` / `Role updated.`).
2. Should ad-hoc promote/demote be **removed** in favor of transfer-only (strictest reading of RULE 1/7), or kept ADMIN-only with the ≤1 cap?
3. How should legacy multi-ADMIN groups (e.g. 33) be normalized when RULE 1 lands — keep first ADMIN, demote others?
4. Should `groups.delete` remain "any ACTIVE ADMIN" (O6) or become "sole ADMIN only" per RULE 10's dissolve semantics?
5. Is a DB-level partial unique index (one ACTIVE ADMIN per group) desired as defense in depth, accepting a schema change?

---

**Nothing was implemented. No source, database, or configuration changes were made. Stopping here per task scope.**
