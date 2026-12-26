using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace EpisodeAlert.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddUserStreamingServices : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "user_streaming_services",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    platform_key = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    streaming_platform_id = table.Column<Guid>(type: "uuid", nullable: true),
                    tmdb_provider_id = table.Column<int>(type: "integer", nullable: true),
                    display_name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    logo_path = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_user_streaming_services", x => x.id);
                    table.CheckConstraint("ck_user_streaming_services_display_name", "char_length(btrim(display_name)) > 0");
                    table.CheckConstraint("ck_user_streaming_services_platform_key", "char_length(btrim(platform_key)) > 0");
                    table.ForeignKey(
                        name: "fk_user_streaming_services_asp_net_users_user_id",
                        column: x => x.user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_user_streaming_services_streaming_platforms_streaming_platf",
                        column: x => x.streaming_platform_id,
                        principalTable: "streaming_platforms",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateIndex(
                name: "ix_user_streaming_services_streaming_platform_id",
                table: "user_streaming_services",
                column: "streaming_platform_id",
                filter: "streaming_platform_id IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ix_user_streaming_services_user_id_platform_key",
                table: "user_streaming_services",
                columns: new[] { "user_id", "platform_key" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "user_streaming_services");
        }
    }
}
