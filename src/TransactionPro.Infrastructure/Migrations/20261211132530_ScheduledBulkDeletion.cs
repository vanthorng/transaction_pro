using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TransactionPro.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class ScheduledBulkDeletion : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ScheduledAt",
                table: "BulkActionJobs",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_BulkActionJobs_OrganizationId_RealmId_ConfirmedAt",
                table: "BulkActionJobs",
                columns: new[] { "OrganizationId", "RealmId", "ConfirmedAt" },
                filter: "\"ScheduledAt\" IS NOT NULL AND \"ConfirmedAt\" IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DO $$
                BEGIN
                    IF EXISTS (SELECT 1 FROM "BulkActionJobs" WHERE "ScheduledAt" IS NOT NULL) THEN
                        RAISE EXCEPTION 'Scheduled delete jobs exist. Downgrading would lose their execution time and history.';
                    END IF;
                END $$;
                """);
            migrationBuilder.DropIndex(
                name: "IX_BulkActionJobs_OrganizationId_RealmId_ConfirmedAt",
                table: "BulkActionJobs");

            migrationBuilder.DropColumn(
                name: "ScheduledAt",
                table: "BulkActionJobs");

        }
    }
}
