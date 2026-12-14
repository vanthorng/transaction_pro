using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TransactionPro.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class ScheduledImports : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_MappingPresets_OrganizationId_RealmId_Region_Name",
                table: "MappingPresets");

            migrationBuilder.AddColumn<string>(
                name: "Entity",
                table: "MappingPresets",
                type: "text",
                nullable: false,
                defaultValue: "Invoice");

            migrationBuilder.CreateTable(
                name: "ImportSchedules",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    OrganizationId = table.Column<Guid>(type: "uuid", nullable: false),
                    CreatedByUserId = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "text", nullable: false),
                    RealmId = table.Column<string>(type: "text", nullable: false),
                    Entity = table.Column<string>(type: "text", nullable: false),
                    Region = table.Column<string>(type: "text", nullable: false),
                    PresetId = table.Column<Guid>(type: "uuid", nullable: false),
                    MappingJson = table.Column<string>(type: "text", nullable: false),
                    Frequency = table.Column<string>(type: "text", nullable: false),
                    TimeZoneId = table.Column<string>(type: "text", nullable: false),
                    DayOfMonth = table.Column<int>(type: "integer", nullable: false),
                    NextRunAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Active = table.Column<bool>(type: "boolean", nullable: false),
                    SourceName = table.Column<string>(type: "text", nullable: true),
                    SourceSheet = table.Column<string>(type: "text", nullable: true),
                    SourceBytes = table.Column<byte[]>(type: "bytea", nullable: true),
                    SourceUploadedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ImportSchedules", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ImportSchedules_Organizations_OrganizationId",
                        column: x => x.OrganizationId,
                        principalTable: "Organizations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "ImportScheduleRuns",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ScheduleId = table.Column<Guid>(type: "uuid", nullable: false),
                    ScheduledAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    StartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CompletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    Status = table.Column<string>(type: "text", nullable: false),
                    Error = table.Column<string>(type: "text", nullable: true),
                    SourceName = table.Column<string>(type: "text", nullable: true),
                    SourceSheet = table.Column<string>(type: "text", nullable: true),
                    SourceBytes = table.Column<byte[]>(type: "bytea", nullable: true),
                    ValidationJson = table.Column<string>(type: "text", nullable: true),
                    ImportJobId = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ImportScheduleRuns", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ImportScheduleRuns_ImportJobs_ImportJobId",
                        column: x => x.ImportJobId,
                        principalTable: "ImportJobs",
                        principalColumn: "Id");
                    table.ForeignKey(
                        name: "FK_ImportScheduleRuns_ImportSchedules_ScheduleId",
                        column: x => x.ScheduleId,
                        principalTable: "ImportSchedules",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_MappingPresets_OrganizationId_RealmId_Region_Name_Entity",
                table: "MappingPresets",
                columns: new[] { "OrganizationId", "RealmId", "Region", "Name", "Entity" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ImportScheduleRuns_ImportJobId",
                table: "ImportScheduleRuns",
                column: "ImportJobId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ImportScheduleRuns_ScheduleId_ScheduledAt",
                table: "ImportScheduleRuns",
                columns: new[] { "ScheduleId", "ScheduledAt" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ImportScheduleRuns_Status_ScheduledAt",
                table: "ImportScheduleRuns",
                columns: new[] { "Status", "ScheduledAt" });

            migrationBuilder.CreateIndex(
                name: "IX_ImportSchedules_Active_NextRunAt",
                table: "ImportSchedules",
                columns: new[] { "Active", "NextRunAt" });

            migrationBuilder.CreateIndex(
                name: "IX_ImportSchedules_OrganizationId",
                table: "ImportSchedules",
                column: "OrganizationId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DO $$
                BEGIN
                    IF EXISTS (SELECT 1 FROM "ImportSchedules") OR EXISTS (SELECT 1 FROM "MappingPresets" WHERE "Entity" <> 'Invoice') THEN
                        RAISE EXCEPTION 'Import schedules or Bill mappings exist. Downgrading would lose scheduled import data.';
                    END IF;
                END $$;
                """);
            migrationBuilder.DropTable(
                name: "ImportScheduleRuns");

            migrationBuilder.DropTable(
                name: "ImportSchedules");

            migrationBuilder.DropIndex(
                name: "IX_MappingPresets_OrganizationId_RealmId_Region_Name_Entity",
                table: "MappingPresets");

            migrationBuilder.DropColumn(
                name: "Entity",
                table: "MappingPresets");

            migrationBuilder.CreateIndex(
                name: "IX_MappingPresets_OrganizationId_RealmId_Region_Name",
                table: "MappingPresets",
                columns: new[] { "OrganizationId", "RealmId", "Region", "Name" },
                unique: true);
        }
    }
}
