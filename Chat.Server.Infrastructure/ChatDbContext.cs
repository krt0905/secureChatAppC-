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
/// </summary>
public sealed class MessageEntity
{
    public long Id { get; set; }
    public long SenderAccountId { get; set; }
    public string Content { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }

    public AccountEntity? Sender { get; set; }
}

public sealed class ChatDbContext : DbContext
{
    public ChatDbContext(DbContextOptions<ChatDbContext> options)
        : base(options)
    {
    }

    public DbSet<AccountEntity> Accounts => Set<AccountEntity>();
    public DbSet<MessageEntity> Messages => Set<MessageEntity>();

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
        });
    }
}
