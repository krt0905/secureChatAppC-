using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Chat.Server.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class RefineMessagingSchema : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropPrimaryKey(
                name: "PK_message_reactions",
                schema: "public",
                table: "message_reactions");

            migrationBuilder.DropIndex(
                name: "IX_message_reactions_message_id",
                schema: "public",
                table: "message_reactions");

            migrationBuilder.AlterColumn<string>(
                name: "emoji",
                schema: "public",
                table: "message_reactions",
                type: "varchar(32)",
                nullable: false,
                oldClrType: typeof(string),
                oldType: "varchar(16)");

            migrationBuilder.AddPrimaryKey(
                name: "PK_message_reactions",
                schema: "public",
                table: "message_reactions",
                columns: new[] { "message_id", "user_id" });

            // Same-conversation reply rule: a reply must belong to the
            // same conversation as the message it references (NULL
            // conversation_id is its own bucket — legacy Global Chat).
            // PostgreSQL does not allow subqueries in CHECK constraints,
            // so the rule is enforced by a trigger function instead —
            // the standard compatible solution. The trigger fires on
            // INSERT and UPDATE of reply_to_id/conversation_id.
            migrationBuilder.Sql(
                @"CREATE OR REPLACE FUNCTION fn_check_reply_same_conversation()
                    RETURNS trigger AS $$
                  BEGIN
                    IF NEW.reply_to_id IS NOT NULL THEN
                      IF NEW.conversation_id IS NULL THEN
                        -- A reply must itself live in a conversation.
                        RAISE EXCEPTION 'reply message must have a conversation_id';
                      END IF;
                      IF NOT EXISTS (
                          SELECT 1 FROM public.messages target
                          WHERE target.""Id"" = NEW.reply_to_id
                            AND target.conversation_id = NEW.conversation_id) THEN
                        RAISE EXCEPTION 'reply_to_id % does not reference a message in the same conversation', NEW.reply_to_id;
                      END IF;
                    END IF;
                    RETURN NEW;
                  END;
                  $$ LANGUAGE plpgsql");

            migrationBuilder.Sql(
                @"CREATE TRIGGER trg_messages_reply_same_conversation
                    BEFORE INSERT OR UPDATE OF reply_to_id, conversation_id ON public.messages
                    FOR EACH ROW EXECUTE FUNCTION fn_check_reply_same_conversation()");

            // Unique (conversation_id, Id) — supports the trigger's
            // lookup and any future composite FK; Id is unique anyway
            // so the extra uniqueness costs nothing.
            migrationBuilder.Sql(
                @"CREATE UNIQUE INDEX UX_messages_conversation_id_Id
                    ON public.messages (conversation_id, ""Id"")
                    WHERE conversation_id IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropPrimaryKey(
                name: "PK_message_reactions",
                schema: "public",
                table: "message_reactions");

            migrationBuilder.Sql(
                "DROP TRIGGER IF EXISTS trg_messages_reply_same_conversation ON public.messages");

            migrationBuilder.Sql(
                "DROP FUNCTION IF EXISTS public.fn_check_reply_same_conversation()");

            migrationBuilder.Sql(
                "DROP INDEX IF EXISTS public.UX_messages_conversation_id_Id");

            migrationBuilder.AlterColumn<string>(
                name: "emoji",
                schema: "public",
                table: "message_reactions",
                type: "varchar(16)",
                nullable: false,
                oldClrType: typeof(string),
                oldType: "varchar(32)");

            migrationBuilder.AddPrimaryKey(
                name: "PK_message_reactions",
                schema: "public",
                table: "message_reactions",
                columns: new[] { "message_id", "user_id", "emoji" });

            migrationBuilder.CreateIndex(
                name: "IX_message_reactions_message_id",
                schema: "public",
                table: "message_reactions",
                column: "message_id");
        }
    }
}
