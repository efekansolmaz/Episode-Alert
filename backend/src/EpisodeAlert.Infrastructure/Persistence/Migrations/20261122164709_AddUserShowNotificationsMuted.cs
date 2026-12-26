using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace EpisodeAlert.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddUserShowNotificationsMuted : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "notifications_muted",
                table: "user_shows",
                type: "boolean",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "notifications_muted",
                table: "user_shows");
        }
    }
}
