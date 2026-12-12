using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TransactionPro.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class BulkTransactionUpdates : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "IsUpdate",
                table: "BulkActionJobs",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateIndex(
                name: "IX_BulkActionJobs_UpdateHistory",
                table: "BulkActionJobs",
                columns: new[] { "OrganizationId", "RealmId", "ConfirmedAt" },
                filter: "\"IsUpdate\" AND \"ConfirmedAt\" IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DO $$
                BEGIN
                    IF EXISTS (SELECT 1 FROM "BulkActionJobs" WHERE "IsUpdate") THEN
                        RAISE EXCEPTION 'Update jobs exist. The previous API cannot safely interpret them.';
                    END IF;
                END $$;
                """);
            migrationBuilder.DropIndex(
                name: "IX_BulkActionJobs_UpdateHistory",
                table: "BulkActionJobs");

            migrationBuilder.DropColumn(
                name: "IsUpdate",
                table: "BulkActionJobs");
        }
    }
}
