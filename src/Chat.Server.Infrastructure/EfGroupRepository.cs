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

    public EfGroupRepository(
        IDbContextFactory<ChatDbContext> contextFactory)
    {
        _contextFactory = contextFactory;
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
                r.Status))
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
                r.CreatedAt))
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
            // APPROVED are both impossible. history_access_from per
            // decision M5-T3-D02: group created_at when history is
            // shared, else the new membership's joined_at. Rejoin
            // always creates a NEW interval (old rows are never
            // reactivated — UX_conversation_members_active would
            // also reject that).
            context.ConversationMembers.Add(new ConversationMemberEntity
            {
                ConversationId = conversationId,
                AccountId = invitation.TargetUserId,
                Role = RoleMember,
                JoinedAt = now,
                LeftAt = null,
                HistoryAccessFrom = shareAllHistory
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
}
