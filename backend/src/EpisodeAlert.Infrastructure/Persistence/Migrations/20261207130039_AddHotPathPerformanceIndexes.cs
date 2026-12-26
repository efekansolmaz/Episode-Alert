using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace EpisodeAlert.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddHotPathPerformanceIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "ix_user_episode_progress_user_watched_at",
                table: "user_episode_progress",
                columns: new[] { "user_id", "watched_at" },
                descending: new[] { false, true },
                filter: "is_watched");

            migrationBuilder.CreateIndex(
                name: "ix_scheduled_notifications_claimable_due_at",
                table: "scheduled_notifications",
                column: "due_at_utc",
                filter: "status IN ('pending', 'enqueued')");

            migrationBuilder.CreateIndex(
                name: "ix_scheduled_notifications_pending_user_due",
                table: "scheduled_notifications",
                columns: new[] { "user_id", "due_at_utc" },
                filter: "status = 'pending'");

            migrationBuilder.CreateIndex(
                name: "ix_scheduled_notifications_terminal_updated_at",
                table: "scheduled_notifications",
                column: "updated_at",
                filter: "status NOT IN ('pending', 'enqueued')");

            migrationBuilder.CreateIndex(
                name: "ix_refresh_tokens_active_user_family_expires",
                table: "refresh_tokens",
                columns: new[] { "user_id", "family_id", "expires_at" },
                filter: "revoked_at IS NULL");

            migrationBuilder.CreateIndex(
                name: "ix_refresh_tokens_revoked_at",
                table: "refresh_tokens",
                column: "revoked_at",
                filter: "revoked_at IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ix_platform_availability_show_country",
                table: "platform_availability",
                columns: new[] { "show_id", "country_code" });

            migrationBuilder.CreateIndex(
                name: "ix_platform_availability_show_last_checked",
                table: "platform_availability",
                columns: new[] { "show_id", "last_checked_at" },
                descending: new[] { false, true });

            migrationBuilder.CreateIndex(
                name: "ix_notification_outbox_active_next_attempt",
                table: "notification_outbox",
                column: "next_attempt_at",
                filter: "status IN ('pending', 'processing')");

            migrationBuilder.CreateIndex(
                name: "ix_notification_outbox_pending_user_show",
                table: "notification_outbox",
                columns: new[] { "user_id", "show_id" },
                filter: "status = 'pending'");

            migrationBuilder.CreateIndex(
                name: "ix_notification_outbox_terminal_created_at",
                table: "notification_outbox",
                column: "created_at",
                filter: "status IN ('processed', 'failed')");

            migrationBuilder.CreateIndex(
                name: "ix_notification_history_sent_at",
                table: "notification_history",
                column: "sent_at");

            migrationBuilder.CreateIndex(
                name: "ix_notification_history_unread_in_app",
                table: "notification_history",
                columns: new[] { "user_id", "sent_at" },
                descending: new[] { false, true },
                filter: "channel = 'in_app' AND read_at IS NULL");

            migrationBuilder.CreateIndex(
                name: "ix_notification_devices_inactive_activity",
                table: "notification_devices",
                columns: new[] { "last_used_at", "created_at" },
                filter: "NOT is_active");

            migrationBuilder.CreateIndex(
                name: "ix_episode_source_observations_observed_at",
                table: "episode_source_observations",
                column: "observed_at");

            migrationBuilder.CreateIndex(
                name: "ix_episode_releases_episode_scheduled",
                table: "episode_releases",
                columns: new[] { "episode_id", "scheduled_at_utc" });

            migrationBuilder.CreateIndex(
                name: "ix_episode_releases_verifiable_order",
                table: "episode_releases",
                columns: new[] { "last_verified_at", "scheduled_at_utc" },
                filter: "status IN ('scheduled', 'delayed') AND source <> 'dev_seed'");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_user_episode_progress_user_watched_at",
                table: "user_episode_progress");

            migrationBuilder.DropIndex(
                name: "ix_scheduled_notifications_claimable_due_at",
                table: "scheduled_notifications");

            migrationBuilder.DropIndex(
                name: "ix_scheduled_notifications_pending_user_due",
                table: "scheduled_notifications");

            migrationBuilder.DropIndex(
                name: "ix_scheduled_notifications_terminal_updated_at",
                table: "scheduled_notifications");

            migrationBuilder.DropIndex(
                name: "ix_refresh_tokens_active_user_family_expires",
                table: "refresh_tokens");

            migrationBuilder.DropIndex(
                name: "ix_refresh_tokens_revoked_at",
                table: "refresh_tokens");

            migrationBuilder.DropIndex(
                name: "ix_platform_availability_show_country",
                table: "platform_availability");

            migrationBuilder.DropIndex(
                name: "ix_platform_availability_show_last_checked",
                table: "platform_availability");

            migrationBuilder.DropIndex(
                name: "ix_notification_outbox_active_next_attempt",
                table: "notification_outbox");

            migrationBuilder.DropIndex(
                name: "ix_notification_outbox_pending_user_show",
                table: "notification_outbox");

            migrationBuilder.DropIndex(
                name: "ix_notification_outbox_terminal_created_at",
                table: "notification_outbox");

            migrationBuilder.DropIndex(
                name: "ix_notification_history_sent_at",
                table: "notification_history");

            migrationBuilder.DropIndex(
                name: "ix_notification_history_unread_in_app",
                table: "notification_history");

            migrationBuilder.DropIndex(
                name: "ix_notification_devices_inactive_activity",
                table: "notification_devices");

            migrationBuilder.DropIndex(
                name: "ix_episode_source_observations_observed_at",
                table: "episode_source_observations");

            migrationBuilder.DropIndex(
                name: "ix_episode_releases_episode_scheduled",
                table: "episode_releases");

            migrationBuilder.DropIndex(
                name: "ix_episode_releases_verifiable_order",
                table: "episode_releases");
        }
    }
}
