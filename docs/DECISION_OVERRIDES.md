# Decision overrides and document consistency

**This file overrides conflicting passages in SRS v1.1, SAD v1.0 and SDD v1.0.** Approved later in the conversation; these are NOT implemented merely because they are approved.

| Topic | Current approved rule | Supersedes |
|---|---|---|
| Private chat | Any authenticated user may directly message another, except blocked sender; no friend requirement and no Message Request | SRS/SAD friends-only private messaging text |
| Communication blocking (approved 2026-12-07) | Blocking prevents private communication in BOTH directions: a private message is rejected when EITHER user has blocked the other (IsBlockedAsync(sender, recipient) OR IsBlockedAsync(recipient, sender)). The blocked_users table remains directional — no reverse row is created automatically, and Unblock still removes only the blocker's own row. Applies to both address forms (recipientUsername and conversationId). Blocked messages are never persisted or forwarded; existing conversations and history are untouched. | Earlier M4-T5 directional rule "only recipient-blocks-sender rejects; sender blocking recipient does not prevent the send" |
| Group roles | ADMIN and MEMBER only; equal admins; no OWNER or ownership transfer; last admin cannot leave without replacement | Earlier owner/admin/member designs |
| Group invite | Any member may invite; invitee accepts; admin approves/rejects; admin chooses full history or from join | Earlier admin-direct-add and no-history-by-default descriptions |
| Group membership | Each join is a separate interval; only active members access history from server; rejoin requires approval | Simplified membership models |
| Group history | Admin may share all prior history on approval; otherwise from join; user who left cannot fetch more via server | Earlier unconditional no-prior-history rule |
| Authentication | Server-side in-memory session; new login replaces old; no advanced resume token in Core | Earlier advanced session resume proposal |
| Security | TLS, authentication, authorization; **no E2EE/MLS/DPAPI E2EE keys** | Original SRS v1.0 and early SAD draft |
| Deployment | Self-hosted **Windows PC** (not VPS or Linux VM) | Earlier VPS proposals |
| Data access | EF Core target, incremental migration from existing Npgsql | Existing direct SQL implementation |
| Local settings | Theme, window geometry, sound local; privacy server-side | Earlier server-side theme storage |
| Friend request | Opposite pending request requires explicit accept; rejected request 24-hour cooldown | Earlier friend workflow |
| Messaging | TEXT/ATTACHMENT; 4000 chars; save then ACK then forward; unique operationId; keyset pagination | Earlier global chat behavior |
| Group limits | 50 members/group; soft delete | Unspecified earlier limits |
| Attachment | 100MB streaming, separate TLS channel, SHA-256 integrity, partitioned local storage | Earlier generic file transfer |
| Reaction/read | One emoji per user/message; unread derived from last-read message cursor | Per-message read-state design |
| Priority | P0 Core, P1 later, P2 deferred; auto reconnect P1; 50 concurrent users test target | Original all-P0/P1-mandatory scope |
| Invitation survives inviter leaving (M5-T3-D01, approved) | If the original inviter leaves the group, an existing WAITING_APPROVAL invitation remains valid. An active ADMIN may still approve or reject it. Invitations are NOT automatically cancelled when the inviter leaves; requested_by is historical data only. | Earlier open question "invitation by a member who later leaves" |
| Rejoin history boundary (M5-T3-D02, approved) | When a user rejoins a group with share_all_history = false, the user may access group history only from the latest membership's joined_at timestamp. Previous membership intervals do not grant additional history access. When share_all_history = true, history_access_from = group.created_at. Each rejoin creates a NEW membership interval; old rows are never reactivated. | Earlier open question "history visibility for rejoin with share_all_history=false" |
| Group row-locking convention (M5-T3, approved) | Every membership-mutating group operation (approve, and future leave/remove/role-change/soft-delete) must take SELECT ... FOR UPDATE on the conversations row FIRST (the serialization point), then the group_join_requests conditional UPDATE, then the conversation_members INSERT — a single lock order that prevents deadlocks and makes capacity/state checks race-free. | Earlier uncoordinated per-operation locking |
| Invite acquires the group row lock (M5-T5.1, approved) | `InviteUserAsync` also acquires the conversations row lock (SELECT ... FOR UPDATE) FIRST, inside one explicit transaction: lock → validate (live GROUP, inviter ACTIVE, target exists, target not ACTIVE member, no ACTIVE invitation) → INSERT INVITED row → COMMIT. `InviteUserAsync`, `RespondToInvitationAsync` and `ReviewInvitationAsync` therefore all serialize on the same group row before changing invitation state, so an invitation can never be created for a user who is already an active member (the pre-M5-T5.1 BR-07 pre-check raced a concurrent approval commit and the new INVITED row landed outside the partial unique index UX_group_join_requests_active). Lock order is invariant: conversations FOR UPDATE → group_join_requests → conversation_members. Future Leave/Remove/SoftDelete operations must follow the same convention. No post-commit compensation; no schema changes. | Earlier M5-T3 note that InviteUserAsync stays lock-free |

## Known unresolved design details
- ~~Confirm whether group invitation by a member who later leaves remains actionable; propose a consistent rule before coding.~~ RESOLVED by M5-T3-D01 (see table above).
- ~~Define history visibility for rejoin with `share_all_history=false` and precise timestamp/message-id boundary semantics.~~ RESOLVED by M5-T3-D02 (see table above).
- Define unique private conversation pair enforcement and race handling.
- Define upload staging/metadata cleanup transaction or compensating action.
- Confirm how existing global-chat history migrates: retain legacy room, archive, or migrate only with explicit approval. Do not silently discard it.
- SRS/SAD should be reconciled to these decisions in a later documentation maintenance task; do not silently rewrite approved historical docs during initial audit.
