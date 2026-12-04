using Chat.Server.Core;
using Chat.Server.Core.Auth;
using Microsoft.EntityFrameworkCore;

namespace Chat.Server.Infrastructure;

/// <summary>
/// EF Core mapping of the existing accounts table
/// (Chat.Server/Database/schema.sql). Column names, types and the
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
/// </summary>
public sealed class MessageEntity
{
    public long Id { get; set; }
    public long SenderAccountId { get; set; }
    public string Content { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>Null for legacy Global Chat messages.</summary>
    public long? ConversationId { get; set; }

    public AccountEntity? Sender { get; set; }
    public ConversationEntity? Conversation { get; set; }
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

public sealed class ChatDbContext : DbContext
{
    public ChatDbContext(DbContextOptions<ChatDbContext> options)
        : base(options)
    {
    }

    public DbSet<AccountEntity> Accounts => Set<AccountEntity>();
    public DbSet<MessageEntity> Messages => Set<MessageEntity>();
    public DbSet<ConversationEntity> Conversations => Set<ConversationEntity>();
    public DbSet<ConversationMemberEntity> ConversationMembers => Set<ConversationMemberEntity>();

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

            // Canonical-pair uniqueness for private conversations:
            // user_low < user_high, one row per unordered pair. A CHECK
            // constraint forces the canonical order (min, max) and a
            // single unique index on (user_low_id, user_high_id) then
            // guarantees one PRIVATE conversation per unordered pair.
            entity.Property<long>("UserLowId")
                .HasColumnName("user_low_id")
                .HasColumnType("bigint");
            entity.Property<long>("UserHighId")
                .HasColumnName("user_high_id")
                .HasColumnType("bigint");

            entity.ToTable(t => t.HasCheckConstraint(
                "CK_conversations_canonical_pair",
                "type != 'PRIVATE' OR (user_low_id IS NOT NULL AND user_high_id IS NOT NULL AND user_low_id < user_high_id)"));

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

            // Authorization lookups by user (SDD §2.1).
            entity.HasIndex(cm => cm.AccountId)
                .HasDatabaseName("IX_conversation_members_account_id");

            // last_read_message_id must point into the same conversation;
            // composite FK to messages(id, conversation_id) added in migration.
            entity.HasIndex(cm => cm.LastReadMessageId)
                .HasDatabaseName("IX_conversation_members_last_read_message_id");
        });
    }
}
