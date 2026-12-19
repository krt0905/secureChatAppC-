using Chat.Server.Core;
using Chat.Server.Core.Auth;
using Microsoft.EntityFrameworkCore;

namespace Chat.Server.Infrastructure;

/// <summary>
/// EF Core mapping of the existing accounts table
/// (src/Chat.Server/Database/schema.sql). Column names, types and the
/// identity column are mapped explicitly so the model matches the
/// production schema byte-for-byte — no destructive initialization.
/// </summary>
public sealed class AccountEntity
{
    public long Id { get; set; }
    public string Username { get; set; } = "";
    public string NormalizedUsername { get; set; } = "";
    public byte[] PasswordHash { get; set; } = [];
    public byte[] PasswordSalt { get; set; } = [];
    public int PasswordIterations { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>
/// EF Core mapping of the messages table required by
/// <see cref="IMessageRepository"/> (added additively in migration
/// InitialCreate; existing accounts data is untouched).
/// M2-T2: conversation_id is nullable — legacy rows (Global Chat)
/// keep NULL until an approved backfill policy exists.
/// M2-T5: operation_id is the client-side idempotency token (unique
/// per sender); legacy rows keep NULL (Postgres unique indexes allow
/// multiple NULLs, so no synthetic IDs were assigned). message_type
/// is TEXT, ATTACHMENT or SYSTEM (legacy rows backfilled to TEXT).
/// reply_to_id self-references messages(id). updated_at/deleted_at
/// support edits and soft delete.
/// </summary>
public sealed class MessageEntity
{
    public long Id { get; set; }
    public long SenderAccountId { get; set; }
    public string Content { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>Null for legacy Global Chat messages.</summary>
    public long? ConversationId { get; set; }

    /// <summary>Client idempotency token; null for legacy rows.</summary>
    public Guid? OperationId { get; set; }

    /// <summary>TEXT, ATTACHMENT or SYSTEM (durable group event
    /// record; GROUP SYSTEM NOTIFICATIONS).</summary>
    public string MessageType { get; set; } = "TEXT";

    /// <summary>Message this one replies to; null for top-level messages.</summary>
    public long? ReplyToId { get; set; }

    /// <summary>Set when the message content is edited.</summary>
    public DateTimeOffset? UpdatedAt { get; set; }

    /// <summary>Soft-delete marker; null while the message is live.</summary>
    public DateTimeOffset? DeletedAt { get; set; }

    /// <summary>M7-02 recall marker ("delete for everyone"); null
    /// while the message is live. Unlike DeletedAt (invisible
    /// everywhere), a recalled row STAYS in history for every
    /// authorized viewer as the neutral "Tin nhắn đã được thu hồi"
    /// placeholder: content, attachment metadata and reactions are
    /// withheld by every query that honors RecalledAt, but the row's
    /// id and chronological position are preserved.</summary>
    public DateTimeOffset? RecalledAt { get; set; }

    public AccountEntity? Sender { get; set; }
    public ConversationEntity? Conversation { get; set; }
    public MessageEntity? ReplyTo { get; set; }
    public List<AttachmentEntity> Attachments { get; set; } = [];
}

/// <summary>
/// File attached to a message (M2-T5). One message of type ATTACHMENT
/// carries one or more attachment rows. storage_name is the server-side
/// object key and is globally unique; original_name is what the sender
/// called the file. size_bytes must be positive.
/// </summary>
public sealed class AttachmentEntity
{
    public long Id { get; set; }
    public long MessageId { get; set; }

    /// <summary>File name as provided by the sender.</summary>
    public string OriginalName { get; set; } = "";

    /// <summary>Server-side storage key; globally unique.</summary>
    public string StorageName { get; set; } = "";

    /// <summary>MIME type, e.g. image/png.</summary>
    public string ContentType { get; set; } = "";

    /// <summary>File size in bytes; must be positive.</summary>
    public long SizeBytes { get; set; }

    /// <summary>
    /// SHA-256 integrity digest of the stored file, 64 lowercase hex
    /// characters (M6-T2b, SDD-018). Nullable: rows created before the
    /// column existed (and avatar-era rows) have no digest; no backfill
    /// is performed. Integrity only — NOT authentication.
    /// </summary>
    public string? Sha256 { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public MessageEntity Message { get; set; } = null!;
}

/// <summary>
/// Per-user profile (M3-T3, SDD §2 user_profiles). 1:1 with accounts;
/// user_id is both PK and FK. display_name is editable by the owner
/// only; username stays in accounts and is immutable. avatar_path is
/// reserved for a future avatar upload feature (P0 USER-03) — no file
/// upload exists yet, so it stays NULL. bio is stored but editing it
/// is a P1 feature (USER-04); the column exists so the schema does not
/// need another migration later.
/// </summary>
public sealed class UserProfileEntity
{
    public long UserId { get; set; }

    public string DisplayName { get; set; } = "";

    /// <summary>Reserved for avatar upload (not implemented yet).</summary>
    public string? AvatarPath { get; set; }

    /// <summary>Stored for the future P1 bio-editing feature (USER-04).</summary>
    public string? Bio { get; set; }

    /// <summary>Optional birth date (date only). Private biology data:
    /// handlers must apply the friends-only visibility filter before
    /// exposing it to non-owner viewers.</summary>
    public DateOnly? BirthDate { get; set; }

    /// <summary>Optional gender text (bounded server-side).</summary>
    public string? Gender { get; set; }

    /// <summary>Optional address text (bounded server-side).</summary>
    public string? Address { get; set; }

    /// <summary>Optional phone number, stored verbatim so leading
    /// '+'/'0' are preserved (bounded server-side).</summary>
    public string? PhoneNumber { get; set; }

    /// <summary>Owner-controlled sharing flag: when true, ACCEPTED
    /// friends may see the biology fields. Default false (private).
    /// Re-evaluated on every profile fetch — never cached client-side
    /// as an authorization decision.</summary>
    public bool ShareBioWithFriends { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public AccountEntity User { get; set; } = null!;
}

/// <summary>
/// Server-side privacy and account settings (M3-T3, SDD §2
/// user_settings). 1:1 with accounts; user_id is both PK and FK.
/// Hybrid settings architecture (DECISION_OVERRIDES): only privacy /
/// account policy lives here — theme, window geometry and notification
/// sound are client-local preferences and must NOT be added to this
/// table.
/// </summary>
public sealed class UserSettingsEntity
{
    public long UserId { get; set; }

    public bool NotificationsEnabled { get; set; } = true;

    public bool ShowOnlineStatus { get; set; } = true;

    public bool ShowReadReceipts { get; set; } = true;

    /// <summary>EVERYONE, FRIENDS or NOBODY (SDD §2).</summary>
    public string FriendRequestVisibility { get; set; } = "EVERYONE";

    public DateTimeOffset UpdatedAt { get; set; }

    public AccountEntity User { get; set; } = null!;
}

/// <summary>
/// Per-user message deletion (M2-T5). One row per (message, user)
/// who hid/deleted the message from their own view; the message row
/// itself stays for other participants. Composite PK.
/// </summary>
public sealed class MessageDeletionEntity
{
    public long MessageId { get; set; }
    public long UserId { get; set; }
    public DateTimeOffset DeletedAt { get; set; }

    public MessageEntity Message { get; set; } = null!;
    public AccountEntity User { get; set; } = null!;
}

/// <summary>
/// Emoji reaction (M2-T5). One reaction per user per message —
/// composite PK (message_id, user_id); adding a different emoji
/// replaces the previous one (application logic deletes + inserts).
/// </summary>
public sealed class MessageReactionEntity
{
    public long MessageId { get; set; }
    public long UserId { get; set; }

    /// <summary>Current reaction emoji; one per (message, user).</summary>
    public string Emoji { get; set; } = "";

    public DateTimeOffset CreatedAt { get; set; }

    public MessageEntity Message { get; set; } = null!;
    public AccountEntity User { get; set; } = null!;
}

/// <summary>
/// Per-user conversation hiding (Round 3 UI). One row per
/// (conversation, user) who hid the conversation from their own
/// sidebar; the conversation row, its members and its message
/// history are never touched. The hidden row stops matching the
/// conversation list until a NEW message arrives in the
/// conversation (hidden_at &lt; newest message created_at), which
/// makes the conversation reappear naturally.
///
/// Round 7.4: LastHiddenMessageId is the durable PER-USER history
/// deletion boundary — the id of the newest live message in the
/// conversation at the moment the user deleted (hid) it. History
/// and attachment authorization for this user only return messages
/// with Id &gt; LastHiddenMessageId. Nullable for legacy hide rows
/// created before Round 7.4: a NULL boundary hides nothing (the
/// legacy sidebar-only behavior), which is the safe default —
/// existing rows never silently expose MORE than before.
/// </summary>
public sealed class ConversationHideEntity
{
    public long ConversationId { get; set; }
    public long UserId { get; set; }
    public DateTimeOffset HiddenAt { get; set; }

    /// <summary>Round 7.4: newest live message id at deletion time.
    /// NULL = legacy row (no history boundary — sidebar hiding only).
    /// </summary>
    public long? LastHiddenMessageId { get; set; }

    public ConversationEntity Conversation { get; set; } = null!;
    public AccountEntity User { get; set; } = null!;
}

/// <summary>
/// Group ban (approved decision: sole ADMIN can ban/unban users from
/// a specific group). One row per ban; unbanning sets unbanned_at
/// (ban history is preserved). At most one ACTIVE ban per
/// (conversation, banned account) is enforced by a partial unique
/// index WHERE unbanned_at IS NULL. A banned user must not be an
/// active member at ban time (the ban operation ends the membership
/// atomically) and must not be re-added or re-join while the ban is
/// active.
/// </summary>
public sealed class GroupBanEntity
{
    public long Id { get; set; }
    public long ConversationId { get; set; }

    /// <summary>The banned account.</summary>
    public long BannedAccountId { get; set; }

    /// <summary>The ADMIN who issued the ban.</summary>
    public long BannedByAccountId { get; set; }

    public DateTimeOffset BannedAt { get; set; }

    /// <summary>Optional free-text reason (max 500 chars).</summary>
    public string? Reason { get; set; }

    /// <summary>Null while the ban is active; set when unbanned.</summary>
    public DateTimeOffset? UnbannedAt { get; set; }

    /// <summary>The ADMIN who lifted the ban; null while active.</summary>
    public long? UnbannedByAccountId { get; set; }

    public ConversationEntity Conversation { get; set; } = null!;
    public AccountEntity BannedAccount { get; set; } = null!;
    public AccountEntity BannedByAccount { get; set; } = null!;
}

/// <summary>
/// Conversation header (M2-T2). Type is PRIVATE or GROUP.
/// Private conversations carry no display name; groups may.
/// Soft delete (deleted_at) is reserved for a later milestone.
/// </summary>
public sealed class ConversationEntity
{
    public long Id { get; set; }
    public string Type { get; set; } = "PRIVATE";
    public string? Name { get; set; }
    public long? CreatedByAccountId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }

    public AccountEntity? CreatedBy { get; set; }
    public List<ConversationMemberEntity> Members { get; set; } = [];
}

/// <summary>
/// Membership interval in a conversation (M2-T2). One row per join;
/// re-joining after leaving inserts a new row (membership history).
/// At most one ACTIVE membership per (conversation, user) is enforced
/// by a partial unique index WHERE left_at IS NULL.
/// </summary>
public sealed class ConversationMemberEntity
{
    public long Id { get; set; }
    public long ConversationId { get; set; }
    public long AccountId { get; set; }

    /// <summary>ADMIN or MEMBER (groups). MEMBER for private rows.</summary>
    public string Role { get; set; } = "MEMBER";

    public DateTimeOffset JoinedAt { get; set; }
    public DateTimeOffset? LeftAt { get; set; }

    /// <summary>Null means full history access from the beginning.</summary>
    public DateTimeOffset? HistoryAccessFrom { get; set; }

    /// <summary>Null means nothing read yet.</summary>
    public long? LastReadMessageId { get; set; }

    public ConversationEntity Conversation { get; set; } = null!;
    public AccountEntity Account { get; set; } = null!;
}

/// <summary>
/// Friend request (M2-T3). Directional from sender to receiver.
/// Status lifecycle: PENDING → ACCEPTED / REJECTED, or CANCELLED by
/// the sender. Rejected rows are preserved for a 24-hour cooldown.
/// </summary>
public sealed class FriendRequestEntity
{
    public long Id { get; set; }
    public long SenderId { get; set; }
    public long ReceiverId { get; set; }

    /// <summary>PENDING, ACCEPTED, REJECTED or CANCELLED.</summary>
    public string Status { get; set; } = "PENDING";

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>Null until the request is reviewed (accepted/rejected).</summary>
    public DateTimeOffset? ReviewedAt { get; set; }

    public AccountEntity Sender { get; set; } = null!;
    public AccountEntity Receiver { get; set; } = null!;
}

/// <summary>
/// Established friendship (M2-T3). One row per unordered pair,
/// stored canonically: user_id_1 &lt; user_id_2. Composite PK.
/// </summary>
public sealed class FriendshipEntity
{
    public long UserId1 { get; set; }
    public long UserId2 { get; set; }
    public DateTimeOffset CreatedAt { get; set; }

    public AccountEntity User1 { get; set; } = null!;
    public AccountEntity User2 { get; set; } = null!;
}

/// <summary>
/// Directional block (M2-T3). blocker_id blocks blocked_id; the
/// reverse direction is a separate row. Composite PK, no self-block.
/// </summary>
public sealed class BlockedUserEntity
{
    public long BlockerId { get; set; }
    public long BlockedId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }

    public AccountEntity Blocker { get; set; } = null!;
    public AccountEntity Blocked { get; set; } = null!;
}

/// <summary>
/// Group join request / invitation (M2-T4). One row per invite or
/// join-approval workflow for a GROUP conversation.
/// Status lifecycle:
///   INVITED          — an active member invited target_user_id;
///                      the target must accept first (responded_at).
///   WAITING_APPROVAL — target accepted; an admin must now approve.
///   APPROVED         — an admin approved; membership is created by
///                      the application (never by this table).
///   REJECTED         — an admin refused.
///   DECLINED         — the target refused the invitation.
///   CANCELLED        — the inviter (or an admin) withdrew it.
/// share_all_history records the admin's choice whether the new
/// member may read all previous group history (true → membership
/// history_access_from NULL; false → membership history_access_from
/// = approval time). At most one ACTIVE request (INVITED or
/// WAITING_APPROVAL) per (conversation, target user) is enforced by
/// a partial unique index; terminal rows are preserved as history.
/// </summary>
public sealed class GroupJoinRequestEntity
{
    public long Id { get; set; }
    public long ConversationId { get; set; }
    public long TargetUserId { get; set; }
    public long RequestedBy { get; set; }

    /// <summary>INVITED, WAITING_APPROVAL, APPROVED, REJECTED, DECLINED or CANCELLED.</summary>
    public string Status { get; set; } = "INVITED";

    /// <summary>When the target accepted (→ WAITING_APPROVAL) or declined.</summary>
    public DateTimeOffset? RespondedAt { get; set; }

    /// <summary>Admin who approved/rejected; null until (and unless) reviewed.</summary>
    public long? ReviewedBy { get; set; }

    public DateTimeOffset? ReviewedAt { get; set; }

    /// <summary>Admin's choice: may the new member read all previous group history.</summary>
    public bool ShareAllHistory { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public ConversationEntity Conversation { get; set; } = null!;
    public AccountEntity TargetUser { get; set; } = null!;
    public AccountEntity Requester { get; set; } = null!;
    public AccountEntity? Reviewer { get; set; }
}

public sealed class ChatDbContext : DbContext
{
    public ChatDbContext(DbContextOptions<ChatDbContext> options)
        : base(options)
    {
    }

    public DbSet<AccountEntity> Accounts => Set<AccountEntity>();
    public DbSet<MessageEntity> Messages => Set<MessageEntity>();
    public DbSet<AttachmentEntity> Attachments => Set<AttachmentEntity>();
    public DbSet<MessageDeletionEntity> MessageDeletions => Set<MessageDeletionEntity>();
    public DbSet<MessageReactionEntity> MessageReactions => Set<MessageReactionEntity>();
    public DbSet<ConversationEntity> Conversations => Set<ConversationEntity>();
    public DbSet<ConversationMemberEntity> ConversationMembers => Set<ConversationMemberEntity>();
    public DbSet<FriendRequestEntity> FriendRequests => Set<FriendRequestEntity>();
    public DbSet<FriendshipEntity> Friendships => Set<FriendshipEntity>();
    public DbSet<BlockedUserEntity> BlockedUsers => Set<BlockedUserEntity>();
    public DbSet<GroupJoinRequestEntity> GroupJoinRequests => Set<GroupJoinRequestEntity>();
    public DbSet<UserProfileEntity> UserProfiles => Set<UserProfileEntity>();
    public DbSet<UserSettingsEntity> UserSettings => Set<UserSettingsEntity>();
    public DbSet<ConversationHideEntity> ConversationHides => Set<ConversationHideEntity>();
    public DbSet<GroupBanEntity> GroupBans => Set<GroupBanEntity>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<AccountEntity>(entity =>
        {
            entity.ToTable("accounts", "public");
            entity.HasKey(a => a.Id);

            // GENERATED ALWAYS AS IDENTITY — inserts must not send a value.
            entity.Property(a => a.Id)
                .UseIdentityAlwaysColumn()
                .ValueGeneratedOnAdd();

            entity.Property(a => a.Username)
                .HasColumnName("username")
                .HasColumnType("varchar(32)")
                .IsRequired();

            entity.Property(a => a.NormalizedUsername)
                .HasColumnName("normalized_username")
                .HasColumnType("varchar(32)")
                .IsRequired();

            entity.HasIndex(a => a.NormalizedUsername).IsUnique();

            entity.Property(a => a.PasswordHash)
                .HasColumnName("password_hash")
                .HasColumnType("bytea")
                .IsRequired();

            entity.Property(a => a.PasswordSalt)
                .HasColumnName("password_salt")
                .HasColumnType("bytea")
                .IsRequired();

            entity.Property(a => a.PasswordIterations)
                .HasColumnName("password_iterations")
                .HasColumnType("integer")
                .IsRequired();

            entity.Property(a => a.CreatedAt)
                .HasColumnName("created_at")
                .HasColumnType("timestamptz")
                .IsRequired()
                .HasDefaultValueSql("NOW()");
        });

        modelBuilder.Entity<MessageEntity>(entity =>
        {
            entity.ToTable("messages", "public");
            entity.HasKey(m => m.Id);

            entity.Property(m => m.Id)
                .UseIdentityByDefaultColumn()
                .ValueGeneratedOnAdd();

            entity.Property(m => m.SenderAccountId)
                .HasColumnName("sender_account_id")
                .HasColumnType("bigint")
                .IsRequired();

            entity.Property(m => m.Content)
                .HasColumnName("content")
                .HasColumnType("text")
                .IsRequired();

            entity.Property(m => m.CreatedAt)
                .HasColumnName("created_at")
                .HasColumnType("timestamptz")
                .IsRequired()
                .HasDefaultValueSql("NOW()");

            entity.HasOne(m => m.Sender)
                .WithMany()
                .HasForeignKey(m => m.SenderAccountId)
                .OnDelete(DeleteBehavior.Restrict);

            // Keyset pagination (history.get beforeId) reads by id DESC.
            entity.HasIndex(m => new { m.Id, m.SenderAccountId });

            // M2-T2: optional conversation link. Legacy Global Chat rows
            // keep conversation_id NULL; the FK is ON DELETE RESTRICT so
            // conversations cannot be hard-deleted while messages exist.
            entity.Property(m => m.ConversationId)
                .HasColumnName("conversation_id")
                .HasColumnType("bigint");

            entity.HasOne(m => m.Conversation)
                .WithMany()
                .HasForeignKey(m => m.ConversationId)
                .OnDelete(DeleteBehavior.Restrict);

            // Keyset history per conversation (SDD): (conversation_id, id DESC).
            entity.HasIndex(m => new { m.ConversationId, m.Id });

            // ---- M2-T5 ----

            // Client idempotency token: one operation per sender. Legacy
            // rows keep NULL; Postgres unique indexes treat NULLs as
            // distinct, so multiple legacy rows coexist without
            // assigning them synthetic operation IDs.
            entity.Property(m => m.OperationId)
                .HasColumnName("operation_id")
                .HasColumnType("uuid");

            entity.HasIndex(m => new { m.SenderAccountId, m.OperationId })
                .IsUnique()
                .HasDatabaseName("UX_messages_sender_operation");

            entity.Property(m => m.MessageType)
                .HasColumnName("message_type")
                .HasColumnType("varchar(20)")
                .IsRequired();

            entity.ToTable(t => t.HasCheckConstraint(
                // GROUP SYSTEM NOTIFICATIONS: 'SYSTEM' rows are the
                // durable group event records (member added/removed/
                // left, admin transferred) persisted in group history.
                "CK_messages_message_type", "message_type IN ('TEXT', 'ATTACHMENT', 'SYSTEM')"));

            entity.Property(m => m.ReplyToId)
                .HasColumnName("reply_to_id")
                .HasColumnType("bigint");

            // Reply must reference an existing message (self FK). The
            // same-conversation rule (reply and target share
            // conversation_id, treating NULL as its own bucket) is
            // enforced by CK_messages_reply_same_conversation, created as
            // raw SQL in the migration — EF cannot express a constraint
            // comparing two columns of the same row.
            entity.HasOne(m => m.ReplyTo)
                .WithMany()
                .HasForeignKey(m => m.ReplyToId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasIndex(m => m.ReplyToId)
                .HasDatabaseName("IX_messages_reply_to_id");

            entity.Property(m => m.UpdatedAt)
                .HasColumnName("updated_at")
                .HasColumnType("timestamptz");

            entity.Property(m => m.DeletedAt)
                .HasColumnName("deleted_at")
                .HasColumnType("timestamptz");

            // M7-02 recall marker ("delete for everyone"). Indexed so
            // history queries can filter/transform recalled rows
            // cheaply; nullable — null while the message is live.
            entity.Property(m => m.RecalledAt)
                .HasColumnName("recalled_at")
                .HasColumnType("timestamptz");

            entity.HasIndex(m => m.RecalledAt)
                .HasDatabaseName("IX_messages_recalled_at");
        });

        modelBuilder.Entity<ConversationEntity>(entity =>
        {
            entity.ToTable("conversations", "public");
            entity.HasKey(c => c.Id);

            entity.Property(c => c.Id)
                .UseIdentityByDefaultColumn()
                .ValueGeneratedOnAdd();

            entity.Property(c => c.Type)
                .HasColumnName("type")
                .HasColumnType("varchar(16)")
                .IsRequired();

            entity.Property(c => c.Name)
                .HasColumnName("name")
                .HasColumnType("varchar(100)");

            entity.Property(c => c.CreatedByAccountId)
                .HasColumnName("created_by")
                .HasColumnType("bigint");

            entity.Property(c => c.CreatedAt)
                .HasColumnName("created_at")
                .HasColumnType("timestamptz")
                .IsRequired()
                .HasDefaultValueSql("NOW()");

            entity.Property(c => c.DeletedAt)
                .HasColumnName("deleted_at")
                .HasColumnType("timestamptz");

            entity.HasOne(c => c.CreatedBy)
                .WithMany()
                .HasForeignKey(c => c.CreatedByAccountId)
                .OnDelete(DeleteBehavior.SetNull);

            // Only PRIVATE/GROUP values are meaningful; enforced by a
            // check constraint added in the migration.
            entity.ToTable(t => t.HasCheckConstraint(
                "CK_conversations_type", "type IN ('PRIVATE', 'GROUP')"));

            // Canonical-pair columns for private conversations: nullable
            // so GROUP conversations carry no pair values. A CHECK
            // constraint forces PRIVATE rows into canonical order
            // (min, max) with both values present, and GROUP rows to
            // have both NULL; a single unique index on
            // (user_low_id, user_high_id) filtered to PRIVATE then
            // guarantees one PRIVATE conversation per unordered pair.
            entity.Property<long?>("UserLowId")
                .HasColumnName("user_low_id")
                .HasColumnType("bigint");
            entity.Property<long?>("UserHighId")
                .HasColumnName("user_high_id")
                .HasColumnType("bigint");

            entity.ToTable(t => t.HasCheckConstraint(
                "CK_conversations_canonical_pair",
                "(type = 'PRIVATE' AND user_low_id IS NOT NULL AND user_high_id IS NOT NULL AND user_low_id < user_high_id) OR (type = 'GROUP' AND user_low_id IS NULL AND user_high_id IS NULL)"));

            entity.HasIndex("UserLowId", "UserHighId")
                .HasFilter("type = 'PRIVATE'")
                .IsUnique()
                .HasDatabaseName("UX_conversations_private_pair");
        });

        modelBuilder.Entity<ConversationMemberEntity>(entity =>
        {
            entity.ToTable("conversation_members", "public");
            entity.HasKey(cm => cm.Id);

            entity.Property(cm => cm.Id)
                .UseIdentityByDefaultColumn()
                .ValueGeneratedOnAdd();

            entity.Property(cm => cm.ConversationId)
                .HasColumnName("conversation_id")
                .HasColumnType("bigint")
                .IsRequired();

            entity.Property(cm => cm.AccountId)
                .HasColumnName("account_id")
                .HasColumnType("bigint")
                .IsRequired();

            entity.Property(cm => cm.Role)
                .HasColumnName("role")
                .HasColumnType("varchar(16)")
                .IsRequired();

            entity.Property(cm => cm.JoinedAt)
                .HasColumnName("joined_at")
                .HasColumnType("timestamptz")
                .IsRequired()
                .HasDefaultValueSql("NOW()");

            entity.Property(cm => cm.LeftAt)
                .HasColumnName("left_at")
                .HasColumnType("timestamptz");

            entity.Property(cm => cm.HistoryAccessFrom)
                .HasColumnName("history_access_from")
                .HasColumnType("timestamptz");

            entity.Property(cm => cm.LastReadMessageId)
                .HasColumnName("last_read_message_id")
                .HasColumnType("bigint");

            entity.HasOne(cm => cm.Conversation)
                .WithMany(c => c.Members)
                .HasForeignKey(cm => cm.ConversationId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(cm => cm.Account)
                .WithMany()
                .HasForeignKey(cm => cm.AccountId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.ToTable(t => t.HasCheckConstraint(
                "CK_conversation_members_role", "role IN ('ADMIN', 'MEMBER')"));

            // At most one ACTIVE membership per (conversation, user).
            entity.HasIndex(cm => new { cm.ConversationId, cm.AccountId })
                .HasFilter("left_at IS NULL")
                .IsUnique()
                .HasDatabaseName("UX_conversation_members_active");

            // Single-ADMIN ownership model: at most ONE ACTIVE ADMIN
            // per group. The DB now enforces what the repository's
            // transactional logic guarantees (atomic transfer swap);
            // a bug or manual write can no longer create a second
            // ADMIN while one is active.
            entity.HasIndex(cm => cm.ConversationId)
                .HasFilter("role = 'ADMIN' AND left_at IS NULL")
                .IsUnique()
                .HasDatabaseName("UX_conversation_members_single_admin");

            // Authorization lookups by user (SDD §2.1).
            entity.HasIndex(cm => cm.AccountId)
                .HasDatabaseName("IX_conversation_members_account_id");

            // last_read_message_id must point into the same conversation;
            // composite FK to messages(id, conversation_id) added in migration.
            entity.HasIndex(cm => cm.LastReadMessageId)
                .HasDatabaseName("IX_conversation_members_last_read_message_id");
        });

        modelBuilder.Entity<FriendRequestEntity>(entity =>
        {
            entity.ToTable("friend_requests", "public");
            entity.HasKey(fr => fr.Id);

            entity.Property(fr => fr.Id)
                .UseIdentityByDefaultColumn()
                .ValueGeneratedOnAdd();

            entity.Property(fr => fr.SenderId)
                .HasColumnName("sender_id")
                .HasColumnType("bigint")
                .IsRequired();

            entity.Property(fr => fr.ReceiverId)
                .HasColumnName("receiver_id")
                .HasColumnType("bigint")
                .IsRequired();

            entity.Property(fr => fr.Status)
                .HasColumnName("status")
                .HasColumnType("varchar(16)")
                .IsRequired();

            entity.Property(fr => fr.CreatedAt)
                .HasColumnName("created_at")
                .HasColumnType("timestamptz")
                .IsRequired()
                .HasDefaultValueSql("NOW()");

            entity.Property(fr => fr.UpdatedAt)
                .HasColumnName("updated_at")
                .HasColumnType("timestamptz")
                .IsRequired()
                .HasDefaultValueSql("NOW()");

            entity.Property(fr => fr.ReviewedAt)
                .HasColumnName("reviewed_at")
                .HasColumnType("timestamptz");

            entity.HasOne(fr => fr.Sender)
                .WithMany()
                .HasForeignKey(fr => fr.SenderId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(fr => fr.Receiver)
                .WithMany()
                .HasForeignKey(fr => fr.ReceiverId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.ToTable(t => t.HasCheckConstraint(
                "CK_friend_requests_status", "status IN ('PENDING', 'ACCEPTED', 'REJECTED', 'CANCELLED')"));

            // No self-request.
            entity.ToTable(t => t.HasCheckConstraint(
                "CK_friend_requests_no_self", "sender_id <> receiver_id"));

            // Only one PENDING request per unordered user pair is enforced
            // directly by the database via a partial unique EXPRESSION
            // index on (LEAST(sender_id, receiver_id), GREATEST(
            // sender_id, receiver_id)) WHERE status = 'PENDING', created
            // as raw SQL in migration FixPendingFriendRequestUniqueness.
            // Both request directions map to the same index tuple, so a
            // reverse pending request collides without any canonical-write
            // rule. The index is intentionally NOT declared here because
            // the EF model cannot express expression indexes; declaring
            // the column-based equivalent would make every future
            // migration try to recreate it.
            // sender_id/receiver_id keep their directional semantics:
            // who sent and who receives; only the uniqueness is
            // unordered.

            // Inbox/sent-list queries.
            entity.HasIndex(fr => fr.SenderId)
                .HasDatabaseName("IX_friend_requests_sender_id");

            entity.HasIndex(fr => fr.ReceiverId)
                .HasDatabaseName("IX_friend_requests_receiver_id");
        });

        modelBuilder.Entity<FriendshipEntity>(entity =>
        {
            entity.ToTable("friendships", "public");
            entity.HasKey(f => new { f.UserId1, f.UserId2 });

            entity.Property(f => f.UserId1)
                .HasColumnName("user_id_1")
                .HasColumnType("bigint")
                .IsRequired();

            entity.Property(f => f.UserId2)
                .HasColumnName("user_id_2")
                .HasColumnType("bigint")
                .IsRequired();

            entity.Property(f => f.CreatedAt)
                .HasColumnName("created_at")
                .HasColumnType("timestamptz")
                .IsRequired()
                .HasDefaultValueSql("NOW()");

            entity.HasOne(f => f.User1)
                .WithMany()
                .HasForeignKey(f => f.UserId1)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(f => f.User2)
                .WithMany()
                .HasForeignKey(f => f.UserId2)
                .OnDelete(DeleteBehavior.Restrict);

            // Canonical order: user_id_1 < user_id_2 (no self-friendship).
            entity.ToTable(t => t.HasCheckConstraint(
                "CK_friendships_canonical", "user_id_1 < user_id_2"));

            // Friend-list lookups by the larger id of the pair.
            entity.HasIndex(f => f.UserId2)
                .HasDatabaseName("IX_friendships_user_id_2");
        });

        modelBuilder.Entity<BlockedUserEntity>(entity =>
        {
            entity.ToTable("blocked_users", "public");
            entity.HasKey(b => new { b.BlockerId, b.BlockedId });

            entity.Property(b => b.BlockerId)
                .HasColumnName("blocker_id")
                .HasColumnType("bigint")
                .IsRequired();

            entity.Property(b => b.BlockedId)
                .HasColumnName("blocked_id")
                .HasColumnType("bigint")
                .IsRequired();

            entity.Property(b => b.CreatedAt)
                .HasColumnName("created_at")
                .HasColumnType("timestamptz")
                .IsRequired()
                .HasDefaultValueSql("NOW()");

            entity.HasOne(b => b.Blocker)
                .WithMany()
                .HasForeignKey(b => b.BlockerId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(b => b.Blocked)
                .WithMany()
                .HasForeignKey(b => b.BlockedId)
                .OnDelete(DeleteBehavior.Restrict);

            // No self-block.
            entity.ToTable(t => t.HasCheckConstraint(
                "CK_blocked_users_no_self", "blocker_id <> blocked_id"));

            // Reverse lookup: who has blocked me.
            entity.HasIndex(b => b.BlockedId)
                .HasDatabaseName("IX_blocked_users_blocked_id");
        });

        modelBuilder.Entity<GroupJoinRequestEntity>(entity =>
        {
            entity.ToTable("group_join_requests", "public");
            entity.HasKey(g => g.Id);

            entity.Property(g => g.Id)
                .UseIdentityByDefaultColumn()
                .ValueGeneratedOnAdd();

            entity.Property(g => g.ConversationId)
                .HasColumnName("conversation_id")
                .HasColumnType("bigint")
                .IsRequired();

            entity.Property(g => g.TargetUserId)
                .HasColumnName("target_user_id")
                .HasColumnType("bigint")
                .IsRequired();

            entity.Property(g => g.RequestedBy)
                .HasColumnName("requested_by")
                .HasColumnType("bigint")
                .IsRequired();

            entity.Property(g => g.Status)
                .HasColumnName("status")
                .HasColumnType("varchar(16)")
                .IsRequired();

            entity.Property(g => g.RespondedAt)
                .HasColumnName("responded_at")
                .HasColumnType("timestamptz");

            entity.Property(g => g.ReviewedBy)
                .HasColumnName("reviewed_by")
                .HasColumnType("bigint");

            entity.Property(g => g.ReviewedAt)
                .HasColumnName("reviewed_at")
                .HasColumnType("timestamptz");

            entity.Property(g => g.ShareAllHistory)
                .HasColumnName("share_all_history")
                .HasColumnType("boolean")
                .IsRequired()
                .HasDefaultValue(false);

            entity.Property(g => g.CreatedAt)
                .HasColumnName("created_at")
                .HasColumnType("timestamptz")
                .IsRequired()
                .HasDefaultValueSql("NOW()");

            // Join requests die with their conversation.
            entity.HasOne(g => g.Conversation)
                .WithMany()
                .HasForeignKey(g => g.ConversationId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(g => g.TargetUser)
                .WithMany()
                .HasForeignKey(g => g.TargetUserId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(g => g.Requester)
                .WithMany()
                .HasForeignKey(g => g.RequestedBy)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(g => g.Reviewer)
                .WithMany()
                .HasForeignKey(g => g.ReviewedBy)
                .OnDelete(DeleteBehavior.Restrict);

            entity.ToTable(t => t.HasCheckConstraint(
                "CK_group_join_requests_status",
                "status IN ('INVITED', 'WAITING_APPROVAL', 'APPROVED', 'REJECTED', 'DECLINED', 'CANCELLED')"));

            // Nobody invites themselves.
            entity.ToTable(t => t.HasCheckConstraint(
                "CK_group_join_requests_no_self", "requested_by <> target_user_id"));

            // Review fields must match the terminal admin decision:
            // APPROVED/REJECTED carry reviewer + timestamp; every other
            // status (including DECLINED, which is the target's own
            // decision) must have them NULL.
            entity.ToTable(t => t.HasCheckConstraint(
                "CK_group_join_requests_review",
                "(status IN ('APPROVED', 'REJECTED') AND reviewed_by IS NOT NULL AND reviewed_at IS NOT NULL) OR (status NOT IN ('APPROVED', 'REJECTED') AND reviewed_by IS NULL AND reviewed_at IS NULL)"));

            // At most one ACTIVE request (INVITED or WAITING_APPROVAL)
            // per (conversation, target user). Terminal rows are kept
            // as history and do not block a new invitation.
            entity.HasIndex(g => new { g.ConversationId, g.TargetUserId })
                .HasFilter("status IN ('INVITED', 'WAITING_APPROVAL')")
                .IsUnique()
                .HasDatabaseName("UX_group_join_requests_active");

            // Invitation inbox for the target user.
            entity.HasIndex(g => g.TargetUserId)
                .HasDatabaseName("IX_group_join_requests_target_user_id");

            // Sent-request lookups by the inviter.
            entity.HasIndex(g => g.RequestedBy)
                .HasDatabaseName("IX_group_join_requests_requested_by");

            // Full per-group request history (the partial unique index
            // above only covers active rows).
            entity.HasIndex(g => g.ConversationId)
                .HasDatabaseName("IX_group_join_requests_conversation_id");
        });

        modelBuilder.Entity<AttachmentEntity>(entity =>
        {
            entity.ToTable("attachments", "public");
            entity.HasKey(a => a.Id);

            entity.Property(a => a.Id)
                .UseIdentityByDefaultColumn()
                .ValueGeneratedOnAdd();

            entity.Property(a => a.MessageId)
                .HasColumnName("message_id")
                .HasColumnType("bigint")
                .IsRequired();

            entity.Property(a => a.OriginalName)
                .HasColumnName("original_name")
                .HasColumnType("varchar(255)")
                .IsRequired();

            entity.Property(a => a.StorageName)
                .HasColumnName("storage_name")
                .HasColumnType("varchar(255)")
                .IsRequired();

            entity.Property(a => a.ContentType)
                .HasColumnName("content_type")
                .HasColumnType("varchar(100)")
                .IsRequired();

            entity.Property(a => a.SizeBytes)
                .HasColumnName("size_bytes")
                .HasColumnType("bigint")
                .IsRequired();

            // SHA-256 integrity digest (M6-T2b): 64 lowercase hex chars,
            // nullable for pre-existing rows; no backfill, no CHECK
            // constraint (format is enforced by the application layer,
            // matching the schema convention of no format checks).
            entity.Property(a => a.Sha256)
                .HasColumnName("sha256")
                .HasColumnType("char(64)")
                .IsRequired(false);

            entity.Property(a => a.CreatedAt)
                .HasColumnName("created_at")
                .HasColumnType("timestamptz")
                .IsRequired()
                .HasDefaultValueSql("NOW()");

            // Attachments die with their message.
            entity.HasOne(a => a.Message)
                .WithMany(m => m.Attachments)
                .HasForeignKey(a => a.MessageId)
                .OnDelete(DeleteBehavior.Cascade);

            // Server-side storage key is globally unique.
            entity.HasIndex(a => a.StorageName)
                .IsUnique()
                .HasDatabaseName("UX_attachments_storage_name");

            // Listing attachments per message.
            entity.HasIndex(a => a.MessageId)
                .HasDatabaseName("IX_attachments_message_id");

            // File size must be positive.
            entity.ToTable(t => t.HasCheckConstraint(
                "CK_attachments_size_positive", "size_bytes > 0"));
        });

        modelBuilder.Entity<MessageDeletionEntity>(entity =>
        {
            entity.ToTable("message_deletions", "public");
            entity.HasKey(d => new { d.MessageId, d.UserId });

            entity.Property(d => d.MessageId)
                .HasColumnName("message_id")
                .HasColumnType("bigint")
                .IsRequired();

            entity.Property(d => d.UserId)
                .HasColumnName("user_id")
                .HasColumnType("bigint")
                .IsRequired();

            entity.Property(d => d.DeletedAt)
                .HasColumnName("deleted_at")
                .HasColumnType("timestamptz")
                .IsRequired()
                .HasDefaultValueSql("NOW()");

            // Deletion markers die with their message.
            entity.HasOne(d => d.Message)
                .WithMany()
                .HasForeignKey(d => d.MessageId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(d => d.User)
                .WithMany()
                .HasForeignKey(d => d.UserId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<MessageReactionEntity>(entity =>
        {
            entity.ToTable("message_reactions", "public");
            entity.HasKey(r => new { r.MessageId, r.UserId });

            entity.Property(r => r.MessageId)
                .HasColumnName("message_id")
                .HasColumnType("bigint")
                .IsRequired();

            entity.Property(r => r.UserId)
                .HasColumnName("user_id")
                .HasColumnType("bigint")
                .IsRequired();

            entity.Property(r => r.Emoji)
                .HasColumnName("emoji")
                .HasColumnType("varchar(32)")
                .IsRequired();

            entity.Property(r => r.CreatedAt)
                .HasColumnName("created_at")
                .HasColumnType("timestamptz")
                .IsRequired()
                .HasDefaultValueSql("NOW()");

            // Reactions die with their message.
            entity.HasOne(r => r.Message)
                .WithMany()
                .HasForeignKey(r => r.MessageId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(r => r.User)
                .WithMany()
                .HasForeignKey(r => r.UserId)
                .OnDelete(DeleteBehavior.Restrict);

            // Reaction lookups per message (the PK already covers
            // (message_id, user_id) lookups).
            entity.HasIndex(r => r.UserId)
                .HasDatabaseName("IX_message_reactions_user_id");

            // Non-empty emoji.
            entity.ToTable(t => t.HasCheckConstraint(
                "CK_message_reactions_emoji_not_empty", "emoji <> ''"));
        });

        modelBuilder.Entity<UserProfileEntity>(entity =>
        {
            entity.ToTable("user_profiles", "public");
            entity.HasKey(p => p.UserId);

            // PK is also the FK: strict 1:1 with accounts.
            entity.Property(p => p.UserId)
                .HasColumnName("user_id")
                .HasColumnType("bigint")
                .IsRequired();

            entity.Property(p => p.DisplayName)
                .HasColumnName("display_name")
                .HasColumnType("varchar(100)")
                .IsRequired();

            entity.Property(p => p.AvatarPath)
                .HasColumnName("avatar_path")
                .HasColumnType("text");

            entity.Property(p => p.Bio)
                .HasColumnName("bio")
                .HasColumnType("text");

            // Biology section (friends-only visibility enforced in the
            // handler layer, never persisted per-viewer).
            entity.Property(p => p.BirthDate)
                .HasColumnName("birth_date")
                .HasColumnType("date");

            entity.Property(p => p.Gender)
                .HasColumnName("gender")
                .HasColumnType("varchar(32)");

            entity.Property(p => p.Address)
                .HasColumnName("address")
                .HasColumnType("varchar(200)");

            entity.Property(p => p.PhoneNumber)
                .HasColumnName("phone_number")
                .HasColumnType("varchar(32)");

            entity.Property(p => p.ShareBioWithFriends)
                .HasColumnName("share_bio_with_friends")
                .HasColumnType("boolean")
                .IsRequired()
                .HasDefaultValue(false);

            entity.Property(p => p.UpdatedAt)
                .HasColumnName("updated_at")
                .HasColumnType("timestamptz")
                .IsRequired()
                .HasDefaultValueSql("NOW()");

            entity.HasOne(p => p.User)
                .WithOne()
                .HasForeignKey<UserProfileEntity>(p => p.UserId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<UserSettingsEntity>(entity =>
        {
            entity.ToTable("user_settings", "public");
            entity.HasKey(s => s.UserId);

            // PK is also the FK: strict 1:1 with accounts.
            entity.Property(s => s.UserId)
                .HasColumnName("user_id")
                .HasColumnType("bigint")
                .IsRequired();

            entity.Property(s => s.NotificationsEnabled)
                .HasColumnName("notifications_enabled")
                .HasColumnType("boolean")
                .IsRequired();

            entity.Property(s => s.ShowOnlineStatus)
                .HasColumnName("show_online_status")
                .HasColumnType("boolean")
                .IsRequired();

            entity.Property(s => s.ShowReadReceipts)
                .HasColumnName("show_read_receipts")
                .HasColumnType("boolean")
                .IsRequired();

            entity.Property(s => s.FriendRequestVisibility)
                .HasColumnName("friend_request_visibility")
                .HasColumnType("varchar(16)")
                .IsRequired();

            entity.Property(s => s.UpdatedAt)
                .HasColumnName("updated_at")
                .HasColumnType("timestamptz")
                .IsRequired()
                .HasDefaultValueSql("NOW()");

            entity.HasOne(s => s.User)
                .WithOne()
                .HasForeignKey<UserSettingsEntity>(s => s.UserId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.ToTable(t => t.HasCheckConstraint(
                "CK_user_settings_friend_request_visibility",
                "friend_request_visibility IN ('EVERYONE', 'FRIENDS', 'NOBODY')"));
        });

        // Round 3 UI: per-user conversation hiding. Composite PK
        // (conversation_id, user_id); both FKs cascade so removing a
        // conversation or account cleans up its hide rows. The hide
        // never touches messages, memberships or the conversation row.
        modelBuilder.Entity<ConversationHideEntity>(entity =>
        {
            entity.ToTable("conversation_hides", "public");
            entity.HasKey(h => new { h.ConversationId, h.UserId });

            entity.Property(h => h.ConversationId)
                .HasColumnName("conversation_id")
                .HasColumnType("bigint")
                .IsRequired();

            entity.Property(h => h.UserId)
                .HasColumnName("user_id")
                .HasColumnType("bigint")
                .IsRequired();

            entity.Property(h => h.HiddenAt)
                .HasColumnName("hidden_at")
                .HasColumnType("timestamptz")
                .IsRequired();

            // Round 7.4: per-user history deletion boundary. Nullable:
            // legacy hide rows (pre-7.4) keep NULL and behave exactly
            // as before (sidebar hiding only, full history visible).
            entity.Property(h => h.LastHiddenMessageId)
                .HasColumnName("last_hidden_message_id")
                .HasColumnType("bigint");

            entity.HasOne(h => h.Conversation)
                .WithMany()
                .HasForeignKey(h => h.ConversationId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(h => h.User)
                .WithMany()
                .HasForeignKey(h => h.UserId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasIndex(h => h.UserId);
        });

        // Group bans (approved decision: sole ADMIN bans/unbans users
        // from a specific group). One row per ban; unbanning sets
        // unbanned_at and preserves the history row. At most one
        // ACTIVE ban per (conversation, banned account) via the
        // partial unique index. FKs restrict-delete so bans survive
        // membership changes and cannot dangle.
        modelBuilder.Entity<GroupBanEntity>(entity =>
        {
            entity.ToTable("group_bans", "public");
            entity.HasKey(b => b.Id);

            entity.Property(b => b.Id)
                .HasColumnName("id")
                .HasColumnType("bigint")
                .UseIdentityAlwaysColumn();

            entity.Property(b => b.ConversationId)
                .HasColumnName("conversation_id")
                .HasColumnType("bigint")
                .IsRequired();

            entity.Property(b => b.BannedAccountId)
                .HasColumnName("banned_account_id")
                .HasColumnType("bigint")
                .IsRequired();

            entity.Property(b => b.BannedByAccountId)
                .HasColumnName("banned_by_account_id")
                .HasColumnType("bigint")
                .IsRequired();

            entity.Property(b => b.BannedAt)
                .HasColumnName("banned_at")
                .HasColumnType("timestamptz")
                .IsRequired();

            entity.Property(b => b.Reason)
                .HasColumnName("reason")
                .HasColumnType("varchar(500)");

            entity.Property(b => b.UnbannedAt)
                .HasColumnName("unbanned_at")
                .HasColumnType("timestamptz");

            entity.Property(b => b.UnbannedByAccountId)
                .HasColumnName("unbanned_by_account_id")
                .HasColumnType("bigint");

            entity.HasOne(b => b.Conversation)
                .WithMany()
                .HasForeignKey(b => b.ConversationId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(b => b.BannedAccount)
                .WithMany()
                .HasForeignKey(b => b.BannedAccountId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(b => b.BannedByAccount)
                .WithMany()
                .HasForeignKey(b => b.BannedByAccountId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasIndex(b => b.BannedAccountId)
                .HasDatabaseName("IX_group_bans_banned_account_id");

            entity.HasIndex(b => new { b.ConversationId, b.BannedAccountId })
                .IsUnique()
                .HasDatabaseName("UX_group_bans_active")
                .HasFilter("unbanned_at IS NULL");

            entity.ToTable("group_bans", "public", t =>
            {
                t.HasCheckConstraint(
                    "CK_group_bans_no_self",
                    "banned_account_id <> banned_by_account_id");

                t.HasCheckConstraint(
                    "CK_group_bans_unban_metadata",
                    "(unbanned_at IS NULL AND unbanned_by_account_id IS NULL) OR (unbanned_at IS NOT NULL AND unbanned_by_account_id IS NOT NULL)");
            });
        });
    }
}
