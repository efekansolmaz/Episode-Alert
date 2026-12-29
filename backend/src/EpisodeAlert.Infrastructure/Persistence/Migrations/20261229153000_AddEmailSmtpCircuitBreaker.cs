using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace EpisodeAlert.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddEmailSmtpCircuitBreaker : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "smtp_circuit_breaker_states",
                columns: table => new
                {
                    name = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    state = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    consecutive_failures = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    opened_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    cooldown_until = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    last_failure_category = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    half_open_probe_owner = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    half_open_probe_started_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    reset_epoch = table.Column<long>(type: "bigint", nullable: false, defaultValue: 0L),
                    state_generation = table.Column<long>(type: "bigint", nullable: false, defaultValue: 0L),
                    version = table.Column<long>(type: "bigint", nullable: false, defaultValue: 0L),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_smtp_circuit_breaker_states", x => x.name);
                    table.CheckConstraint("ck_smtp_circuit_breaker_states_consecutive_failures", "consecutive_failures >= 0");
                    table.CheckConstraint("ck_smtp_circuit_breaker_states_reset_epoch", "reset_epoch >= 0");
                    table.CheckConstraint("ck_smtp_circuit_breaker_states_state", "state IN ('closed', 'open', 'half_open')");
                    table.CheckConstraint("ck_smtp_circuit_breaker_states_state_generation", "state_generation >= 0");
                    table.CheckConstraint("ck_smtp_circuit_breaker_states_version", "version >= 0");
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "smtp_circuit_breaker_states");
        }
    }
}
