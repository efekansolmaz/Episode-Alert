using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace EpisodeAlert.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddOutboxScheduledNotificationIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "ix_notification_outbox_scheduled_notification_id",
                table: "notification_outbox",
                column: "scheduled_notification_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_notification_outbox_scheduled_notification_id",
                table: "notification_outbox");
        }
    }
}
