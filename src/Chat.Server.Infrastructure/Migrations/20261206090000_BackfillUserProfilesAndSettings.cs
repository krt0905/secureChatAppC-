using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Chat.Server.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class BackfillUserProfilesAndSettings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // M3-T3.1: backfill existing accounts that predate the
            // user_profiles / user_settings tables (added in
            // AddUserProfilesAndSettings). Idempotent by construction:
            // each INSERT is guarded by NOT EXISTS, so re-running the
            // statements (or applying the migration to a database where
            // some accounts already have rows) never creates duplicates
            // and never overwrites existing rows.

            // Profiles: display_name defaults to the account username;
            // avatar_path and bio stay NULL (avatar upload and bio
            // editing are later features).
            migrationBuilder.Sql(
                @"INSERT INTO public.user_profiles (user_id, display_name, avatar_path, bio, updated_at)
                  SELECT a.""Id"", a.username, NULL, NULL, NOW()
                  FROM public.accounts a
                  WHERE NOT EXISTS (
                      SELECT 1 FROM public.user_profiles p
                      WHERE p.user_id = a.""Id"")");

            // Settings: approved defaults (notifications on, online
            // status visible, read receipts visible, friend requests
            // from everyone) — identical to what registration creates.
            migrationBuilder.Sql(
                @"INSERT INTO public.user_settings
                      (user_id, notifications_enabled, show_online_status,
                       show_read_receipts, friend_request_visibility, updated_at)
                  SELECT a.""Id"", TRUE, TRUE, TRUE, 'EVERYONE', NOW()
                  FROM public.accounts a
                  WHERE NOT EXISTS (
                      SELECT 1 FROM public.user_settings s
                      WHERE s.user_id = a.""Id"")");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // The backfill only adds rows that the application would
            // have created at registration anyway; removing them again
            // would leave pre-existing accounts without profiles, so
            // Down is a no-op. The tables themselves are dropped by
            // reverting AddUserProfilesAndSettings.
        }
    }
}
