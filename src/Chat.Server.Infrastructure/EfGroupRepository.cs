using Chat.Server.Core;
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
public sealed class EfGroupRepository : IGroupRepository
{
    private const string TypeGroup = "GROUP";
    private const string RoleAdmin = "ADMIN";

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
}
