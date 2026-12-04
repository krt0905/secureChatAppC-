using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Chat.Server.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddGroupJoinRequests : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "group_join_requests",
                schema: "public",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    conversation_id = table.Column<long>(type: "bigint", nullable: false),
                    target_user_id = table.Column<long>(type: "bigint", nullable: false),
                    requested_by = table.Column<long>(type: "bigint", nullable: false),
                    status = table.Column<string>(type: "varchar(16)", nullable: false),
                    responded_at = table.Column<DateTimeOffset>(type: "timestamptz", nullable: true),
                    reviewed_by = table.Column<long>(type: "bigint", nullable: true),
                    reviewed_at = table.Column<DateTimeOffset>(type: "timestamptz", nullable: true),
                    share_all_history = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamptz", nullable: false, defaultValueSql: "NOW()")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_group_join_requests", x => x.Id);
                    table.CheckConstraint("CK_group_join_requests_no_self", "requested_by <> target_user_id");
                    table.CheckConstraint("CK_group_join_requests_review", "(status IN ('APPROVED', 'REJECTED') AND reviewed_by IS NOT NULL AND reviewed_at IS NOT NULL) OR (status NOT IN ('APPROVED', 'REJECTED') AND reviewed_by IS NULL AND reviewed_at IS NULL)");
                    table.CheckConstraint("CK_group_join_requests_status", "status IN ('INVITED', 'WAITING_APPROVAL', 'APPROVED', 'REJECTED', 'DECLINED', 'CANCELLED')");
                    table.ForeignKey(
                        name: "FK_group_join_requests_accounts_requested_by",
                        column: x => x.requested_by,
                        principalSchema: "public",
                        principalTable: "accounts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_group_join_requests_accounts_reviewed_by",
                        column: x => x.reviewed_by,
                        principalSchema: "public",
                        principalTable: "accounts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_group_join_requests_accounts_target_user_id",
                        column: x => x.target_user_id,
                        principalSchema: "public",
                        principalTable: "accounts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_group_join_requests_conversations_conversation_id",
                        column: x => x.conversation_id,
                        principalSchema: "public",
                        principalTable: "conversations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_group_join_requests_conversation_id",
                schema: "public",
                table: "group_join_requests",
                column: "conversation_id");

            migrationBuilder.CreateIndex(
                name: "IX_group_join_requests_requested_by",
                schema: "public",
                table: "group_join_requests",
                column: "requested_by");

            migrationBuilder.CreateIndex(
                name: "IX_group_join_requests_reviewed_by",
                schema: "public",
                table: "group_join_requests",
                column: "reviewed_by");

            migrationBuilder.CreateIndex(
                name: "IX_group_join_requests_target_user_id",
                schema: "public",
                table: "group_join_requests",
                column: "target_user_id");

            migrationBuilder.CreateIndex(
                name: "UX_group_join_requests_active",
                schema: "public",
                table: "group_join_requests",
                columns: new[] { "conversation_id", "target_user_id" },
                unique: true,
                filter: "status IN ('INVITED', 'WAITING_APPROVAL')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "group_join_requests",
                schema: "public");
        }
    }
}
