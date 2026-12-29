using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace EpisodeAlert.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddEmailNotificationSupport : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "email_consent_updated_at",
                table: "notification_preferences",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "email_delivery_suppressed_at",
                table: "notification_preferences",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "email_delivery_suppression_cleared_at",
                table: "notification_preferences",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "email_delivery_suppression_reason",
                table: "notification_preferences",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "email_failure_count",
                table: "notification_preferences",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "email_last_accepted_message_created_at",
                table: "notification_preferences",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "email_last_delivered_at",
                table: "notification_preferences",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "email_last_permanent_failure_at",
                table: "notification_preferences",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "email_unsubscribed_at",
                table: "notification_preferences",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "ck_notification_preferences_email_failure_count",
                table: "notification_preferences",
                sql: "email_failure_count >= 0");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_notification_preferences_email_failure_count",
                table: "notification_preferences");

            migrationBuilder.DropColumn(
                name: "email_consent_updated_at",
                table: "notification_preferences");

            migrationBuilder.DropColumn(
                name: "email_delivery_suppressed_at",
                table: "notification_preferences");

            migrationBuilder.DropColumn(
                name: "email_delivery_suppression_cleared_at",
                table: "notification_preferences");

            migrationBuilder.DropColumn(
                name: "email_delivery_suppression_reason",
                table: "notification_preferences");

            migrationBuilder.DropColumn(
                name: "email_failure_count",
                table: "notification_preferences");

            migrationBuilder.DropColumn(
                name: "email_last_accepted_message_created_at",
                table: "notification_preferences");

            migrationBuilder.DropColumn(
                name: "email_last_delivered_at",
                table: "notification_preferences");

            migrationBuilder.DropColumn(
                name: "email_last_permanent_failure_at",
                table: "notification_preferences");

            migrationBuilder.DropColumn(
                name: "email_unsubscribed_at",
                table: "notification_preferences");
        }
    }
}
