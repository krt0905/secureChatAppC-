using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Chat.Server.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddMessagingAttachmentsReactions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_messages_sender_account_id",
                schema: "public",
                table: "messages");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "deleted_at",
                schema: "public",
                table: "messages",
                type: "timestamptz",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "message_type",
                schema: "public",
                table: "messages",
                type: "varchar(20)",
                nullable: false,
                // Backfill legacy Global Chat rows as TEXT so they pass
                // CK_messages_message_type; the default is dropped again
                // below so the column matches the EF model exactly.
                defaultValue: "TEXT");

            migrationBuilder.AddColumn<Guid>(
                name: "operation_id",
                schema: "public",
                table: "messages",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "reply_to_id",
                schema: "public",
                table: "messages",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "updated_at",
                schema: "public",
                table: "messages",
                type: "timestamptz",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "attachments",
                schema: "public",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    message_id = table.Column<long>(type: "bigint", nullable: false),
                    original_name = table.Column<string>(type: "varchar(255)", nullable: false),
                    storage_name = table.Column<string>(type: "varchar(255)", nullable: false),
                    content_type = table.Column<string>(type: "varchar(100)", nullable: false),
                    size_bytes = table.Column<long>(type: "bigint", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamptz", nullable: false, defaultValueSql: "NOW()")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_attachments", x => x.Id);
                    table.CheckConstraint("CK_attachments_size_positive", "size_bytes > 0");
                    table.ForeignKey(
                        name: "FK_attachments_messages_message_id",
                        column: x => x.message_id,
                        principalSchema: "public",
                        principalTable: "messages",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "message_deletions",
                schema: "public",
                columns: table => new
                {
                    message_id = table.Column<long>(type: "bigint", nullable: false),
                    user_id = table.Column<long>(type: "bigint", nullable: false),
                    deleted_at = table.Column<DateTimeOffset>(type: "timestamptz", nullable: false, defaultValueSql: "NOW()")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_message_deletions", x => new { x.message_id, x.user_id });
                    table.ForeignKey(
                        name: "FK_message_deletions_accounts_user_id",
                        column: x => x.user_id,
                        principalSchema: "public",
                        principalTable: "accounts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_message_deletions_messages_message_id",
                        column: x => x.message_id,
                        principalSchema: "public",
                        principalTable: "messages",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "message_reactions",
                schema: "public",
                columns: table => new
                {
                    message_id = table.Column<long>(type: "bigint", nullable: false),
                    user_id = table.Column<long>(type: "bigint", nullable: false),
                    emoji = table.Column<string>(type: "varchar(16)", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamptz", nullable: false, defaultValueSql: "NOW()")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_message_reactions", x => new { x.message_id, x.user_id, x.emoji });
                    table.CheckConstraint("CK_message_reactions_emoji_not_empty", "emoji <> ''");
                    table.ForeignKey(
                        name: "FK_message_reactions_accounts_user_id",
                        column: x => x.user_id,
                        principalSchema: "public",
                        principalTable: "accounts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_message_reactions_messages_message_id",
                        column: x => x.message_id,
                        principalSchema: "public",
                        principalTable: "messages",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_messages_reply_to_id",
                schema: "public",
                table: "messages",
                column: "reply_to_id");

            migrationBuilder.CreateIndex(
                name: "UX_messages_sender_operation",
                schema: "public",
                table: "messages",
                columns: new[] { "sender_account_id", "operation_id" },
                unique: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_messages_message_type",
                schema: "public",
                table: "messages",
                sql: "message_type IN ('TEXT', 'ATTACHMENT')");

            // Remove the temporary backfill default so the column matches
            // the EF model (no default); new rows always supply a type.
            migrationBuilder.Sql(
                "ALTER TABLE public.messages ALTER COLUMN message_type DROP DEFAULT;");

            migrationBuilder.CreateIndex(
                name: "IX_attachments_message_id",
                schema: "public",
                table: "attachments",
                column: "message_id");

            migrationBuilder.CreateIndex(
                name: "UX_attachments_storage_name",
                schema: "public",
                table: "attachments",
                column: "storage_name",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_message_deletions_user_id",
                schema: "public",
                table: "message_deletions",
                column: "user_id");

            migrationBuilder.CreateIndex(
                name: "IX_message_reactions_message_id",
                schema: "public",
                table: "message_reactions",
                column: "message_id");

            migrationBuilder.CreateIndex(
                name: "IX_message_reactions_user_id",
                schema: "public",
                table: "message_reactions",
                column: "user_id");

            migrationBuilder.AddForeignKey(
                name: "FK_messages_messages_reply_to_id",
                schema: "public",
                table: "messages",
                column: "reply_to_id",
                principalSchema: "public",
                principalTable: "messages",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_messages_messages_reply_to_id",
                schema: "public",
                table: "messages");

            migrationBuilder.DropTable(
                name: "attachments",
                schema: "public");

            migrationBuilder.DropTable(
                name: "message_deletions",
                schema: "public");

            migrationBuilder.DropTable(
                name: "message_reactions",
                schema: "public");

            migrationBuilder.DropIndex(
                name: "IX_messages_reply_to_id",
                schema: "public",
                table: "messages");

            migrationBuilder.DropIndex(
                name: "UX_messages_sender_operation",
                schema: "public",
                table: "messages");

            migrationBuilder.DropCheckConstraint(
                name: "CK_messages_message_type",
                schema: "public",
                table: "messages");

            migrationBuilder.DropColumn(
                name: "deleted_at",
                schema: "public",
                table: "messages");

            migrationBuilder.DropColumn(
                name: "message_type",
                schema: "public",
                table: "messages");

            migrationBuilder.DropColumn(
                name: "operation_id",
                schema: "public",
                table: "messages");

            migrationBuilder.DropColumn(
                name: "reply_to_id",
                schema: "public",
                table: "messages");

            migrationBuilder.DropColumn(
                name: "updated_at",
                schema: "public",
                table: "messages");

            migrationBuilder.CreateIndex(
                name: "IX_messages_sender_account_id",
                schema: "public",
                table: "messages",
                column: "sender_account_id");
        }
    }
}
