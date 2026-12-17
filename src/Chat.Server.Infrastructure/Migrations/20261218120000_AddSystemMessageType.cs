using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Chat.Server.Infrastructure.Migrations
{
    /// <summary>
    /// GROUP SYSTEM NOTIFICATIONS: durable group system messages.
    ///
    /// Extends the messages.message_type check constraint to accept
    /// the new 'SYSTEM' value alongside 'TEXT' and 'ATTACHMENT'. A
    /// SYSTEM row is a server-generated group event record (member
    /// added/removed/left, admin transferred) persisted in the group
    /// history so members see it after reconnecting — the previous
    /// groups.event push was ephemeral (in-memory only).
    ///
    /// Safe by construction:
    /// - the constraint is widened, never narrowed: existing TEXT and
    ///   ATTACHMENT rows remain valid, no data rewrite;
    /// - no table or column changes; no data backfill;
    /// - DropCheckConstraint + AddCheckConstraint is the standard
    ///   PostgreSQL path for altering a check constraint.
    /// </summary>
    public partial class AddSystemMessageType : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_messages_message_type",
                schema: "public",
                table: "messages");

            migrationBuilder.AddCheckConstraint(
                name: "CK_messages_message_type",
                schema: "public",
                table: "messages",
                sql: "message_type IN ('TEXT', 'ATTACHMENT', 'SYSTEM')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_messages_message_type",
                schema: "public",
                table: "messages");

            migrationBuilder.AddCheckConstraint(
                name: "CK_messages_message_type",
                schema: "public",
                table: "messages",
                sql: "message_type IN ('TEXT', 'ATTACHMENT')");
        }
    }
}
