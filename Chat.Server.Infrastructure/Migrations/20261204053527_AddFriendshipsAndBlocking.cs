using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Chat.Server.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddFriendshipsAndBlocking : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_conversations_canonical_pair",
                schema: "public",
                table: "conversations");

            migrationBuilder.AlterColumn<long>(
                name: "user_low_id",
                schema: "public",
                table: "conversations",
                type: "bigint",
                nullable: true,
                oldClrType: typeof(long),
                oldType: "bigint");

            migrationBuilder.AlterColumn<long>(
                name: "user_high_id",
                schema: "public",
                table: "conversations",
                type: "bigint",
                nullable: true,
                oldClrType: typeof(long),
                oldType: "bigint");

            migrationBuilder.CreateTable(
                name: "blocked_users",
                schema: "public",
                columns: table => new
                {
                    blocker_id = table.Column<long>(type: "bigint", nullable: false),
                    blocked_id = table.Column<long>(type: "bigint", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamptz", nullable: false, defaultValueSql: "NOW()")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_blocked_users", x => new { x.blocker_id, x.blocked_id });
                    table.CheckConstraint("CK_blocked_users_no_self", "blocker_id <> blocked_id");
                    table.ForeignKey(
                        name: "FK_blocked_users_accounts_blocked_id",
                        column: x => x.blocked_id,
                        principalSchema: "public",
                        principalTable: "accounts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_blocked_users_accounts_blocker_id",
                        column: x => x.blocker_id,
                        principalSchema: "public",
                        principalTable: "accounts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "friend_requests",
                schema: "public",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    sender_id = table.Column<long>(type: "bigint", nullable: false),
                    receiver_id = table.Column<long>(type: "bigint", nullable: false),
                    status = table.Column<string>(type: "varchar(16)", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamptz", nullable: false, defaultValueSql: "NOW()"),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamptz", nullable: false, defaultValueSql: "NOW()"),
                    reviewed_at = table.Column<DateTimeOffset>(type: "timestamptz", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_friend_requests", x => x.Id);
                    table.CheckConstraint("CK_friend_requests_no_self", "sender_id <> receiver_id");
                    table.CheckConstraint("CK_friend_requests_status", "status IN ('PENDING', 'ACCEPTED', 'REJECTED', 'CANCELLED')");
                    table.ForeignKey(
                        name: "FK_friend_requests_accounts_receiver_id",
                        column: x => x.receiver_id,
                        principalSchema: "public",
                        principalTable: "accounts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_friend_requests_accounts_sender_id",
                        column: x => x.sender_id,
                        principalSchema: "public",
                        principalTable: "accounts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "friendships",
                schema: "public",
                columns: table => new
                {
                    user_id_1 = table.Column<long>(type: "bigint", nullable: false),
                    user_id_2 = table.Column<long>(type: "bigint", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamptz", nullable: false, defaultValueSql: "NOW()")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_friendships", x => new { x.user_id_1, x.user_id_2 });
                    table.CheckConstraint("CK_friendships_canonical", "user_id_1 < user_id_2");
                    table.ForeignKey(
                        name: "FK_friendships_accounts_user_id_1",
                        column: x => x.user_id_1,
                        principalSchema: "public",
                        principalTable: "accounts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_friendships_accounts_user_id_2",
                        column: x => x.user_id_2,
                        principalSchema: "public",
                        principalTable: "accounts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.AddCheckConstraint(
                name: "CK_conversations_canonical_pair",
                schema: "public",
                table: "conversations",
                sql: "(type = 'PRIVATE' AND user_low_id IS NOT NULL AND user_high_id IS NOT NULL AND user_low_id < user_high_id) OR (type = 'GROUP' AND user_low_id IS NULL AND user_high_id IS NULL)");

            migrationBuilder.CreateIndex(
                name: "IX_blocked_users_blocked_id",
                schema: "public",
                table: "blocked_users",
                column: "blocked_id");

            migrationBuilder.CreateIndex(
                name: "IX_friend_requests_receiver_id",
                schema: "public",
                table: "friend_requests",
                column: "receiver_id");

            migrationBuilder.CreateIndex(
                name: "IX_friend_requests_sender_id",
                schema: "public",
                table: "friend_requests",
                column: "sender_id");

            migrationBuilder.CreateIndex(
                name: "UX_friend_requests_pending_pair",
                schema: "public",
                table: "friend_requests",
                columns: new[] { "sender_id", "receiver_id" },
                unique: true,
                filter: "status = 'PENDING'");

            migrationBuilder.CreateIndex(
                name: "IX_friendships_user_id_2",
                schema: "public",
                table: "friendships",
                column: "user_id_2");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "blocked_users",
                schema: "public");

            migrationBuilder.DropTable(
                name: "friend_requests",
                schema: "public");

            migrationBuilder.DropTable(
                name: "friendships",
                schema: "public");

            migrationBuilder.DropCheckConstraint(
                name: "CK_conversations_canonical_pair",
                schema: "public",
                table: "conversations");

            migrationBuilder.AlterColumn<long>(
                name: "user_low_id",
                schema: "public",
                table: "conversations",
                type: "bigint",
                nullable: false,
                defaultValue: 0L,
                oldClrType: typeof(long),
                oldType: "bigint",
                oldNullable: true);

            migrationBuilder.AlterColumn<long>(
                name: "user_high_id",
                schema: "public",
                table: "conversations",
                type: "bigint",
                nullable: false,
                defaultValue: 0L,
                oldClrType: typeof(long),
                oldType: "bigint",
                oldNullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_conversations_canonical_pair",
                schema: "public",
                table: "conversations",
                sql: "type != 'PRIVATE' OR (user_low_id IS NOT NULL AND user_high_id IS NOT NULL AND user_low_id < user_high_id)");
        }
    }
}
