using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TransactionPro.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class BulkReactivation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "IsReactivation",
                table: "BulkActionJobs",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateIndex(
                name: "IX_BulkActionJobs_ReactivationHistory",
                table: "BulkActionJobs",
                columns: new[] { "OrganizationId", "RealmId", "ConfirmedAt" },
                filter: "\"IsReactivation\" AND \"ConfirmedAt\" IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DO $$
                BEGIN
                    IF EXISTS (SELECT 1 FROM "BulkActionJobs" WHERE "IsReactivation") THEN
                        RAISE EXCEPTION 'Reactivation jobs exist. The previous API cannot safely interpret them.';
                    END IF;
                END $$;
                """);
            migrationBuilder.DropIndex(
                name: "IX_BulkActionJobs_ReactivationHistory",
                table: "BulkActionJobs");

            migrationBuilder.DropColumn(
                name: "IsReactivation",
                table: "BulkActionJobs");
        }
    }
}
