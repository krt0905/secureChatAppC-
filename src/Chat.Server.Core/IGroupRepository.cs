namespace Chat.Server.Core;

/// <summary>Outcome of a group-creation attempt (M5-T1, P0
/// GROUP-01, SDD §6 GroupService.CreateGroupAsync).</summary>
public enum GroupCreationStatus
{
    /// <summary>The GROUP conversation and the creator's active ADMIN
    /// membership were created and committed.</summary>
    Created,

    /// <summary>The requested name is invalid (empty, whitespace-only
    /// or longer than <see cref="GroupRules.MaxNameLength"/> after
    /// trimming). Nothing was persisted.</summary>
    InvalidName,

    /// <summary>The creator account does not exist (FK violation on
    /// created_by / account_id). Nothing was persisted.</summary>
    CreatorNotFound,

    /// <summary>The creation failed inside the transaction and was
    /// rolled back — no orphan conversation or membership row exists.
    /// The caller may retry.</summary>
    Failed
}

/// <summary>Approved group policy constants (M5-T1;
/// docs/DECISION_OVERRIDES.md "Group limits: 50 members/group" and
/// the conversations.name column bound).</summary>
public static class GroupRules
{
    /// <summary>Maximum number of ACTIVE members per group (approved
    /// decision: 50 members/group). Creation adds only the creator,
    /// so a new group always starts with 1 active member; the limit
    /// binds future member-add paths (M5-T2+).</summary>
    public const int MaxMembers = 50;

    /// <summary>Maximum group-name length after trimming. Matches the
    /// conversations.name column type varchar(100).</summary>
    public const int MaxNameLength = 100;

    /// <summary>Minimum number of ACTIVE ADMIN members per group
    /// (M5-T6, approved decision O7). The last ACTIVE ADMIN cannot
    /// leave, be removed or be demoted while no other ACTIVE ADMIN
    /// remains (O1/O2).</summary>
    public const int MinActiveAdmins = 1;

    /// <summary>Maximum number of ACTIVE ADMIN members per group
    /// (M5-T6, approved decision O7). Promotion beyond this cap is
    /// rejected with admin_limit_reached.</summary>
    public const int MaxActiveAdmins = 3;

    /// <summary>Validates a group name per the M5-T1 rules: 1..100
    /// characters after trimming, no control characters. Returns the
    /// trimmed name when valid, null otherwise.</summary>
    public static string? NormalizeName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return null;

        string trimmed = name.Trim();

        if (trimmed.Length is < 1 or > MaxNameLength)
            return null;

        if (trimmed.Any(char.IsControl))
            return null;

        return trimmed;
    }
}

/// <summary>A newly created GROUP conversation (M5-T1).</summary>
public sealed record CreatedGroup(
    long ConversationId,
    string Name,
    long CreatorAccountId,
    DateTimeOffset CreatedAtUtc);

/// <summary>
/// One GROUP conversation the caller is an ACTIVE member of
/// (Round 3 UI sidebar). Role is the caller's own role in the group.
/// </summary>
public sealed record GroupSummary(
    long ConversationId,
    string Name,
    string Role,
    string? LastMessagePreview,
    DateTimeOffset? LastMessageAtUtc);

/// <summary>
/// Group persistence contract (M5-T1, P0 GROUP-01). Implemented by
/// <c>EfGroupRepository</c> (Chat.Server.Infrastructure).
///
/// Creation is ATOMIC: the GROUP conversation row and the creator's
/// active ADMIN membership row are written in a single transaction —
/// either both commit or neither does, so a failed creation never
/// leaves an orphan conversation or membership (M5-T1 rules 8/9).
/// GROUP rows carry NULL user_low_id/user_high_id (enforced by
/// CK_conversations_canonical_pair); roles are ADMIN/MEMBER only
/// (CK_conversation_members_role) — there is no OWNER role.
/// </summary>
public interface IGroupRepository
{
    /// <summary>
    /// Creates a GROUP conversation named <paramref name="name"/>
    /// with exactly one active member: <paramref name="creatorAccountId"/>
    /// in the ADMIN role (joined_at = creation time, left_at = NULL).
    /// No other members are added (M5-T1 rule 10). The name must
    /// already be normalized via <see cref="GroupRules.NormalizeName"/>.
    /// </summary>
    Task<(GroupCreationStatus Status, CreatedGroup? Group)> CreateGroupAsync(
        long creatorAccountId,
        string name,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Round 5: creates a GROUP conversation with the creator as
    /// ACTIVE ADMIN and every account in
    /// <paramref name="memberAccountIds"/> as an ACTIVE MEMBER — all
    /// rows in ONE transaction (conversation + every membership commit
    /// together or not at all; a failure leaves no partial group).
    /// The caller (handler) has already validated the name, resolved
    /// the member account ids, rejected duplicates/self-selection and
    /// enforced <see cref="GroupRules.MaxMembers"/> (50, including the
    /// creator); the repository re-checks the count as defense in
    /// depth. History-access semantics match M5-T1: the creator's
    /// membership keeps history_access_from NULL (full history);
    /// selected members get history_access_from = group creation time
    /// (they can read the group's history from its beginning — the
    /// group is brand new, so there is nothing older to exclude).
    /// </summary>
    Task<(GroupCreationStatus Status, CreatedGroup? Group)> CreateGroupWithMembersAsync(
        long creatorAccountId,
        string name,
        IReadOnlyList<long> memberAccountIds,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the live (not soft-deleted) GROUP conversation with
    /// the given id, or null when it does not exist, is PRIVATE, or
    /// is soft-deleted. Used by tests and future group operations.
    /// </summary>
    Task<CreatedGroup?> FindGroupByIdAsync(
        long conversationId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the role of <paramref name="accountId"/>'s ACTIVE
    /// membership ("ADMIN" or "MEMBER") in the given conversation,
    /// or null when the account has no active membership. Used to
    /// verify the creator became ADMIN and to support multiple
    /// admins (equal admins, no OWNER — approved decision).
    /// </summary>
    Task<string?> GetActiveMemberRoleAsync(
        long conversationId,
        long accountId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the number of ACTIVE members (left_at IS NULL) in the
    /// given conversation. Used to verify the max-50 policy headroom
    /// and future member-add paths.
    /// </summary>
    Task<int> CountActiveMembersAsync(
        long conversationId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the usernames of all ACTIVE members (left_at IS NULL)
    /// of the given conversation (M5-T4). Used to resolve online
    /// sessions for group message delivery — former members
    /// (left_at != NULL) are never included, so they can never
    /// receive a live push.
    /// </summary>
    Task<IReadOnlyList<string>> GetActiveMemberUsernamesAsync(
        long conversationId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the ACTIVE membership's history boundary for
    /// <paramref name="accountId"/> in the given conversation (M5-T5).
    /// Null means the caller has NO active membership (non-member or
    /// former member — the handler must reject). A non-null
    /// DateTimeOffset is the inclusive lower bound for readable
    /// messages: null (creator membership) grants full history;
    /// otherwise only messages with created_at &gt;= the boundary are
    /// authorized (decision M5-T3-D02: share_all_history=true →
    /// group.created_at; false → the latest interval's joined_at;
    /// previous intervals never combine).
    /// </summary>
    Task<DateTimeOffset?> GetActiveMemberHistoryAccessFromAsync(
        long conversationId,
        long accountId,
        CancellationToken cancellationToken = default);

    // ------------------------------------------------------------------
    // M5-T6: group management & membership revocation
    // ------------------------------------------------------------------

    /// <summary>
    /// Leaves the group: sets left_at = now on the caller's ACTIVE
    /// membership (M5-T6, O1). The last ACTIVE ADMIN cannot leave
    /// while no other ACTIVE ADMIN remains. The caller must have an
    /// ACTIVE membership; the group must be a live GROUP.
    /// </summary>
    Task<GroupManagementOutcome> LeaveGroupAsync(
        long conversationId,
        long accountId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes another ACTIVE member: sets left_at = now on the
    /// target's ACTIVE membership (M5-T6, O2). The caller must be an
    /// ACTIVE ADMIN; equal ADMINs may remove each other; the last
    /// ACTIVE ADMIN is protected. Self-removal is NOT this method —
    /// it is <see cref="LeaveGroupAsync"/>.
    /// </summary>
    Task<GroupManagementOutcome> RemoveMemberAsync(
        long conversationId,
        long adminId,
        long targetId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Promotes a MEMBER to ADMIN or demotes an ADMIN to MEMBER
    /// (M5-T6, O1/O2/O7). The caller must be an ACTIVE ADMIN.
    /// Promotion is capped at <see cref="GroupRules.MaxActiveAdmins"/>;
    /// demotion (including self-demotion) requires more than
    /// <see cref="GroupRules.MinActiveAdmins"/> remaining ACTIVE
    /// ADMINs. Only the role column changes — joined_at, left_at,
    /// history_access_from and last_read_message_id are preserved.
    /// </summary>
    Task<GroupManagementOutcome> SetMemberRoleAsync(
        long conversationId,
        long adminId,
        long targetId,
        string newRole,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Soft-deletes the GROUP: sets deleted_at = now on the
    /// conversation row and atomically transitions every pending
    /// INVITED/WAITING_APPROVAL join request to CANCELLED (M5-T6,
    /// O4/O6). Terminal requests (DECLINED/APPROVED/REJECTED) and all
    /// message history are preserved. The caller must be an ACTIVE
    /// ADMIN of a live GROUP.
    /// </summary>
    Task<GroupManagementOutcome> DeleteGroupAsync(
        long conversationId,
        long adminId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Single-ADMIN ownership model: transfers ownership from the
    /// current ACTIVE ADMIN (<paramref name="callerAccountId"/>) to
    /// an ACTIVE MEMBER (<paramref name="successorAccountId"/>) in
    /// ONE transaction — old ADMIN becomes MEMBER, successor becomes
    /// ADMIN, exactly one ACTIVE ADMIN remains. When
    /// <paramref name="leaveAfterTransfer"/> is true the old ADMIN's
    /// membership is ALSO closed (left_at = now) in the same
    /// transaction (transfer-and-leave: no intermediate ownerless
    /// state is ever visible). The successor cannot equal the caller;
    /// messages, attachments and remaining memberships are
    /// untouched. Concurrent transfers serialize on the conversation
    /// row FOR UPDATE lock — the loser re-reads committed state and
    /// fails cleanly (multiple ADMINs can never be created).
    /// </summary>
    Task<GroupManagementOutcome> TransferAdminAsync(
        long conversationId,
        long callerAccountId,
        long successorAccountId,
        bool leaveAfterTransfer,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists every live GROUP conversation in which
    /// <paramref name="accountId"/> is an ACTIVE member (Round 3 UI
    /// sidebar). Returns the caller's own role, a last-message
    /// preview and the last activity timestamp per group, ordered by
    /// last activity (newest first, ties broken by conversation id).
    /// Groups the caller left or that were soft-deleted are excluded.
    /// </summary>
    Task<IReadOnlyList<GroupSummary>> ListActiveGroupsAsync(
        long accountId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// DIRECT member addition (Round 4 policy — no invitation, no
    /// admin approval): adds <paramref name="targetAccountId"/> to
    /// the live GROUP as an ACTIVE MEMBER. The caller
    /// (<paramref name="callerAccountId"/>) must be an ACTIVE member
    /// (ADMIN or MEMBER — the creator is an ADMIN); the target must
    /// exist, must not be the caller and must not already be an
    /// ACTIVE member. Max <see cref="GroupRules.MaxMembers"/> ACTIVE
    /// members is enforced under the conversation-row lock (the same
    /// serialization point as every membership-mutating operation).
    /// A former member rejoins with a NEW membership interval — old
    /// rows are never reactivated. history_access_from follows the
    /// history policy: the group's created_at when the group shares
    /// all history, otherwise the new membership's joined_at.
    /// </summary>
    Task<GroupManagementOutcome> AddMemberAsync(
        long conversationId,
        long callerAccountId,
        long targetAccountId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the ACTIVE members of the live GROUP (Round 4 UI View
    /// Members window) with public data only: username, display name
    /// and role. The caller must be an ACTIVE member of the group —
    /// non-members, former members and non-GROUP conversations are
    /// rejected with null (no enumeration). Online flags are resolved
    /// by the handler from the session manager, never stored here.
    /// </summary>
    Task<IReadOnlyList<GroupMemberDetail>?> ListActiveMemberDetailsAsync(
        long conversationId,
        long callerAccountId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Bans a user from the group (approved decision: the sole ADMIN
    /// model — only an ACTIVE ADMIN may ban). The ban INSERT and the
    /// target's membership end (left_at = now) are written in ONE
    /// transaction under the same serialization point as every other
    /// membership-mutating operation (conversations row FOR UPDATE
    /// FIRST). A banned user cannot be re-added or re-join while the
    /// ban is active. Banning yourself, another ADMIN, or a user with
    /// an already-ACTIVE ban is rejected.
    /// </summary>
    Task<GroupManagementOutcome> BanMemberAsync(
        long conversationId,
        long callerAccountId,
        long targetAccountId,
        string? reason,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Lifts an ACTIVE ban (only an ACTIVE ADMIN may unban). Sets
    /// unbanned_at / unbanned_by on the newest ACTIVE ban row; the
    /// history row is preserved. The target is NOT re-added as a
    /// member — a fresh add/invite is required afterwards.
    /// </summary>
    Task<GroupManagementOutcome> UnbanMemberAsync(
        long conversationId,
        long callerAccountId,
        long targetAccountId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the ACTIVE bans of the live GROUP (username, display
    /// name, reason, banned-at). The caller must be an ACTIVE member
    /// of the group — non-members are rejected with null.
    /// </summary>
    Task<IReadOnlyList<GroupBanDetail>?> ListBansAsync(
        long conversationId,
        long callerAccountId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// True when the account has an ACTIVE ban in the group. Used by
    /// the add-member / invitation-approval / join-request paths to
    /// reject banned users with a clean outcome.
    /// </summary>
    Task<bool> IsBannedAsync(
        long conversationId,
        long accountId,
        CancellationToken cancellationToken = default);
}

/// <summary>Public data of one ACTIVE group ban (approved ban
/// decision). No account ids — username/display name only.</summary>
public sealed record GroupBanDetail(
    string Username,
    string DisplayName,
    string? Reason,
    DateTimeOffset BannedAtUtc);

/// <summary>Public data of one ACTIVE group member (Round 4 UI).
/// No account ids, emails or membership metadata.</summary>
public sealed record GroupMemberDetail(
    string Username,
    string DisplayName,
    string Role);

/// <summary>Outcome of an M5-T6 group-management operation
/// (leave / remove / set-role / delete).</summary>
public enum GroupManagementOutcome
{
    /// <summary>The operation was applied and committed.</summary>
    Success,

    /// <summary>The conversation does not exist, is PRIVATE, or is
    /// already soft-deleted. Nothing was persisted.</summary>
    GroupNotFound,

    /// <summary>The caller has no ACTIVE membership. Nothing was
    /// persisted.</summary>
    NotMember,

    /// <summary>The operation requires the ADMIN role and the caller
    /// is an ACTIVE MEMBER. Nothing was persisted.</summary>
    NotAdmin,

    /// <summary>The target account does not exist. Nothing was
    /// persisted.</summary>
    TargetNotFound,

    /// <summary>The target has no ACTIVE membership (already left,
    /// already removed, or never a member). Nothing was
    /// persisted.</summary>
    NotActiveMember,

    /// <summary>The requested role is not ADMIN or MEMBER. Nothing
    /// was persisted.</summary>
    InvalidRole,

    /// <summary>The last ACTIVE ADMIN cannot leave, be removed or be
    /// demoted while no other ACTIVE ADMIN remains (O1/O2). Nothing
    /// was persisted.</summary>
    LastAdmin,

    /// <summary>Promotion would exceed
    /// <see cref="GroupRules.MaxActiveAdmins"/> (O7). Nothing was
    /// persisted.</summary>
    AdminLimitReached,

    /// <summary>Semantically invalid request that is not a
    /// role/membership problem — e.g. transferring ownership to
    /// yourself (single-ADMIN ownership model). Nothing was
    /// persisted.</summary>
    InvalidRequest,

    /// <summary>The operation failed inside the transaction and was
    /// rolled back — no partial state exists. The caller may
    /// retry.</summary>
    Failed
}
