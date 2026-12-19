using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Chat.Server.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddMessageRecalledAt : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // M7-02: recall marker ("delete for everyone"). Additive,
            // non-destructive: existing message rows keep recalled_at
            // NULL (live). The row stays in history for every
            // authorized viewer as the neutral recalled placeholder;
            // content/attachment/reaction withholding is enforced by
            // the query layer, not by the column itself.
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "recalled_at",
                schema: "public",
                table: "messages",
                type: "timestamptz",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_messages_recalled_at",
                schema: "public",
                table: "messages",
                column: "recalled_at");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_messages_recalled_at",
                schema: "public",
                table: "messages");

            migrationBuilder.DropColumn(
                name: "recalled_at",
                schema: "public",
                table: "messages");
        }
    }
}
