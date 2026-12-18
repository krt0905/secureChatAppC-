using Chat.Server.Core;
using Chat.Server.Core.Groups;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Chat.Server.Infrastructure;

/// <summary>
/// EF Core implementation of <see cref="IGroupRepository"/> (M5-T1,
/// P0 GROUP-01). Operates on the existing conversations /
/// conversation_members tables (M2-T2 schema) — no schema changes.
///
/// Atomicity (M5-T1 rules 8/9): the GROUP conversation row and the
/// creator's active ADMIN membership row are inserted in ONE
/// transaction. Any failure (FK violation, constraint violation,
/// connection loss) rolls the transaction back, so a failed creation
/// never leaves an orphan conversation or an orphan membership.
///
/// Schema invariants relied upon (already enforced by the database):
/// - CK_conversations_type: type IN ('PRIVATE', 'GROUP');
/// - CK_conversations_canonical_pair: GROUP rows carry NULL
///   user_low_id/user_high_id;
/// - CK_conversation_members_role: role IN ('ADMIN', 'MEMBER') —
///   an OWNER role is impossible at the database level;
/// - UX_conversation_members_active: at most one ACTIVE membership
///   per (conversation, user).
/// </summary>
public sealed class EfGroupRepository : IGroupRepository, IGroupInvitationRepository
{
    private const string TypeGroup = "GROUP";
    private const string RoleAdmin = "ADMIN";

    private const string StatusInvited = "INVITED";
    private const string StatusWaitingApproval = "WAITING_APPROVAL";
    private const string StatusDeclined = "DECLINED";
    private const string StatusApproved = "APPROVED";
    private const string StatusRejected = "REJECTED";

    private const string RoleMember = "MEMBER";

    private readonly IDbContextFactory<ChatDbContext> _contextFactory;
    private readonly IGroupDeliveryCoordinator _delivery;

    public EfGroupRepository(
        IDbContextFactory<ChatDbContext> contextFactory,
        IGroupDeliveryCoordinator delivery)
    {
        _contextFactory = contextFactory;
        _delivery = delivery;
    }

    public async Task<(GroupCreationStatus Status, CreatedGroup? Group)>
        CreateGroupAsync(
            long creatorAccountId,
            string name,
            CancellationToken cancellationToken = default)
    {
        // Defense in depth: the handler validates too, but the
        // repository must never persist an invalid name.
        string? normalized = GroupRules.NormalizeName(name);

        if (normalized is null)
            return (GroupCreationStatus.InvalidName, null);

        DateTimeOffset now = DateTimeOffset.UtcNow;

        await using var context =
            await _contextFactory.CreateDbContextAsync(cancellationToken);

        await using IDbContextTransaction transaction =
            await context.Database.BeginTransactionAsync(cancellationToken);

        try
        {
            var conversation = new ConversationEntity
            {
                Type = TypeGroup,
                Name = normalized,
                CreatedByAccountId = creatorAccountId,
                CreatedAt = now
                // UserLowId/UserHighId stay NULL for GROUP rows
                // (CK_conversations_canonical_pair).
            };

            context.Conversations.Add(conversation);

            context.ConversationMembers.Add(new ConversationMemberEntity
            {
                Conversation = conversation,
                AccountId = creatorAccountId,
                Role = RoleAdmin,
                JoinedAt = now,
                LeftAt = null
            });

            // Single SaveChanges inside the transaction emits both
            // INSERTs; Commit makes them visible together.
            await context.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);

            return (GroupCreationStatus.Created, new CreatedGroup(
                conversation.Id,
                conversation.Name,
                creatorAccountId,
                conversation.CreatedAt));
        }
        catch (DbUpdateException ex) when (
            ex.InnerException is PostgresException pg &&
            pg.SqlState == PostgresErrorCodes.ForeignKeyViolation)
        {
            // Rollback (implicit on dispose, made explicit for
            // clarity): no orphan conversation, no orphan membership.
            await transaction.RollbackAsync(CancellationToken.None);

            // created_by / account_id FK violation → unknown creator.
            return (GroupCreationStatus.CreatorNotFound, null);
        }
        catch (Exception)
        {
            await transaction.RollbackAsync(CancellationToken.None);
            return (GroupCreationStatus.Failed, null);
        }
    }

    /// <summary>
    /// Round 5: atomic create-with-members. The GROUP conversation,
    /// the creator's ACTIVE ADMIN membership and every selected
    /// member's ACTIVE MEMBER membership are inserted in ONE
    /// transaction — a failure anywhere rolls back everything, so no
    /// partially created group can ever exist. The handler has
    /// already resolved/validated the member ids; the repository
    /// re-checks MaxMembers (50, including the creator) as defense in
    /// depth. FK violations on any membership roll the whole creation
    /// back and surface as CreatorNotFound (unknown account).
    /// </summary>
    public async Task<(GroupCreationStatus Status, CreatedGroup? Group)>
        CreateGroupWithMembersAsync(
            long creatorAccountId,
            string name,
            IReadOnlyList<long> memberAccountIds,
            CancellationToken cancellationToken = default)
    {
        // Defense in depth: the handler validates too, but the
        // repository must never persist an invalid name or an
        // over-limit group.
        string? normalized = GroupRules.NormalizeName(name);

        if (normalized is null)
            return (GroupCreationStatus.InvalidName, null);

        // MaxMembers includes the creator (approved decision:
        // 50 members/group).
        if (memberAccountIds.Count + 1 > GroupRules.MaxMembers)
            return (GroupCreationStatus.Failed, null);

        DateTimeOffset now = DateTimeOffset.UtcNow;

        await using var context =
            await _contextFactory.CreateDbContextAsync(cancellationToken);

        await using IDbContextTransaction transaction =
            await context.Database.BeginTransactionAsync(cancellationToken);

        try
        {
            var conversation = new ConversationEntity
            {
                Type = TypeGroup,
                Name = normalized,
                CreatedByAccountId = creatorAccountId,
                CreatedAt = now
                // UserLowId/UserHighId stay NULL for GROUP rows
                // (CK_conversations_canonical_pair).
            };

            context.Conversations.Add(conversation);

            // Creator: ACTIVE ADMIN with history_access_from NULL
            // (full history — same as M5-T1 creation).
            context.ConversationMembers.Add(new ConversationMemberEntity
            {
                Conversation = conversation,
                AccountId = creatorAccountId,
                Role = RoleAdmin,
                JoinedAt = now,
                LeftAt = null
            });

            // Selected members: ACTIVE MEMBER with history_access_from
            // = group creation time. The group is brand new, so this
            // grants the full (empty) history — identical semantics to
            // the direct-add path for a creator who shares all
            // history. UX_conversation_members_active guarantees at
            // most one ACTIVE row per (conversation, user); the
            // handler already deduplicated the id list.
            foreach (long memberId in memberAccountIds)
            {
                context.ConversationMembers.Add(new ConversationMemberEntity
                {
                    Conversation = conversation,
                    AccountId = memberId,
                    Role = RoleMember,
                    JoinedAt = now,
                    LeftAt = null,
                    HistoryAccessFrom = now
                });
            }

            // Single SaveChanges inside the transaction emits every
            // INSERT; Commit makes them visible together.
            await context.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);

            return (GroupCreationStatus.Created, new CreatedGroup(
                conversation.Id,
                conversation.Name,
                creatorAccountId,
                conversation.CreatedAt));
        }
        catch (DbUpdateException ex) when (
            ex.InnerException is PostgresException pg &&
            pg.SqlState == PostgresErrorCodes.ForeignKeyViolation)
        {
            // Rollback (implicit on dispose, made explicit for
            // clarity): no orphan conversation, no orphan membership —
            // an unknown selected member rolls back the WHOLE group.
            await transaction.RollbackAsync(CancellationToken.None);

            // created_by / account_id FK violation → unknown account.
            return (GroupCreationStatus.CreatorNotFound, null);
        }
        catch (Exception)
        {
            await transaction.RollbackAsync(CancellationToken.None);
            return (GroupCreationStatus.Failed, null);
        }
    }

    public async Task<CreatedGroup?> FindGroupByIdAsync(
        long conversationId,
        CancellationToken cancellationToken = default)
    {
        await using var context =
            await _contextFactory.CreateDbContextAsync(cancellationToken);

        var conversation = await context.Conversations
            .AsNoTracking()
            .SingleOrDefaultAsync(
                c => c.Id == conversationId &&
                     c.Type == TypeGroup &&
                     c.DeletedAt == null,
                cancellationToken);

        if (conversation is null || conversation.Name is null)
            return null;

        return new CreatedGroup(
            conversation.Id,
            conversation.Name,
            conversation.CreatedByAccountId ?? 0,
            conversation.CreatedAt);
    }

    public async Task<string?> GetActiveMemberRoleAsync(
        long conversationId,
        long accountId,
        CancellationToken cancellationToken = default)
    {
        await using var context =
            await _contextFactory.CreateDbContextAsync(cancellationToken);

        var membership = await context.ConversationMembers
            .AsNoTracking()
            .SingleOrDefaultAsync(
                cm => cm.ConversationId == conversationId &&
                      cm.AccountId == accountId &&
                      cm.LeftAt == null,
                cancellationToken);

        return membership?.Role;
    }

    public async Task<int> CountActiveMembersAsync(
        long conversationId,
        CancellationToken cancellationToken = default)
    {
        await using var context =
            await _contextFactory.CreateDbContextAsync(cancellationToken);

        return await context.ConversationMembers
            .AsNoTracking()
            .CountAsync(
                cm => cm.ConversationId == conversationId &&
                      cm.LeftAt == null,
                cancellationToken);
    }

    public async Task<IReadOnlyList<string>> GetActiveMemberUsernamesAsync(
        long conversationId,
        CancellationToken cancellationToken = default)
    {
        await using var context =
            await _contextFactory.CreateDbContextAsync(cancellationToken);

        // Only ACTIVE memberships (left_at IS NULL) resolve to a
        // username — former members are excluded so they never
        // receive a live group push (M5-T4 delivery rule).
        List<string> usernames = await context.ConversationMembers
            .AsNoTracking()
            .Where(cm => cm.ConversationId == conversationId &&
                         cm.LeftAt == null)
            .Select(cm => cm.Account.Username)
            .ToListAsync(cancellationToken);

        return usernames;
    }

    public async Task<DateTimeOffset?> GetActiveMemberHistoryAccessFromAsync(
        long conversationId,
        long accountId,
        CancellationToken cancellationToken = default)
    {
        await using var context =
            await _contextFactory.CreateDbContextAsync(cancellationToken);

        // Only the ACTIVE membership (left_at IS NULL) authorizes
        // history access (M5-T5): former members get null (rejected by
        // the handler) and previous intervals NEVER combine — the
        // boundary always comes from the single active row
        // (decision M5-T3-D02). history_access_from is null for the
        // creator's membership (full history) and set on approval
        // otherwise (group.created_at when shared, joined_at when not).
        var membership = await context.ConversationMembers
            .AsNoTracking()
            .SingleOrDefaultAsync(
                cm => cm.ConversationId == conversationId &&
                      cm.AccountId == accountId &&
                      cm.LeftAt == null,
                cancellationToken);

        return membership?.HistoryAccessFrom;
    }

    // ------------------------------------------------------------------
    // M5-T6: group management & membership revocation
    // ------------------------------------------------------------------
    //
    // Shared concurrency strategy (approved corrected Approach A):
    // every mutation runs BEGIN → FOR UPDATE on the GROUP conversation
    // row (the same serialization point as the M5-T2/M5-T3 invitation
    // paths) → validate → conditional UPDATE → acquire the per-group
    // delivery gate BEFORE COMMIT → COMMIT → release the gate.
    //
    // Lock ordering (task §16): database conversation lock → delivery
    // gate → session outbound channel. The gate is acquired while the
    // FOR UPDATE lock is already held and released after COMMIT, so a
    // delivery pass (which reads the member list inside the gate) can
    // never observe the pre-revocation member list after the
    // revocation became visible (decision O5). The gate is NEVER
    // acquired before the database lock (that would invert the
    // ordering and risk deadlock).

    /// <summary>
    /// Locks the live GROUP conversation row FOR UPDATE inside the
    /// caller's transaction. Returns false (nothing locked) when the
    /// conversation does not exist, is PRIVATE or is soft-deleted.
    /// </summary>
    private async Task<bool> LockLiveGroupAsync(
        ChatDbContext context,
        long conversationId,
        CancellationToken cancellationToken)
    {
        var lockedIds = await context.Database
            .SqlQuery<long>($@"
                SELECT ""Id"" AS ""Value""
                FROM conversations
                WHERE ""Id"" = {conversationId}
                  AND ""type"" = {TypeGroup}
                  AND ""deleted_at"" IS NULL
                FOR UPDATE")
            .ToListAsync(cancellationToken);

        return lockedIds.Count > 0;
    }

    public async Task<GroupManagementOutcome> LeaveGroupAsync(
        long conversationId,
        long accountId,
        CancellationToken cancellationToken = default)
    {
        return await _delivery.WithRevocationGateAsync(
            conversationId,
            async () => await LeaveGroupCoreAsync(
                conversationId, accountId, cancellationToken),
            cancellationToken);
    }

    private async Task<GroupManagementOutcome> LeaveGroupCoreAsync(
        long conversationId,
        long accountId,
        CancellationToken cancellationToken)
    {
        await using var context =
            await _contextFactory.CreateDbContextAsync(cancellationToken);

        await using IDbContextTransaction transaction =
            await context.Database.BeginTransactionAsync(cancellationToken);

        try
        {
            if (!await LockLiveGroupAsync(
                    context, conversationId, cancellationToken))
            {
                await transaction.RollbackAsync(CancellationToken.None);
                return GroupManagementOutcome.GroupNotFound;
            }

            // The caller must have an ACTIVE membership.
            var membership = await context.ConversationMembers
                .SingleOrDefaultAsync(
                    cm => cm.ConversationId == conversationId &&
                          cm.AccountId == accountId &&
                          cm.LeftAt == null,
                    cancellationToken);

            if (membership is null)
            {
                await transaction.RollbackAsync(CancellationToken.None);
                return GroupManagementOutcome.NotMember;
            }

            // O1/O2: the last ACTIVE ADMIN cannot leave while no
            // other ACTIVE ADMIN remains. Count-then-write under the
            // conversation row lock is race-free.
            if (membership.Role == RoleAdmin)
            {
                int adminCount = await context.ConversationMembers
                    .AsNoTracking()
                    .CountAsync(
                        cm => cm.ConversationId == conversationId &&
                              cm.Role == RoleAdmin &&
                              cm.LeftAt == null,
                        cancellationToken);

                if (adminCount <= GroupRules.MinActiveAdmins)
                {
                    await transaction.RollbackAsync(CancellationToken.None);
                    return GroupManagementOutcome.LastAdmin;
                }
            }

            membership.LeftAt = DateTimeOffset.UtcNow;

            await context.SaveChangesAsync(cancellationToken);

            // COMMIT while the delivery gate is held (acquired by the
            // caller before this core method ran): after this commit
            // no delivery pass can see the leaver as ACTIVE (O5).
            await transaction.CommitAsync(cancellationToken);

            return GroupManagementOutcome.Success;
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            return GroupManagementOutcome.Failed;
        }
    }

    public async Task<GroupManagementOutcome> RemoveMemberAsync(
        long conversationId,
        long adminId,
        long targetId,
        CancellationToken cancellationToken = default)
    {
        if (adminId == targetId)
        {
            // Self-removal is LeaveGroupAsync (O1) — never silently
            // rerouted here.
            return GroupManagementOutcome.NotActiveMember;
        }

        return await _delivery.WithRevocationGateAsync(
            conversationId,
            async () => await RemoveMemberCoreAsync(
                conversationId, adminId, targetId, cancellationToken),
            cancellationToken);
    }

    private async Task<GroupManagementOutcome> RemoveMemberCoreAsync(
        long conversationId,
        long adminId,
        long targetId,
        CancellationToken cancellationToken)
    {
        await using var context =
            await _contextFactory.CreateDbContextAsync(cancellationToken);

        await using IDbContextTransaction transaction =
            await context.Database.BeginTransactionAsync(cancellationToken);

        try
        {
            if (!await LockLiveGroupAsync(
                    context, conversationId, cancellationToken))
            {
                await transaction.RollbackAsync(CancellationToken.None);
                return GroupManagementOutcome.GroupNotFound;
            }

            // The caller must be an ACTIVE ADMIN (O2).
            var adminMembership = await context.ConversationMembers
                .AsNoTracking()
                .SingleOrDefaultAsync(
                    cm => cm.ConversationId == conversationId &&
                          cm.AccountId == adminId &&
                          cm.LeftAt == null,
                    cancellationToken);

            if (adminMembership is null)
            {
                await transaction.RollbackAsync(CancellationToken.None);
                return GroupManagementOutcome.NotMember;
            }

            if (adminMembership.Role != RoleAdmin)
            {
                await transaction.RollbackAsync(CancellationToken.None);
                return GroupManagementOutcome.NotAdmin;
            }

            // The target must have an ACTIVE membership.
            var targetMembership = await context.ConversationMembers
                .SingleOrDefaultAsync(
                    cm => cm.ConversationId == conversationId &&
                          cm.AccountId == targetId &&
                          cm.LeftAt == null,
                    cancellationToken);

            if (targetMembership is null)
            {
                await transaction.RollbackAsync(CancellationToken.None);
                return GroupManagementOutcome.NotActiveMember;
            }

            // O2: the last ACTIVE ADMIN cannot be removed while no
            // other ACTIVE ADMIN remains.
            if (targetMembership.Role == RoleAdmin)
            {
                int adminCount = await context.ConversationMembers
                    .AsNoTracking()
                    .CountAsync(
                        cm => cm.ConversationId == conversationId &&
                              cm.Role == RoleAdmin &&
                              cm.LeftAt == null,
                        cancellationToken);

                if (adminCount <= GroupRules.MinActiveAdmins)
                {
                    await transaction.RollbackAsync(CancellationToken.None);
                    return GroupManagementOutcome.LastAdmin;
                }
            }

            targetMembership.LeftAt = DateTimeOffset.UtcNow;

            await context.SaveChangesAsync(cancellationToken);

            // COMMIT while the delivery gate is held (O5).
            await transaction.CommitAsync(cancellationToken);

            return GroupManagementOutcome.Success;
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            return GroupManagementOutcome.Failed;
        }
    }

    public async Task<GroupManagementOutcome> SetMemberRoleAsync(
        long conversationId,
        long adminId,
        long targetId,
        string newRole,
        CancellationToken cancellationToken = default)
    {
        // Single-ADMIN ownership model: ad-hoc promote/demote is
        // DISABLED. No protocol path may create a second ADMIN or
        // demote the only ADMIN — ownership changes exclusively via
        // TransferAdminAsync (atomic swap). Rejected before touching
        // the database; the outcome maps to unsupported_operation.
        await Task.CompletedTask;
        return GroupManagementOutcome.InvalidRole;
    }

    // SetMemberRoleCoreAsync was removed with the ad-hoc promote/demote
    // workflow (single-ADMIN ownership model). Ownership changes
    // exclusively via TransferAdminAsync.

    public async Task<GroupManagementOutcome> DeleteGroupAsync(
        long conversationId,
        long adminId,
        CancellationToken cancellationToken = default)
    {
        return await _delivery.WithRevocationGateAsync(
            conversationId,
            async () => await DeleteGroupCoreAsync(
                conversationId, adminId, cancellationToken),
            cancellationToken);
    }

    private async Task<GroupManagementOutcome> DeleteGroupCoreAsync(
        long conversationId,
        long adminId,
        CancellationToken cancellationToken)
    {
        await using var context =
            await _contextFactory.CreateDbContextAsync(cancellationToken);

        await using IDbContextTransaction transaction =
            await context.Database.BeginTransactionAsync(cancellationToken);

        try
        {
            if (!await LockLiveGroupAsync(
                    context, conversationId, cancellationToken))
            {
                await transaction.RollbackAsync(CancellationToken.None);
                return GroupManagementOutcome.GroupNotFound;
            }

            // O6: any ACTIVE ADMIN may delete the group.
            var adminMembership = await context.ConversationMembers
                .AsNoTracking()
                .SingleOrDefaultAsync(
                    cm => cm.ConversationId == conversationId &&
                          cm.AccountId == adminId &&
                          cm.LeftAt == null,
                    cancellationToken);

            if (adminMembership is null)
            {
                await transaction.RollbackAsync(CancellationToken.None);
                return GroupManagementOutcome.NotMember;
            }

            if (adminMembership.Role != RoleAdmin)
            {
                await transaction.RollbackAsync(CancellationToken.None);
                return GroupManagementOutcome.NotAdmin;
            }

            // Soft delete: deleted_at = now. Message history and
            // terminal join requests are preserved (O4/O6).
            await context.Database
                .ExecuteSqlAsync($@"
                    UPDATE conversations
                    SET ""deleted_at"" = NOW()
                    WHERE ""Id"" = {conversationId}",
                    cancellationToken);

            // O4: pending INVITED/WAITING_APPROVAL requests become
            // CANCELLED atomically with the delete. CK_group_join_requests_review
            // requires reviewer metadata only for APPROVED/REJECTED,
            // so CANCELLED keeps reviewed_by/reviewed_at NULL.
            await context.Database
                .ExecuteSqlAsync($@"
                    UPDATE group_join_requests
                    SET ""status"" = 'CANCELLED'
                    WHERE ""conversation_id"" = {conversationId}
                      AND ""status"" IN ({StatusInvited}, {StatusWaitingApproval})",
                    cancellationToken);

            // COMMIT while the delivery gate is held (O5): after the
            // delete commits, no delivery pass can enqueue to any
            // member of this group (the conversation row no longer
            // satisfies the live-GROUP predicate).
            await transaction.CommitAsync(cancellationToken);

            return GroupManagementOutcome.Success;
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            return GroupManagementOutcome.Failed;
        }
    }

    // ------------------------------------------------------------------
    // Single-ADMIN ownership model: explicit ownership transfer
    // ------------------------------------------------------------------

    public async Task<GroupManagementOutcome> TransferAdminAsync(
        long conversationId,
        long callerAccountId,
        long successorAccountId,
        bool leaveAfterTransfer,
        CancellationToken cancellationToken = default)
    {
        // RULE 7: the successor cannot be the caller (a transfer to
        // self is a no-op at best and an invariant break at worst).
        if (callerAccountId == successorAccountId)
            return GroupManagementOutcome.InvalidRequest;

        return await _delivery.WithRevocationGateAsync(
            conversationId,
            async () => await TransferAdminCoreAsync(
                conversationId, callerAccountId, successorAccountId,
                leaveAfterTransfer, cancellationToken),
            cancellationToken);
    }

    private async Task<GroupManagementOutcome> TransferAdminCoreAsync(
        long conversationId,
        long callerAccountId,
        long successorAccountId,
        bool leaveAfterTransfer,
        CancellationToken cancellationToken)
    {
        await using var context =
            await _contextFactory.CreateDbContextAsync(cancellationToken);

        await using IDbContextTransaction transaction =
            await context.Database.BeginTransactionAsync(cancellationToken);

        try
        {
            if (!await LockLiveGroupAsync(
                    context, conversationId, cancellationToken))
            {
                await transaction.RollbackAsync(CancellationToken.None);
                return GroupManagementOutcome.GroupNotFound;
            }

            // The caller must be the current ACTIVE ADMIN.
            var callerMembership = await context.ConversationMembers
                .SingleOrDefaultAsync(
                    cm => cm.ConversationId == conversationId &&
                          cm.AccountId == callerAccountId &&
                          cm.LeftAt == null,
                    cancellationToken);

            if (callerMembership is null)
            {
                await transaction.RollbackAsync(CancellationToken.None);
                return GroupManagementOutcome.NotMember;
            }

            if (callerMembership.Role != RoleAdmin)
            {
                await transaction.RollbackAsync(CancellationToken.None);
                return GroupManagementOutcome.NotAdmin;
            }

            // The successor must be an ACTIVE MEMBER (RULE 7). An
            // ADMIN successor is rejected — the single-ADMIN model
            // has no second ADMIN to merge with.
            var successorMembership = await context.ConversationMembers
                .SingleOrDefaultAsync(
                    cm => cm.ConversationId == conversationId &&
                          cm.AccountId == successorAccountId &&
                          cm.LeftAt == null,
                    cancellationToken);

            if (successorMembership is null)
            {
                await transaction.RollbackAsync(CancellationToken.None);
                return GroupManagementOutcome.NotActiveMember;
            }

            if (successorMembership.Role != RoleMember)
            {
                await transaction.RollbackAsync(CancellationToken.None);
                return GroupManagementOutcome.NotActiveMember;
            }

            // Exactly-one-ACTIVE-ADMIN invariant (RULE 1): the caller
            // must be the ONLY ACTIVE ADMIN. Count-then-write under
            // the conversation row lock is race-free.
            int adminCount = await context.ConversationMembers
                .AsNoTracking()
                .CountAsync(
                    cm => cm.ConversationId == conversationId &&
                          cm.Role == RoleAdmin &&
                          cm.LeftAt == null,
                    cancellationToken);

            if (adminCount != 1)
            {
                await transaction.RollbackAsync(CancellationToken.None);
                return GroupManagementOutcome.AdminLimitReached;
            }

            // SAFE UPDATE ORDER (partial unique index
            // UX_conversation_members_single_admin on
            // (conversation_id) WHERE role='ADMIN' AND left_at IS
            // NULL): demote the old ADMIN FIRST, then promote the
            // successor. Between the two SaveChanges the group has
            // ZERO ACTIVE ADMINs — never two — so the index is never
            // violated inside the transaction. The "at least one
            // ADMIN" invariant is restored by the promotion before
            // COMMIT, so no other transaction can observe the
            // intermediate state (they block on the row lock).
            callerMembership.Role = RoleMember;
            await context.SaveChangesAsync(cancellationToken);

            successorMembership.Role = RoleAdmin;

            if (leaveAfterTransfer)
            {
                // Transfer-and-leave (RULE 9): the old ADMIN's
                // membership closes in the SAME transaction — no
                // intermediate ownerless state is ever visible.
                callerMembership.LeftAt = DateTimeOffset.UtcNow;
            }

            await context.SaveChangesAsync(cancellationToken);

            // COMMIT while the delivery gate is held (O5).
            await transaction.CommitAsync(cancellationToken);

            return GroupManagementOutcome.Success;
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            return GroupManagementOutcome.Failed;
        }
    }

    // ------------------------------------------------------------------
    // Group invitations (M5-T2, P0 GROUP-01 workflow)
    // ------------------------------------------------------------------

    public async Task<GroupInviteStatus> InviteUserAsync(
        long conversationId,
        long inviterId,
        long targetId,
        CancellationToken cancellationToken = default)
    {
        if (inviterId == targetId)
            return GroupInviteStatus.SelfInvite;

        await using var context =
            await _contextFactory.CreateDbContextAsync(cancellationToken);

        // Concurrency strategy (M5-T5.1): the GROUP conversation row
        // is locked FOR UPDATE FIRST — the same serialization point
        // and lock order as RespondToInvitationAsync and
        // ReviewInvitationAsync (conversations row → group_join_requests
        // → conversation_members). Before this fix the BR-07
        // target-active pre-check ran unlocked and could race a
        // concurrent approval: the approval committed (target became
        // an ACTIVE member, original invitation became terminal
        // APPROVED) between the check and the INSERT, so the new
        // INVITED row landed outside the partial unique index
        // UX_group_join_requests_active (which only covers ACTIVE
        // statuses) and the invite wrongly returned Created for a
        // user who was now an active member. Under the conversation
        // row lock every validation below re-runs AFTER any
        // concurrent approval has committed, so an invitation can
        // never be created for an active member.
        //
        // The transaction is validate-then-write-then-commit: any
        // failure or early return before COMMIT rolls back — nothing
        // was ever written, no post-commit compensation exists.
        await using IDbContextTransaction transaction =
            await context.Database.BeginTransactionAsync(cancellationToken);

        try
        {
            // Step 1: lock the GROUP conversation row FOR UPDATE (the
            // serialization point). The raw query verifies the
            // conversation is a live GROUP (type = 'GROUP',
            // deleted_at IS NULL) and locks the row until COMMIT.
            // No row → missing, PRIVATE or soft-deleted →
            // GroupNotFound (no enumeration). Subsumes the previous
            // unlocked IsActiveGroupAsync check (BR-04).
            var lockedIds = await context.Database
                .SqlQuery<long>($@"
                    SELECT ""Id"" AS ""Value""
                    FROM conversations
                    WHERE ""Id"" = {conversationId}
                      AND ""type"" = {TypeGroup}
                      AND ""deleted_at"" IS NULL
                    FOR UPDATE")
                .ToListAsync(cancellationToken);

            if (lockedIds.Count == 0)
                return GroupInviteStatus.GroupNotFound;

            // Step 2a: BR-02/BR-03 — the inviter must be an ACTIVE
            // member (either role may invite). A former member
            // (left_at != NULL) fails this check.
            bool inviterIsActive = await context.ConversationMembers
                .AsNoTracking()
                .AnyAsync(
                    cm => cm.ConversationId == conversationId &&
                          cm.AccountId == inviterId &&
                          cm.LeftAt == null,
                    cancellationToken);

            if (!inviterIsActive)
                return GroupInviteStatus.NotMember;

            // Step 2b: BR-07 — the target must not already be an
            // ACTIVE member. A past membership (left_at != NULL) does
            // not block. Under the conversation row lock this check
            // can no longer race an approval (M5-T5.1).
            bool targetIsActive = await context.ConversationMembers
                .AsNoTracking()
                .AnyAsync(
                    cm => cm.ConversationId == conversationId &&
                          cm.AccountId == targetId &&
                          cm.LeftAt == null,
                    cancellationToken);

            if (targetIsActive)
                return GroupInviteStatus.AlreadyMember;

            // Step 2c: BR-06 — the target account must exist (FK
            // would also catch this, but the explicit check maps to a
            // clean status).
            bool targetExists = await context.Accounts
                .AsNoTracking()
                .AnyAsync(a => a.Id == targetId, cancellationToken);

            if (!targetExists)
                return GroupInviteStatus.TargetNotFound;

            // Step 2d: BR-08 — at most one ACTIVE invitation per
            // target. Under the conversation row lock this pre-check
            // is race-free (invite-vs-invite serializes); the partial
            // unique index UX_group_join_requests_active remains the
            // database-level backstop.
            bool activeInvitationExists = await context.GroupJoinRequests
                .AsNoTracking()
                .AnyAsync(
                    g => g.ConversationId == conversationId &&
                         g.TargetUserId == targetId &&
                         (g.Status == StatusInvited ||
                          g.Status == StatusWaitingApproval),
                    cancellationToken);

            if (activeInvitationExists)
                return GroupInviteStatus.DuplicateInvitation;

            // Step 3: insert the INVITED row (requested_by = inviter,
            // target_user_id = target — direction preserved).
            var request = new GroupJoinRequestEntity
            {
                ConversationId = conversationId,
                TargetUserId = targetId,
                RequestedBy = inviterId,
                Status = StatusInvited,
                RespondedAt = null,
                ReviewedBy = null,
                ReviewedAt = null,
                ShareAllHistory = false,
                CreatedAt = DateTimeOffset.UtcNow
            };

            context.GroupJoinRequests.Add(request);

            try
            {
                await context.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException ex) when (IsUniqueViolation(ex))
            {
                // BR-08 backstop: the unique index rejected a second
                // ACTIVE invitation. Rolled back by the outer catch —
                // mapped to DuplicateInvitation (never silent data
                // loss, never a leaked SQL error).
                return GroupInviteStatus.DuplicateInvitation;
            }

            // Step 4: COMMIT — the invitation becomes visible
            // together with the released conversation row lock.
            await transaction.CommitAsync(cancellationToken);
            return GroupInviteStatus.Created;
        }
        catch (DbUpdateException)
        {
            // Any other constraint failure (e.g. FK) — rolled back
            // below; mapped to a generic failure.
            await transaction.RollbackAsync(CancellationToken.None);
            return GroupInviteStatus.Failed;
        }
        catch
        {
            // Any storage failure before COMMIT leaves the invitation
            // table exactly as it was.
            await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    public async Task<IReadOnlyList<GroupInvitationSummary>>
        ListIncomingInvitationsAsync(
            long targetId,
            CancellationToken cancellationToken = default)
    {
        await using var context =
            await _contextFactory.CreateDbContextAsync(cancellationToken);

        // Only ACTIVE invitations (status INVITED) appear in the
        // inbox; terminal rows remain in the database as history
        // (BR-13) but are not listed. Cross-user disclosure is
        // impossible: the filter is the caller's own target id.
        var rows = await context.GroupJoinRequests
            .AsNoTracking()
            .Where(g => g.TargetUserId == targetId &&
                        g.Status == StatusInvited)
            .OrderBy(g => g.CreatedAt)
            .ThenBy(g => g.Id)
            .Select(g => new
            {
                g.Id,
                g.ConversationId,
                GroupName = g.Conversation.Name,
                InviterUsername = g.Requester.Username,
                // Username privacy (P0): inviter display name from
                // user_profiles (empty when the profile is absent).
                InviterDisplayName = context.UserProfiles
                    .Where(p => p.UserId == g.RequestedBy)
                    .Select(p => p.DisplayName)
                    .FirstOrDefault() ?? "",
                g.CreatedAt,
                g.Status
            })
            .ToListAsync(cancellationToken);

        return rows
            .Select(r => new GroupInvitationSummary(
                r.Id,
                r.ConversationId,
                r.GroupName ?? string.Empty,
                r.InviterUsername,
                r.CreatedAt,
                r.Status,
                r.InviterDisplayName))
            .ToList();
    }

    public async Task<GroupInvitationRespondStatus> RespondToInvitationAsync(
        long invitationId,
        long targetId,
        bool accept,
        CancellationToken cancellationToken = default)
    {
        await using var context =
            await _contextFactory.CreateDbContextAsync(cancellationToken);

        DateTimeOffset now = DateTimeOffset.UtcNow;
        string newStatus = accept ? StatusWaitingApproval : StatusDeclined;

        // Concurrency strategy (M5-T2.1, corrected in M5-T3 final
        // verification): the invitation re-read, the group-state
        // validation and the conditional UPDATE all run inside ONE
        // explicit database transaction. The UPDATE is still guarded
        // on status = 'INVITED' (and target_user_id = caller) with an
        // affected-rows check, so two contradictory responses race on
        // the same row-level UPDATE — exactly one UPDATE matches the
        // INVITED guard; the loser observes 0 affected rows and
        // re-reads to distinguish NotFound from InvalidState. Because
        // the group check happens BEFORE the UPDATE and inside the
        // same transaction, a failed operation can never leave a
        // partially updated invitation: the transaction is rolled
        // back and nothing was ever written. There is no best-effort
        // compensation after a commit.
        //
        // Locking (M5-T3 final verification): the GROUP conversation
        // row is locked FOR UPDATE FIRST — the same serialization
        // point and lock order as ReviewInvitationAsync (conversations
        // row → group_join_requests UPDATE → conversation_members
        // INSERT). This closes the READ COMMITTED window where a group
        // soft-delete could commit between the old unlocked group
        // check and the UPDATE (the documented M5-T2.1 remaining
        // risk): any future soft-delete that follows the convention
        // (conversations FOR UPDATE first) serializes with this
        // transaction. It also serializes respond-vs-review on the
        // same invitation: the admin's approval either sees the
        // committed WAITING_APPROVAL (legitimate two-phase flow) or
        // the pre-accept INVITED state (InvalidState, zero writes) —
        // never a mixed outcome. The raw query resolves the
        // invitation's conversation, verifies it is a live GROUP
        // (type = 'GROUP', deleted_at IS NULL) and locks the row until
        // COMMIT, subsuming the previous IsActiveGroupAsync check.
        //
        // BR-10/BR-11: responded_at = server time; reviewed_by and
        // reviewed_at stay NULL (CK_group_join_requests_review
        // requires them NULL for non-APPROVED/REJECTED statuses).
        // BR-15: no conversation_members row is ever written here.
        await using IDbContextTransaction transaction =
            await context.Database.BeginTransactionAsync(cancellationToken);

        try
        {
            // Authorization + state pre-check inside the transaction:
            // the invitation must exist and be addressed to the caller
            // (checked before the lock so NotFound keeps precedence
            // over GroupNotFound). Any failure here returns before a
            // single row was touched.
            var invitation = await context.GroupJoinRequests
                .AsNoTracking()
                .SingleOrDefaultAsync(
                    g => g.Id == invitationId,
                    cancellationToken);

            if (invitation is null || invitation.TargetUserId != targetId)
                return GroupInvitationRespondStatus.NotFound;

            // Lock the GROUP conversation row FOR UPDATE (the
            // serialization point; same order as ReviewInvitationAsync).
            // No row → missing, PRIVATE or soft-deleted →
            // GroupNotFound (no enumeration).
            var lockedIds = await context.Database
                .SqlQuery<long>($@"
                    SELECT ""Id"" AS ""Value""
                    FROM conversations
                    WHERE ""Id"" = (SELECT ""conversation_id"" FROM group_join_requests WHERE ""Id"" = {invitationId})
                      AND ""type"" = {TypeGroup}
                      AND ""deleted_at"" IS NULL
                    FOR UPDATE")
                .ToListAsync(cancellationToken);

            if (lockedIds.Count == 0)
                return GroupInvitationRespondStatus.GroupNotFound;

            if (invitation.Status != StatusInvited)
                return GroupInvitationRespondStatus.InvalidState;

            // The transition itself: a single conditional UPDATE
            // guarded on status = 'INVITED'. Under READ COMMITTED two
            // concurrent responses serialize on the row lock; the
            // second one re-evaluates the WHERE clause against the
            // committed new status, matches 0 rows and loses.
            int affected = await context.GroupJoinRequests
                .Where(g => g.Id == invitationId &&
                            g.TargetUserId == targetId &&
                            g.Status == StatusInvited)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(g => g.Status, newStatus)
                    .SetProperty(g => g.RespondedAt, now),
                    cancellationToken);

            if (affected == 0)
            {
                // Lost the race (or raced with a state change): the
                // transaction wrote nothing — dispose rolls it back.
                var existing = await context.GroupJoinRequests
                    .AsNoTracking()
                    .SingleOrDefaultAsync(
                        g => g.Id == invitationId,
                        cancellationToken);

                return existing is null || existing.TargetUserId != targetId
                    ? GroupInvitationRespondStatus.NotFound
                    : GroupInvitationRespondStatus.InvalidState;
            }

            await transaction.CommitAsync(cancellationToken);
            return GroupInvitationRespondStatus.Success;
        }
        catch
        {
            // Any storage failure before COMMIT leaves the invitation
            // exactly as it was — the transaction is rolled back
            // (explicitly here, implicitly by dispose otherwise).
            await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    /// <summary>
    /// True when the DbUpdateException wraps a PostgreSQL unique
    /// violation (SQLSTATE 23505). Used to map the
    /// UX_group_join_requests_active race to DuplicateInvitation.
    /// </summary>
    private static bool IsUniqueViolation(DbUpdateException ex)
    {
        for (Exception? current = ex; current is not null; current = current.InnerException)
        {
            if (current is PostgresException pg &&
                pg.SqlState == "23505")
            {
                return true;
            }
        }

        return false;
    }

    // ------------------------------------------------------------------
    // Admin approval & membership (M5-T3, P0 GROUP-01 workflow)
    // ------------------------------------------------------------------

    /// <inheritdoc />
    public async Task<GroupInvitationDetail?> FindInvitationDetailAsync(
        long invitationId,
        CancellationToken cancellationToken = default)
    {
        await using var context =
            await _contextFactory.CreateDbContextAsync(cancellationToken);

        return await context.GroupJoinRequests
            .AsNoTracking()
            .Where(g => g.Id == invitationId)
            .Select(g => new GroupInvitationDetail(
                g.Id,
                g.ConversationId,
                g.Conversation.Name ?? string.Empty,
                g.TargetUser.Username))
            .SingleOrDefaultAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<GroupApprovalSummary>>
        ListPendingApprovalsAsync(
            long adminId,
            CancellationToken cancellationToken = default)
    {
        await using var context =
            await _contextFactory.CreateDbContextAsync(cancellationToken);

        // Only WAITING_APPROVAL invitations of groups where the
        // caller is an ACTIVE ADMIN appear; queues of other groups
        // are never returned. Decision M5-T3-D01: the invitation
        // remains listed even if its original inviter has since
        // left the group (requested_by is historical data only).
        var rows = await context.GroupJoinRequests
            .AsNoTracking()
            .Where(g => g.Status == StatusWaitingApproval &&
                        g.Conversation.Type == TypeGroup &&
                        g.Conversation.DeletedAt == null &&
                        g.Conversation.Members.Any(m =>
                            m.AccountId == adminId &&
                            m.Role == RoleAdmin &&
                            m.LeftAt == null))
            .OrderBy(g => g.CreatedAt)
            .ThenBy(g => g.Id)
            .Select(g => new
            {
                g.Id,
                g.ConversationId,
                GroupName = g.Conversation.Name,
                InvitedUsername = g.TargetUser.Username,
                InviterUsername = g.Requester.Username,
                // Username privacy (P0): display names from
                // user_profiles (empty when the profile is absent).
                InvitedDisplayName = context.UserProfiles
                    .Where(p => p.UserId == g.TargetUserId)
                    .Select(p => p.DisplayName)
                    .FirstOrDefault() ?? "",
                InviterDisplayName = context.UserProfiles
                    .Where(p => p.UserId == g.RequestedBy)
                    .Select(p => p.DisplayName)
                    .FirstOrDefault() ?? "",
                g.CreatedAt
            })
            .ToListAsync(cancellationToken);

        return rows
            .Select(r => new GroupApprovalSummary(
                r.Id,
                r.ConversationId,
                r.GroupName ?? string.Empty,
                r.InvitedUsername,
                r.InviterUsername,
                r.CreatedAt,
                r.InvitedDisplayName,
                r.InviterDisplayName))
            .ToList();
    }

    public async Task<GroupApprovalStatus> ReviewInvitationAsync(
        long invitationId,
        long adminId,
        bool approve,
        bool shareAllHistory,
        CancellationToken cancellationToken = default)
    {
        await using var context =
            await _contextFactory.CreateDbContextAsync(cancellationToken);

        DateTimeOffset now = DateTimeOffset.UtcNow;

        // Concurrency strategy (M5-T3): the GROUP conversation row is
        // the SERIALIZATION POINT for all membership-mutating
        // operations. SELECT ... FOR UPDATE on conversations takes a
        // row lock held until COMMIT, so two concurrent approvals —
        // of the same or of different invitations — serialize: the
        // second one re-validates AFTER the first committed and sees
        // the new member count / new state. This makes the
        // count-then-insert capacity check race-free (no TOCTOU) and
        // guarantees the group can never exceed 50 active members.
        //
        // LOCKING ORDER (deadlock prevention): every membership-
        // mutating operation must take locks in this single order:
        //   1. conversations row (FOR UPDATE) — always FIRST;
        //   2. group_join_requests row (via the conditional UPDATE);
        //   3. conversation_members INSERT.
        // No operation locks members/requests before the conversation
        // row, so no lock cycle is possible. Future operations
        // (leave, remove, role change, soft delete) MUST take the
        // same conversation-row lock first.
        //
        // The transaction is validate-then-write-then-commit (the
        // M5-T2.1 pattern): any failure or early return before COMMIT
        // rolls back — nothing was ever written, no post-commit
        // compensation exists.
        await using IDbContextTransaction transaction =
            await context.Database.BeginTransactionAsync(cancellationToken);

        try
        {
            // Step 1: lock the GROUP conversation row FOR UPDATE (the
            // serialization point). The raw query resolves the
            // invitation's conversation, verifies it is a live GROUP
            // (type = 'GROUP', deleted_at IS NULL) and locks the row
            // until COMMIT. No row → missing, PRIVATE or soft-deleted
            // → GroupNotFound (no enumeration).
            var lockedIds = await context.Database
                .SqlQuery<long>($@"
                    SELECT ""Id"" AS ""Value""
                    FROM conversations
                    WHERE ""Id"" = (SELECT ""conversation_id"" FROM group_join_requests WHERE ""Id"" = {invitationId})
                      AND ""type"" = {TypeGroup}
                      AND ""deleted_at"" IS NULL
                    FOR UPDATE")
                .ToListAsync(cancellationToken);

            if (lockedIds.Count == 0)
                return GroupApprovalStatus.GroupNotFound;

            long conversationId = lockedIds[0];

            var groupEntity = await context.Conversations
                .SingleAsync(c => c.Id == conversationId, cancellationToken);

            // Step 2a: the caller must be an ACTIVE ADMIN of THIS
            // group (MEMBER, former member and other-group admins
            // all fail identically — no enumeration).
            bool callerIsAdmin = await context.ConversationMembers
                .AnyAsync(cm => cm.ConversationId == conversationId &&
                                cm.AccountId == adminId &&
                                cm.Role == RoleAdmin &&
                                cm.LeftAt == null,
                           cancellationToken);

            if (!callerIsAdmin)
                return GroupApprovalStatus.NotAdmin;

            // Step 2b: the invitation must exist in this group and be
            // WAITING_APPROVAL. Decision M5-T3-D01: the original
            // inviter's current membership is irrelevant — the
            // invitation stays valid even if the inviter left.
            var invitation = await context.GroupJoinRequests
                .SingleOrDefaultAsync(
                    g => g.Id == invitationId &&
                         g.ConversationId == conversationId,
                    cancellationToken);

            if (invitation is null)
                return GroupApprovalStatus.NotFound;

            if (invitation.Status != StatusWaitingApproval)
                return GroupApprovalStatus.InvalidState;

            // Step 2c: the target must not already be an ACTIVE
            // member (a past membership with left_at != NULL does not
            // block — rejoin creates a NEW interval).
            bool targetIsActive = await context.ConversationMembers
                .AnyAsync(cm => cm.ConversationId == conversationId &&
                                cm.AccountId == invitation.TargetUserId &&
                                cm.LeftAt == null,
                           cancellationToken);

            if (targetIsActive)
                return GroupApprovalStatus.AlreadyMember;

            if (!approve)
            {
                // REJECTED: reviewer metadata set, share_all_history
                // forced false (meaningless for a rejected request),
                // NO membership row. The conditional UPDATE guarded
                // on WAITING_APPROVAL makes approve-vs-reject races
                // single-winner.
                int rejected = await context.GroupJoinRequests
                    .Where(g => g.Id == invitationId &&
                                g.Status == StatusWaitingApproval)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(g => g.Status, StatusRejected)
                        .SetProperty(g => g.ReviewedBy, adminId)
                        .SetProperty(g => g.ReviewedAt, now)
                        .SetProperty(g => g.ShareAllHistory, false),
                        cancellationToken);

                if (rejected == 0)
                    return GroupApprovalStatus.InvalidState;

                await transaction.CommitAsync(cancellationToken);
                return GroupApprovalStatus.Success;
            }

            // Steps 3-4: capacity check. Under the conversation-row
            // lock this count-then-insert sequence is race-free: any
            // concurrent approval blocks on the row lock until this
            // transaction commits, then re-validates.
            int activeMembers = await context.ConversationMembers
                .CountAsync(cm => cm.ConversationId == conversationId &&
                                  cm.LeftAt == null,
                            cancellationToken);

            if (activeMembers >= GroupRules.MaxMembers)
                return GroupApprovalStatus.GroupFull;

            // Ban enforcement (approved ban decision): a user with an
            // ACTIVE ban in this group cannot (re-)join via invitation
            // approval until the ADMIN lifts the ban.
            bool targetBanned = await context.GroupBans
                .AsNoTracking()
                .AnyAsync(
                    b => b.ConversationId == conversationId &&
                         b.BannedAccountId == invitation.TargetUserId &&
                         b.UnbannedAt == null,
                    cancellationToken);

            if (targetBanned)
                return GroupApprovalStatus.InvalidState;

            // Step 5: conditional UPDATE to APPROVED with reviewer
            // metadata and the admin's history-sharing choice.
            int affected = await context.GroupJoinRequests
                .Where(g => g.Id == invitationId &&
                            g.Status == StatusWaitingApproval)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(g => g.Status, StatusApproved)
                    .SetProperty(g => g.ReviewedBy, adminId)
                    .SetProperty(g => g.ReviewedAt, now)
                    .SetProperty(g => g.ShareAllHistory, shareAllHistory),
                    cancellationToken);

            if (affected == 0)
                return GroupApprovalStatus.InvalidState;

            // Step 6: the membership row — SAME transaction, so
            // APPROVED-without-membership and membership-without-
            // APPROVED are both impossible. History policy C: a
            // RE-ADDED member (any prior CLOSED membership interval)
            // gets the COMPLETE group history (group created_at),
            // including messages sent while they were not a member.
            // First-time members keep M5-T3-D02 semantics: group
            // created_at when history is shared, else the new
            // membership's joined_at. Rejoin always creates a NEW
            // interval (old rows are never reactivated —
            // UX_conversation_members_active would also reject that).
            bool hasPriorMembership = await context.ConversationMembers
                .AsNoTracking()
                .AnyAsync(
                    cm => cm.ConversationId == conversationId &&
                          cm.AccountId == invitation.TargetUserId &&
                          cm.LeftAt != null,
                    cancellationToken);

            context.ConversationMembers.Add(new ConversationMemberEntity
            {
                ConversationId = conversationId,
                AccountId = invitation.TargetUserId,
                Role = RoleMember,
                JoinedAt = now,
                LeftAt = null,
                HistoryAccessFrom = hasPriorMembership || shareAllHistory
                    ? groupEntity.CreatedAt
                    : now,
                LastReadMessageId = null
            });

            await context.SaveChangesAsync(cancellationToken);

            await transaction.CommitAsync(cancellationToken);
            return GroupApprovalStatus.Success;
        }
        catch
        {
            // Any storage failure before COMMIT leaves the invitation
            // and the membership table exactly as they were.
            await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<GroupSummary>> ListActiveGroupsAsync(
        long accountId,
        CancellationToken cancellationToken = default)
    {
        await using var context =
            await _contextFactory.CreateDbContextAsync(cancellationToken);

        // Every live GROUP conversation where the caller is an ACTIVE
        // member. The caller's own role comes from the membership row;
        // the last-message preview comes from the newest live message
        // in the conversation (any sender). Groups the caller left
        // (left_at IS NOT NULL) and soft-deleted groups are excluded.
        // ConversationEntity has no Messages navigation, so the
        // preview is correlated through the messages set directly.
        //
        // R7-04 (D05/D06 parity): the per-user hide filter now applies
        // to GROUP conversations exactly like the PRIVATE list — a
        // conversation the caller hid stays out of THEIR list until a
        // NEW live message arrives after the hide timestamp. Other
        // members are never affected (the hide row is per
        // (conversation, user)). Memberships and history are untouched.
        //
        // The hide filter is applied in two simple, fully translatable
        // steps (a nested NOT-Any-over-Any inside the membership Where
        // is not translatable by the Npgsql provider): first the
        // newest live message timestamp per conversation, then the
        // caller's hide rows — a hidden conversation stays hidden only
        // while no live message is newer than hidden_at.
        List<GroupSummary> groups = (await context.ConversationMembers
            .AsNoTracking()
            .Where(m =>
                m.AccountId == accountId &&
                m.LeftAt == null &&
                m.Conversation!.Type == TypeGroup &&
                m.Conversation!.DeletedAt == null)
            .Select(m => new
            {
                m.ConversationId,
                m.Role,
                m.Conversation!.Name,
                LastMessageAtUtc = context.Messages
                    .Where(msg =>
                        msg.ConversationId == m.ConversationId &&
                        msg.DeletedAt == null)
                    .OrderByDescending(msg => msg.CreatedAt)
                    .ThenByDescending(msg => msg.Id)
                    .Select(msg => (DateTimeOffset?)msg.CreatedAt)
                    .FirstOrDefault(),
                LastMessagePreview = context.Messages
                    .Where(msg =>
                        msg.ConversationId == m.ConversationId &&
                        msg.DeletedAt == null &&
                        // GROUP SYSTEM NOTIFICATIONS: durable SYSTEM
                        // rows are event records, not chat messages —
                        // never leak their formatted text into the
                        // sidebar preview.
                        msg.MessageType != "SYSTEM")
                    .OrderByDescending(msg => msg.CreatedAt)
                    .ThenByDescending(msg => msg.Id)
                    .Select(msg => msg.Content)
                    .FirstOrDefault()
            })
            .ToListAsync(cancellationToken))
            .Select(g => new GroupSummary(
                g.ConversationId,
                g.Name ?? string.Empty,
                g.Role,
                g.LastMessagePreview,
                g.LastMessageAtUtc))
            .ToList();

        // Caller's hide rows: conversation id → (hidden_at, boundary).
        // Round 7.4: the reappearance comparison uses the SAME
        // per-user deletion boundary as history visibility (newest
        // live message Id > last_hidden_message_id); legacy rows with
        // a NULL boundary keep the Round 6 timestamp comparison.
        Dictionary<long, (DateTimeOffset HiddenAt, long? Boundary)> hides =
            await context.ConversationHides
            .AsNoTracking()
            .Where(h => h.UserId == accountId)
            .Select(h => new { h.ConversationId, h.HiddenAt, h.LastHiddenMessageId })
            .ToDictionaryAsync(
                h => h.ConversationId,
                h => (h.HiddenAt, h.LastHiddenMessageId),
                cancellationToken);

        // Newest live message id per hidden conversation (one query
        // for all hide rows — avoids per-group subqueries). The
        // conversation-id set is materialized first because a
        // Dictionary.ContainsKey predicate is not translatable by the
        // Npgsql provider.
        List<long> hiddenConversationIds = hides.Keys.ToList();

        Dictionary<long, long> newestIds = await context.Messages
            .AsNoTracking()
            .Where(m => m.ConversationId != null &&
                        m.DeletedAt == null &&
                        hiddenConversationIds.Contains(m.ConversationId.Value))
            .GroupBy(m => m.ConversationId!.Value)
            .Select(g => new { ConversationId = g.Key, NewestId = g.Max(m => m.Id) })
            .ToDictionaryAsync(x => x.ConversationId, x => x.NewestId,
                cancellationToken);

        return groups
            // D05/D06 policy: drop a hidden group only while NO live
            // message is newer than the caller's deletion boundary.
            .Where(g =>
            {
                if (!hides.TryGetValue(g.ConversationId, out var hide))
                    return true;

                if (hide.Boundary.HasValue)
                    return newestIds.TryGetValue(
                        g.ConversationId, out long newestId) &&
                        newestId > hide.Boundary.Value;

                // Legacy row: timestamp comparison (Round 6 behavior).
                return (g.LastMessageAtUtc ?? DateTimeOffset.MinValue) >
                    hide.HiddenAt;
            })
            .Select(g => new GroupSummary(
                g.ConversationId,
                g.Name ?? string.Empty,
                g.Role,
                g.LastMessagePreview,
                g.LastMessageAtUtc))
            .OrderByDescending(g => g.LastMessageAtUtc)
            .ThenByDescending(g => g.ConversationId)
            .ToList();
    }

    // ------------------------------------------------------------------
    // Round 4 UI: DIRECT member addition (no invitation/approval)
    // ------------------------------------------------------------------

    /// <inheritdoc />
    public async Task<GroupManagementOutcome> AddMemberAsync(
        long conversationId,
        long callerAccountId,
        long targetAccountId,
        CancellationToken cancellationToken = default)
    {
        // Self-add is rejected before touching the database (BR: the
        // caller cannot add themselves — they are already a member).
        if (callerAccountId == targetAccountId)
            return GroupManagementOutcome.NotActiveMember;

        return await _delivery.WithRevocationGateAsync(
            conversationId,
            async () => await AddMemberCoreAsync(
                conversationId, callerAccountId, targetAccountId,
                cancellationToken),
            cancellationToken);
    }

    private async Task<GroupManagementOutcome> AddMemberCoreAsync(
        long conversationId,
        long callerAccountId,
        long targetAccountId,
        CancellationToken cancellationToken)
    {
        await using var context =
            await _contextFactory.CreateDbContextAsync(cancellationToken);

        DateTimeOffset now = DateTimeOffset.UtcNow;

        // Same serialization point and lock order as every other
        // membership-mutating operation: conversations row FOR UPDATE
        // FIRST, then validate, then INSERT. Two concurrent adds of
        // the same target serialize on the row lock; the loser sees
        // the winner's committed membership and returns AlreadyMember.
        await using IDbContextTransaction transaction =
            await context.Database.BeginTransactionAsync(cancellationToken);

        try
        {
            if (!await LockLiveGroupAsync(
                    context, conversationId, cancellationToken))
            {
                await transaction.RollbackAsync(CancellationToken.None);
                return GroupManagementOutcome.GroupNotFound;
            }

            // Round 4 policy: the caller must be an ACTIVE member
            // (ADMIN or MEMBER — the creator is an ADMIN). A former
            // member (left_at != NULL) fails this check.
            bool callerIsActive = await context.ConversationMembers
                .AsNoTracking()
                .AnyAsync(
                    cm => cm.ConversationId == conversationId &&
                          cm.AccountId == callerAccountId &&
                          cm.LeftAt == null,
                    cancellationToken);

            if (!callerIsActive)
            {
                await transaction.RollbackAsync(CancellationToken.None);
                return GroupManagementOutcome.NotMember;
            }

            // The target must not already be an ACTIVE member. A past
            // membership (left_at != NULL) does not block — rejoin
            // creates a NEW interval (old rows are never reactivated;
            // UX_conversation_members_active would also reject that).
            bool targetIsActive = await context.ConversationMembers
                .AsNoTracking()
                .AnyAsync(
                    cm => cm.ConversationId == conversationId &&
                          cm.AccountId == targetAccountId &&
                          cm.LeftAt == null,
                    cancellationToken);

            if (targetIsActive)
            {
                await transaction.RollbackAsync(CancellationToken.None);
                return GroupManagementOutcome.NotActiveMember;
            }

            // The target account must exist (FK would also catch this,
            // but the explicit check maps to a clean status).
            bool targetExists = await context.Accounts
                .AsNoTracking()
                .AnyAsync(a => a.Id == targetAccountId, cancellationToken);

            if (!targetExists)
            {
                await transaction.RollbackAsync(CancellationToken.None);
                return GroupManagementOutcome.TargetNotFound;
            }

            // Ban enforcement (approved ban decision): a user with an
            // ACTIVE ban in this group cannot be re-added until the
            // ADMIN lifts the ban.
            bool targetBanned = await context.GroupBans
                .AsNoTracking()
                .AnyAsync(
                    b => b.ConversationId == conversationId &&
                         b.BannedAccountId == targetAccountId &&
                         b.UnbannedAt == null,
                    cancellationToken);

            if (targetBanned)
            {
                await transaction.RollbackAsync(CancellationToken.None);
                return GroupManagementOutcome.InvalidRequest;
            }

            // MaxMembers capacity check. Under the conversation-row
            // lock this count-then-insert sequence is race-free: any
            // concurrent add blocks on the row lock until this
            // transaction commits, then re-validates.
            int activeMembers = await context.ConversationMembers
                .CountAsync(
                    cm => cm.ConversationId == conversationId &&
                          cm.LeftAt == null,
                    cancellationToken);

            if (activeMembers >= GroupRules.MaxMembers)
            {
                await transaction.RollbackAsync(CancellationToken.None);
                return GroupManagementOutcome.AdminLimitReached;
            }

            // History policy (decision M5-T3-D02 semantics): the new
            // MEMBER membership reads history from the group's
            // created_at when the group shares all history (the
            // creator's membership has history_access_from NULL = full
            // access), otherwise from the new membership's joined_at.
            var groupEntity = await context.Conversations
                .AsNoTracking()
                .SingleAsync(c => c.Id == conversationId, cancellationToken);

            bool creatorSharesAllHistory = await context.ConversationMembers
                .AsNoTracking()
                .AnyAsync(
                    cm => cm.ConversationId == conversationId &&
                          cm.AccountId == groupEntity.CreatedByAccountId &&
                          cm.Role == RoleAdmin &&
                          cm.LeftAt == null &&
                          cm.HistoryAccessFrom == null,
                    cancellationToken);

            // History policy C (approved decision): a RE-ADDED member
            // (any prior CLOSED membership interval exists) gets access
            // to the COMPLETE group history — including messages sent
            // while they were not a member — regardless of the
            // creator's history-sharing choice. A first-time member
            // keeps the M5-T3-D02 semantics (group created_at when the
            // group shares all history, else the new joined_at).
            bool hasPriorMembership = await context.ConversationMembers
                .AsNoTracking()
                .AnyAsync(
                    cm => cm.ConversationId == conversationId &&
                          cm.AccountId == targetAccountId &&
                          cm.LeftAt != null,
                    cancellationToken);

            DateTimeOffset historyAccessFrom =
                hasPriorMembership || creatorSharesAllHistory
                    ? groupEntity.CreatedAt
                    : now;

            context.ConversationMembers.Add(new ConversationMemberEntity
            {
                ConversationId = conversationId,
                AccountId = targetAccountId,
                Role = RoleMember,
                JoinedAt = now,
                LeftAt = null,
                HistoryAccessFrom = historyAccessFrom,
                LastReadMessageId = null
            });

            try
            {
                await context.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException ex) when (IsUniqueViolation(ex))
            {
                // Backstop: UX_conversation_members_active rejected a
                // concurrent duplicate ACTIVE membership. Rolled back
                // by the outer catch — mapped to a clean outcome.
                await transaction.RollbackAsync(CancellationToken.None);
                return GroupManagementOutcome.NotActiveMember;
            }

            // COMMIT while the delivery gate is held (O5): after this
            // commit the new member is visible to delivery passes.
            await transaction.CommitAsync(cancellationToken);

            return GroupManagementOutcome.Success;
        }
        catch
        {
            // Any storage failure before COMMIT leaves the membership
            // table exactly as it was.
            await transaction.RollbackAsync(CancellationToken.None);
            return GroupManagementOutcome.Failed;
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<GroupMemberDetail>?>
        ListActiveMemberDetailsAsync(
            long conversationId,
            long callerAccountId,
            CancellationToken cancellationToken = default)
    {
        await using var context =
            await _contextFactory.CreateDbContextAsync(cancellationToken);

        // Authorization first: the caller must be an ACTIVE member of
        // a live GROUP. Non-members, former members and PRIVATE or
        // soft-deleted conversations all yield null (no enumeration).
        bool liveGroup = await context.Conversations
            .AsNoTracking()
            .AnyAsync(
                c => c.Id == conversationId &&
                     c.Type == TypeGroup &&
                     c.DeletedAt == null,
                cancellationToken);

        if (!liveGroup)
            return null;

        bool callerIsActive = await context.ConversationMembers
            .AsNoTracking()
            .AnyAsync(
                cm => cm.ConversationId == conversationId &&
                      cm.AccountId == callerAccountId &&
                      cm.LeftAt == null,
                cancellationToken);

        if (!callerIsActive)
            return null;

        // Public data only: username, display name (from the 1:1
        // user_profiles row — AccountEntity carries no display name),
        // role. ADMIN rows first (stable order), then MEMBER rows,
        // both alphabetical.
        List<GroupMemberDetail> members = await context.ConversationMembers
            .AsNoTracking()
            .Where(cm => cm.ConversationId == conversationId &&
                         cm.LeftAt == null)
            .OrderByDescending(cm => cm.Role == RoleAdmin)
            .ThenBy(cm => cm.Account.Username)
            .Select(cm => new GroupMemberDetail(
                cm.Account.Username,
                context.UserProfiles
                    .Where(p => p.UserId == cm.AccountId)
                    .Select(p => p.DisplayName)
                    .FirstOrDefault() ?? string.Empty,
                cm.Role))
            .ToListAsync(cancellationToken);

        return members;
    }

    /// <inheritdoc />
    public async Task<GroupManagementOutcome> BanMemberAsync(
        long conversationId,
        long callerAccountId,
        long targetAccountId,
        string? reason,
        CancellationToken cancellationToken = default)
    {
        if (callerAccountId == targetAccountId)
        {
            // Banning yourself is semantically invalid — leave the
            // group instead (O1).
            return GroupManagementOutcome.InvalidRequest;
        }

        string? normalizedReason = string.IsNullOrWhiteSpace(reason)
            ? null
            : reason.Trim();

        if (normalizedReason is { Length: > 500 })
            return GroupManagementOutcome.InvalidRequest;

        return await _delivery.WithRevocationGateAsync(
            conversationId,
            async () => await BanMemberCoreAsync(
                conversationId, callerAccountId, targetAccountId,
                normalizedReason, cancellationToken),
            cancellationToken);
    }

    private async Task<GroupManagementOutcome> BanMemberCoreAsync(
        long conversationId,
        long callerAccountId,
        long targetAccountId,
        string? reason,
        CancellationToken cancellationToken)
    {
        await using var context =
            await _contextFactory.CreateDbContextAsync(cancellationToken);

        await using IDbContextTransaction transaction =
            await context.Database.BeginTransactionAsync(cancellationToken);

        try
        {
            // Same serialization point and lock order as every other
            // membership-mutating operation: conversations row FOR
            // UPDATE FIRST, then validate, then write.
            if (!await LockLiveGroupAsync(
                    context, conversationId, cancellationToken))
            {
                await transaction.RollbackAsync(CancellationToken.None);
                return GroupManagementOutcome.GroupNotFound;
            }

            // Only an ACTIVE ADMIN may ban (sole-ADMIN ownership
            // model — the approved ban decision).
            var adminMembership = await context.ConversationMembers
                .AsNoTracking()
                .SingleOrDefaultAsync(
                    cm => cm.ConversationId == conversationId &&
                          cm.AccountId == callerAccountId &&
                          cm.LeftAt == null,
                    cancellationToken);

            if (adminMembership is null)
            {
                await transaction.RollbackAsync(CancellationToken.None);
                return GroupManagementOutcome.NotMember;
            }

            if (adminMembership.Role != RoleAdmin)
            {
                await transaction.RollbackAsync(CancellationToken.None);
                return GroupManagementOutcome.NotAdmin;
            }

            // The target account must exist.
            bool targetExists = await context.Accounts
                .AsNoTracking()
                .AnyAsync(a => a.Id == targetAccountId, cancellationToken);

            if (!targetExists)
            {
                await transaction.RollbackAsync(CancellationToken.None);
                return GroupManagementOutcome.TargetNotFound;
            }

            // An already-ACTIVE ban for the same (group, account)
            // pair is rejected — UX_group_bans_active would also
            // reject the duplicate INSERT.
            bool alreadyBanned = await context.GroupBans
                .AsNoTracking()
                .AnyAsync(
                    b => b.ConversationId == conversationId &&
                         b.BannedAccountId == targetAccountId &&
                         b.UnbannedAt == null,
                    cancellationToken);

            if (alreadyBanned)
            {
                await transaction.RollbackAsync(CancellationToken.None);
                return GroupManagementOutcome.InvalidRequest;
            }

            // Another ACTIVE ADMIN cannot be banned (that could
            // orphan the group's administration under the
            // single-ADMIN model).
            bool targetIsAdmin = await context.ConversationMembers
                .AsNoTracking()
                .AnyAsync(
                    cm => cm.ConversationId == conversationId &&
                          cm.AccountId == targetAccountId &&
                          cm.Role == RoleAdmin &&
                          cm.LeftAt == null,
                    cancellationToken);

            if (targetIsAdmin)
            {
                await transaction.RollbackAsync(CancellationToken.None);
                return GroupManagementOutcome.InvalidRequest;
            }

            DateTimeOffset now = DateTimeOffset.UtcNow;

            // The ban INSERT and the membership end are ONE atomic
            // write: either both commit or neither does. A banned
            // user is therefore never left as an ACTIVE member.
            var targetMembership = await context.ConversationMembers
                .SingleOrDefaultAsync(
                    cm => cm.ConversationId == conversationId &&
                          cm.AccountId == targetAccountId &&
                          cm.LeftAt == null,
                    cancellationToken);

            if (targetMembership is not null)
            {
                targetMembership.LeftAt = now;
            }

            context.GroupBans.Add(new GroupBanEntity
            {
                ConversationId = conversationId,
                BannedAccountId = targetAccountId,
                BannedByAccountId = callerAccountId,
                BannedAt = now,
                Reason = reason,
                UnbannedAt = null,
                UnbannedByAccountId = null
            });

            try
            {
                await context.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException ex) when (IsUniqueViolation(ex))
            {
                // Backstop: UX_group_bans_active rejected a
                // concurrent duplicate ACTIVE ban.
                await transaction.RollbackAsync(CancellationToken.None);
                return GroupManagementOutcome.InvalidRequest;
            }

            // COMMIT while the delivery gate is held (O5): after this
            // commit no delivery pass can see the banned user as
            // ACTIVE.
            await transaction.CommitAsync(cancellationToken);

            return GroupManagementOutcome.Success;
        }
        catch
        {
            // Any storage failure before COMMIT leaves memberships
            // and bans exactly as they were.
            await transaction.RollbackAsync(CancellationToken.None);
            return GroupManagementOutcome.Failed;
        }
    }

    /// <inheritdoc />
    public async Task<GroupManagementOutcome> UnbanMemberAsync(
        long conversationId,
        long callerAccountId,
        long targetAccountId,
        CancellationToken cancellationToken = default)
    {
        return await _delivery.WithRevocationGateAsync(
            conversationId,
            async () => await UnbanMemberCoreAsync(
                conversationId, callerAccountId, targetAccountId,
                cancellationToken),
            cancellationToken);
    }

    private async Task<GroupManagementOutcome> UnbanMemberCoreAsync(
        long conversationId,
        long callerAccountId,
        long targetAccountId,
        CancellationToken cancellationToken)
    {
        await using var context =
            await _contextFactory.CreateDbContextAsync(cancellationToken);

        await using IDbContextTransaction transaction =
            await context.Database.BeginTransactionAsync(cancellationToken);

        try
        {
            if (!await LockLiveGroupAsync(
                    context, conversationId, cancellationToken))
            {
                await transaction.RollbackAsync(CancellationToken.None);
                return GroupManagementOutcome.GroupNotFound;
            }

            // Only an ACTIVE ADMIN may unban.
            var adminMembership = await context.ConversationMembers
                .AsNoTracking()
                .SingleOrDefaultAsync(
                    cm => cm.ConversationId == conversationId &&
                          cm.AccountId == callerAccountId &&
                          cm.LeftAt == null,
                    cancellationToken);

            if (adminMembership is null)
            {
                await transaction.RollbackAsync(CancellationToken.None);
                return GroupManagementOutcome.NotMember;
            }

            if (adminMembership.Role != RoleAdmin)
            {
                await transaction.RollbackAsync(CancellationToken.None);
                return GroupManagementOutcome.NotAdmin;
            }

            // The newest ACTIVE ban for the (group, account) pair.
            var activeBan = await context.GroupBans
                .Where(b => b.ConversationId == conversationId &&
                            b.BannedAccountId == targetAccountId &&
                            b.UnbannedAt == null)
                .SingleOrDefaultAsync(cancellationToken);

            if (activeBan is null)
            {
                await transaction.RollbackAsync(CancellationToken.None);
                return GroupManagementOutcome.InvalidRequest;
            }

            activeBan.UnbannedAt = DateTimeOffset.UtcNow;
            activeBan.UnbannedByAccountId = callerAccountId;

            await context.SaveChangesAsync(cancellationToken);

            await transaction.CommitAsync(cancellationToken);

            return GroupManagementOutcome.Success;
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            return GroupManagementOutcome.Failed;
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<GroupBanDetail>?>
        ListBansAsync(
            long conversationId,
            long callerAccountId,
            CancellationToken cancellationToken = default)
    {
        await using var context =
            await _contextFactory.CreateDbContextAsync(cancellationToken);

        // Authorization first: the caller must be an ACTIVE member of
        // a live GROUP. Non-members, former members and PRIVATE or
        // soft-deleted conversations all yield null (no enumeration).
        bool liveGroup = await context.Conversations
            .AsNoTracking()
            .AnyAsync(
                c => c.Id == conversationId &&
                     c.Type == TypeGroup &&
                     c.DeletedAt == null,
                cancellationToken);

        if (!liveGroup)
            return null;

        bool callerIsActive = await context.ConversationMembers
            .AsNoTracking()
            .AnyAsync(
                cm => cm.ConversationId == conversationId &&
                      cm.AccountId == callerAccountId &&
                      cm.LeftAt == null,
                cancellationToken);

        if (!callerIsActive)
            return null;

        // Public data only: username, display name, reason, banned-at.
        List<GroupBanDetail> bans = await context.GroupBans
            .AsNoTracking()
            .Where(b => b.ConversationId == conversationId &&
                        b.UnbannedAt == null)
            .OrderByDescending(b => b.BannedAt)
            .Select(b => new GroupBanDetail(
                b.BannedAccount.Username,
                context.UserProfiles
                    .Where(p => p.UserId == b.BannedAccountId)
                    .Select(p => p.DisplayName)
                    .FirstOrDefault() ?? string.Empty,
                b.Reason,
                b.BannedAt))
            .ToListAsync(cancellationToken);

        return bans;
    }

    /// <inheritdoc />
    public async Task<bool> IsBannedAsync(
        long conversationId,
        long accountId,
        CancellationToken cancellationToken = default)
    {
        await using var context =
            await _contextFactory.CreateDbContextAsync(cancellationToken);

        return await context.GroupBans
            .AsNoTracking()
            .AnyAsync(
                b => b.ConversationId == conversationId &&
                     b.BannedAccountId == accountId &&
                     b.UnbannedAt == null,
                cancellationToken);
    }
}
