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

    // ------------------------------------------------------------------
    // Group invitations (M5-T2, P0 GROUP-01 workflow)
    // ------------------------------------------------------------------

    /// <summary>
    /// True when the conversation is a live (not soft-deleted) GROUP.
    /// Used by both the invite and respond flows (BR-04).
    /// </summary>
    private async Task<bool> IsActiveGroupAsync(
        ChatDbContext context,
        long conversationId,
        CancellationToken cancellationToken)
    {
        return await context.Conversations
            .AsNoTracking()
            .AnyAsync(
                c => c.Id == conversationId &&
                     c.Type == TypeGroup &&
                     c.DeletedAt == null,
                cancellationToken);
    }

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

        // BR-04: only live GROUP conversations accept invitations.
        if (!await IsActiveGroupAsync(context, conversationId, cancellationToken))
            return GroupInviteStatus.GroupNotFound;

        // BR-02/BR-03: the inviter must be an ACTIVE member (either
        // role may invite). A former member (left_at != NULL) fails
        // this check.
        bool inviterIsActive = await context.ConversationMembers
            .AsNoTracking()
            .AnyAsync(
                cm => cm.ConversationId == conversationId &&
                      cm.AccountId == inviterId &&
                      cm.LeftAt == null,
                cancellationToken);

        if (!inviterIsActive)
            return GroupInviteStatus.NotMember;

        // BR-07: the target must not already be an ACTIVE member.
        // A past membership (left_at != NULL) does not block.
        bool targetIsActive = await context.ConversationMembers
            .AsNoTracking()
            .AnyAsync(
                cm => cm.ConversationId == conversationId &&
                      cm.AccountId == targetId &&
                      cm.LeftAt == null,
                cancellationToken);

        if (targetIsActive)
            return GroupInviteStatus.AlreadyMember;

        // BR-06: the target account must exist (FK would also catch
        // this, but the explicit check maps to a clean status).
        bool targetExists = await context.Accounts
            .AsNoTracking()
            .AnyAsync(a => a.Id == targetId, cancellationToken);

        if (!targetExists)
            return GroupInviteStatus.TargetNotFound;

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
            return GroupInviteStatus.Created;
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            // BR-08: two members invited the same target
            // concurrently — UX_group_join_requests_active lets at
            // most one ACTIVE row exist. The database is the final
            // consistency boundary; the loser maps to
            // DuplicateInvitation (never silent data loss, never a
            // leaked SQL error).
            return GroupInviteStatus.DuplicateInvitation;
        }
        catch (DbUpdateException)
        {
            // Any other constraint failure (e.g. FK) — rolled back
            // by disposal; mapped to a generic failure.
            return GroupInviteStatus.Failed;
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

        // Concurrency strategy: a SINGLE conditional UPDATE guarded
        // on status = 'INVITED' (and target_user_id = caller) with an
        // affected-rows check. Two contradictory responses race on
        // the same row-level UPDATE — exactly one UPDATE matches the
        // INVITED guard and commits; the loser observes 0 affected
        // rows and re-reads the row to distinguish NotFound from
        // InvalidState. No unsafe read-then-write window exists.
        //
        // BR-10/BR-11: responded_at = server time; reviewed_by and
        // reviewed_at stay NULL (CK_group_join_requests_review
        // requires them NULL for non-APPROVED/REJECTED statuses).
        // BR-15: no conversation_members row is ever written here.
        int affected = await context.GroupJoinRequests
            .Where(g => g.Id == invitationId &&
                        g.TargetUserId == targetId &&
                        g.Status == StatusInvited)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(g => g.Status, newStatus)
                .SetProperty(g => g.RespondedAt, now),
                cancellationToken);

        if (affected > 0)
        {
            // BR-04: the group must still be a live GROUP conversation
            // when the invitation advances. The conditional UPDATE
            // already committed the response; if the group vanished
            // between invite and respond, roll the response back so
            // the invitation stays INVITED (fail-closed).
            var invitation = await context.GroupJoinRequests
                .AsNoTracking()
                .SingleAsync(g => g.Id == invitationId, cancellationToken);

            if (!await IsActiveGroupAsync(
                    context, invitation.ConversationId, cancellationToken))
            {
                await context.GroupJoinRequests
                    .Where(g => g.Id == invitationId)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(g => g.Status, StatusInvited)
                        .SetProperty(g => g.RespondedAt, (DateTimeOffset?)null),
                        CancellationToken.None);

                return GroupInvitationRespondStatus.GroupNotFound;
            }

            return GroupInvitationRespondStatus.Success;
        }

        // 0 affected rows: either the invitation does not exist / is
        // not addressed to the caller (NotFound), or it is no longer
        // INVITED (InvalidState). Re-read to distinguish — the read
        // is authorization-safe because both outcomes are generic.
        var existing = await context.GroupJoinRequests
            .AsNoTracking()
            .SingleOrDefaultAsync(g => g.Id == invitationId, cancellationToken);

        if (existing is null || existing.TargetUserId != targetId)
            return GroupInvitationRespondStatus.NotFound;

        return GroupInvitationRespondStatus.InvalidState;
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
}
