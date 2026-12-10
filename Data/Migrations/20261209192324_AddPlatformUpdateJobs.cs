using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DbAccessManager.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddPlatformUpdateJobs : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "PlatformUpdateJobs",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    FromVersion = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    TargetVersion = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ReleaseUrl = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    ReleaseNotes = table.Column<string>(type: "text", nullable: true),
                    Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    TriggerMode = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    ScheduledForUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ScheduledBannerMessage = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    MaintenanceMessage = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    PreviousMaintenanceMode = table.Column<bool>(type: "boolean", nullable: false),
                    PreviousMaintenanceMessage = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    RequestedByUserId = table.Column<string>(type: "character varying(450)", maxLength: 450, nullable: false),
                    RequestedByEmail = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    StartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CompletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ErrorMessage = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    Logs = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PlatformUpdateJobs", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_PlatformUpdateJobs_CreatedAt",
                table: "PlatformUpdateJobs",
                column: "CreatedAt");

            migrationBuilder.CreateIndex(
                name: "IX_PlatformUpdateJobs_Status_ScheduledForUtc",
                table: "PlatformUpdateJobs",
                columns: new[] { "Status", "ScheduledForUtc" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "PlatformUpdateJobs");
        }
    }
}
