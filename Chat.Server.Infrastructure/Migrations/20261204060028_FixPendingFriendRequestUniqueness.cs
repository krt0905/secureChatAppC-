using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Chat.Server.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class FixPendingFriendRequestUniqueness : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Replace the column-based partial unique index with a
            // partial unique EXPRESSION index on the canonical pair
            // (LEAST, GREATEST). Both request directions map to the
            // same index tuple, so only one PENDING request can exist
            // per unordered user pair — regardless of which side sent
            // it. sender_id/receiver_id keep their directional
            // semantics; only the uniqueness becomes unordered.
            migrationBuilder.DropIndex(
                name: "UX_friend_requests_pending_pair",
                schema: "public",
                table: "friend_requests");

            migrationBuilder.Sql(
                @"CREATE UNIQUE INDEX UX_friend_requests_pending_pair
                    ON public.friend_requests (LEAST(sender_id, receiver_id), GREATEST(sender_id, receiver_id))
                    WHERE status = 'PENDING'");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                "DROP INDEX IF EXISTS public.UX_friend_requests_pending_pair");

            migrationBuilder.CreateIndex(
                name: "UX_friend_requests_pending_pair",
                schema: "public",
                table: "friend_requests",
                columns: new[] { "sender_id", "receiver_id" },
                unique: true,
                filter: "status = 'PENDING'");
        }
    }
}
