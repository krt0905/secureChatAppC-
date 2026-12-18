using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Chat.Server.Infrastructure.Migrations
{
    /// <summary>
    /// Group ban (approved decision: sole ADMIN can ban/unban users
    /// from a specific group). One row per ban; unbanning sets
    /// unbanned_at and preserves the ban history. At most one ACTIVE
    /// ban per (conversation, banned account) via the partial unique
    /// index UX_group_bans_active WHERE unbanned_at IS NULL. FKs to
    /// conversations (cascade) and accounts (restrict) so bans
    /// survive membership changes and cannot dangle.
    /// </summary>
    public partial class AddGroupBans : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "group_bans",
                schema: "public",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityAlwaysColumn),
                    conversation_id = table.Column<long>(type: "bigint", nullable: false),
                    banned_account_id = table.Column<long>(type: "bigint", nullable: false),
                    banned_by_account_id = table.Column<long>(type: "bigint", nullable: false),
                    banned_at = table.Column<DateTimeOffset>(type: "timestamptz", nullable: false),
                    reason = table.Column<string>(type: "varchar(500)", nullable: true),
                    unbanned_at = table.Column<DateTimeOffset>(type: "timestamptz", nullable: true),
                    unbanned_by_account_id = table.Column<long>(type: "bigint", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_group_bans", x => x.id);
                    table.CheckConstraint(
                        "CK_group_bans_no_self",
                        "banned_account_id <> banned_by_account_id");
                    table.CheckConstraint(
                        "CK_group_bans_unban_metadata",
                        "(unbanned_at IS NULL AND unbanned_by_account_id IS NULL) OR (unbanned_at IS NOT NULL AND unbanned_by_account_id IS NOT NULL)");
                    table.ForeignKey(
                        name: "FK_group_bans_conversations_conversation_id",
                        column: x => x.conversation_id,
                        principalSchema: "public",
                        principalTable: "conversations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_group_bans_accounts_banned_account_id",
                        column: x => x.banned_account_id,
                        principalSchema: "public",
                        principalTable: "accounts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_group_bans_accounts_banned_by_account_id",
                        column: x => x.banned_by_account_id,
                        principalSchema: "public",
                        principalTable: "accounts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_group_bans_banned_account_id",
                schema: "public",
                table: "group_bans",
                column: "banned_account_id");

            migrationBuilder.CreateIndex(
                name: "UX_group_bans_active",
                schema: "public",
                table: "group_bans",
                columns: new[] { "conversation_id", "banned_account_id" },
                unique: true,
                filter: "unbanned_at IS NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "group_bans",
                schema: "public");
        }
    }
}
