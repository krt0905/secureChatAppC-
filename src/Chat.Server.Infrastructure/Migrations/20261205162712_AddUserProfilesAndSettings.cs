using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Chat.Server.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddUserProfilesAndSettings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "user_profiles",
                schema: "public",
                columns: table => new
                {
                    user_id = table.Column<long>(type: "bigint", nullable: false),
                    display_name = table.Column<string>(type: "varchar(100)", nullable: false),
                    avatar_path = table.Column<string>(type: "text", nullable: true),
                    bio = table.Column<string>(type: "text", nullable: true),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamptz", nullable: false, defaultValueSql: "NOW()")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_user_profiles", x => x.user_id);
                    table.ForeignKey(
                        name: "FK_user_profiles_accounts_user_id",
                        column: x => x.user_id,
                        principalSchema: "public",
                        principalTable: "accounts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "user_settings",
                schema: "public",
                columns: table => new
                {
                    user_id = table.Column<long>(type: "bigint", nullable: false),
                    notifications_enabled = table.Column<bool>(type: "boolean", nullable: false),
                    show_online_status = table.Column<bool>(type: "boolean", nullable: false),
                    show_read_receipts = table.Column<bool>(type: "boolean", nullable: false),
                    friend_request_visibility = table.Column<string>(type: "varchar(16)", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamptz", nullable: false, defaultValueSql: "NOW()")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_user_settings", x => x.user_id);
                    table.CheckConstraint("CK_user_settings_friend_request_visibility", "friend_request_visibility IN ('EVERYONE', 'FRIENDS', 'NOBODY')");
                    table.ForeignKey(
                        name: "FK_user_settings_accounts_user_id",
                        column: x => x.user_id,
                        principalSchema: "public",
                        principalTable: "accounts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "user_profiles",
                schema: "public");

            migrationBuilder.DropTable(
                name: "user_settings",
                schema: "public");
        }
    }
}
