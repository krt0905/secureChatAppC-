using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Chat.Server.Infrastructure.Migrations
{
    /// <summary>
    /// Round 7.4: per-user conversation history deletion boundary.
    /// Adds a nullable last_hidden_message_id column to the existing
    /// conversation_hides table. The column records the id of the
    /// newest live message in the conversation at the moment the user
    /// deleted (hid) it; history and attachment authorization for
    /// that user only return messages with Id &gt; the boundary.
    ///
    /// Safe by construction:
    /// - ADD COLUMN is non-destructive; existing rows, messages,
    ///   attachments and memberships are untouched;
    /// - existing (legacy) rows keep NULL = no history boundary, so
    ///   no user's visible history silently changes;
    /// - no data backfill is performed.
    /// </summary>
    public partial class AddConversationHideBoundary : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "last_hidden_message_id",
                schema: "public",
                table: "conversation_hides",
                type: "bigint",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "last_hidden_message_id",
                schema: "public",
                table: "conversation_hides");
        }
    }
}
