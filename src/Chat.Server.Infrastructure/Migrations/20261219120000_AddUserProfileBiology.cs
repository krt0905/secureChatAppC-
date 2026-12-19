using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Chat.Server.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddUserProfileBiology : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Biology section: all fields optional; the sharing flag
            // defaults to false (private) so existing rows keep their
            // data hidden from friends until the owner opts in.
            migrationBuilder.AddColumn<DateOnly>(
                name: "birth_date",
                schema: "public",
                table: "user_profiles",
                type: "date",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "gender",
                schema: "public",
                table: "user_profiles",
                type: "varchar(32)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "address",
                schema: "public",
                table: "user_profiles",
                type: "varchar(200)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "phone_number",
                schema: "public",
                table: "user_profiles",
                type: "varchar(32)",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "share_bio_with_friends",
                schema: "public",
                table: "user_profiles",
                type: "boolean",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "share_bio_with_friends",
                schema: "public",
                table: "user_profiles");

            migrationBuilder.DropColumn(
                name: "phone_number",
                schema: "public",
                table: "user_profiles");

            migrationBuilder.DropColumn(
                name: "address",
                schema: "public",
                table: "user_profiles");

            migrationBuilder.DropColumn(
                name: "gender",
                schema: "public",
                table: "user_profiles");

            migrationBuilder.DropColumn(
                name: "birth_date",
                schema: "public",
                table: "user_profiles");
        }
    }
}
