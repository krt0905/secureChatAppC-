using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Chat.Server.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddConversations : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "conversation_id",
                schema: "public",
                table: "messages",
                type: "bigint",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "conversations",
                schema: "public",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    type = table.Column<string>(type: "varchar(16)", nullable: false),
                    name = table.Column<string>(type: "varchar(100)", nullable: true),
                    created_by = table.Column<long>(type: "bigint", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamptz", nullable: false, defaultValueSql: "NOW()"),
                    deleted_at = table.Column<DateTimeOffset>(type: "timestamptz", nullable: true),
                    user_high_id = table.Column<long>(type: "bigint", nullable: false),
                    user_low_id = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_conversations", x => x.Id);
                    table.CheckConstraint("CK_conversations_canonical_pair", "type != 'PRIVATE' OR (user_low_id IS NOT NULL AND user_high_id IS NOT NULL AND user_low_id < user_high_id)");
                    table.CheckConstraint("CK_conversations_type", "type IN ('PRIVATE', 'GROUP')");
                    table.ForeignKey(
                        name: "FK_conversations_accounts_created_by",
                        column: x => x.created_by,
                        principalSchema: "public",
                        principalTable: "accounts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "conversation_members",
                schema: "public",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    conversation_id = table.Column<long>(type: "bigint", nullable: false),
                    account_id = table.Column<long>(type: "bigint", nullable: false),
                    role = table.Column<string>(type: "varchar(16)", nullable: false),
                    joined_at = table.Column<DateTimeOffset>(type: "timestamptz", nullable: false, defaultValueSql: "NOW()"),
                    left_at = table.Column<DateTimeOffset>(type: "timestamptz", nullable: true),
                    history_access_from = table.Column<DateTimeOffset>(type: "timestamptz", nullable: true),
                    last_read_message_id = table.Column<long>(type: "bigint", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_conversation_members", x => x.Id);
                    table.CheckConstraint("CK_conversation_members_role", "role IN ('ADMIN', 'MEMBER')");
                    table.ForeignKey(
                        name: "FK_conversation_members_accounts_account_id",
                        column: x => x.account_id,
                        principalSchema: "public",
                        principalTable: "accounts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_conversation_members_conversations_conversation_id",
                        column: x => x.conversation_id,
                        principalSchema: "public",
                        principalTable: "conversations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_messages_conversation_id_Id",
                schema: "public",
                table: "messages",
                columns: new[] { "conversation_id", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_conversation_members_account_id",
                schema: "public",
                table: "conversation_members",
                column: "account_id");

            migrationBuilder.CreateIndex(
                name: "IX_conversation_members_last_read_message_id",
                schema: "public",
                table: "conversation_members",
                column: "last_read_message_id");

            migrationBuilder.CreateIndex(
                name: "UX_conversation_members_active",
                schema: "public",
                table: "conversation_members",
                columns: new[] { "conversation_id", "account_id" },
                unique: true,
                filter: "left_at IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_conversations_created_by",
                schema: "public",
                table: "conversations",
                column: "created_by");

            migrationBuilder.CreateIndex(
                name: "UX_conversations_private_pair",
                schema: "public",
                table: "conversations",
                columns: new[] { "user_low_id", "user_high_id" },
                unique: true,
                filter: "type = 'PRIVATE'");

            migrationBuilder.AddForeignKey(
                name: "FK_messages_conversations_conversation_id",
                schema: "public",
                table: "messages",
                column: "conversation_id",
                principalSchema: "public",
                principalTable: "conversations",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_messages_conversations_conversation_id",
                schema: "public",
                table: "messages");

            migrationBuilder.DropTable(
                name: "conversation_members",
                schema: "public");

            migrationBuilder.DropTable(
                name: "conversations",
                schema: "public");

            migrationBuilder.DropIndex(
                name: "IX_messages_conversation_id_Id",
                schema: "public",
                table: "messages");

            migrationBuilder.DropColumn(
                name: "conversation_id",
                schema: "public",
                table: "messages");
        }
    }
}
