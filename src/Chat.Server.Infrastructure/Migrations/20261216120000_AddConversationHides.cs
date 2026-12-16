using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Chat.Server.Infrastructure.Migrations
{
    /// <summary>
    /// Round 3 UI: per-user conversation hiding. One row per
    /// (conversation, user) who hid the conversation from their own
    /// sidebar; the conversation row, its members and its message
    /// history are never touched. The hidden row stops matching the
    /// conversation list until a NEW message arrives in the
    /// conversation (hidden_at &lt; newest message created_at), which
    /// makes the conversation reappear naturally.
    /// </summary>
    public partial class AddConversationHides : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "conversation_hides",
                schema: "public",
                columns: table => new
                {
                    conversation_id = table.Column<long>(type: "bigint", nullable: false),
                    user_id = table.Column<long>(type: "bigint", nullable: false),
                    hidden_at = table.Column<DateTimeOffset>(type: "timestamptz", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_conversation_hides", x => new { x.conversation_id, x.user_id });
                    table.ForeignKey(
                        name: "FK_conversation_hides_conversations_conversation_id",
                        column: x => x.conversation_id,
                        principalSchema: "public",
                        principalTable: "conversations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_conversation_hides_accounts_user_id",
                        column: x => x.user_id,
                        principalSchema: "public",
                        principalTable: "accounts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_conversation_hides_user_id",
                schema: "public",
                table: "conversation_hides",
                column: "user_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "conversation_hides",
                schema: "public");
        }
    }
}
