using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TransactionPro.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class ExportScheduleDateRanges : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateOnly>(
                name: "From",
                table: "ExportSchedules",
                type: "date",
                nullable: true);

            migrationBuilder.AddColumn<DateOnly>(
                name: "To",
                table: "ExportSchedules",
                type: "date",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DO $$
                BEGIN
                    IF EXISTS (SELECT 1 FROM "ExportSchedules" WHERE "From" IS NOT NULL OR "To" IS NOT NULL) THEN
                        RAISE EXCEPTION 'Fixed-date export schedules exist. Removing the range would widen their exports.';
                    END IF;
                END $$;
                """);

            migrationBuilder.DropColumn(
                name: "From",
                table: "ExportSchedules");

            migrationBuilder.DropColumn(
                name: "To",
                table: "ExportSchedules");
        }
    }
}
