using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TransactionPro.Infrastructure.Migrations
{
    public partial class SharedBulkActionJobs : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder) =>
            Rename(migrationBuilder, "BulkDeleteJobs", "BulkActionJobs");

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DO $$
                BEGIN
                    IF EXISTS (SELECT 1 FROM "BulkActionJobs" WHERE "Entity" NOT IN (0, 1)) THEN
                        RAISE EXCEPTION 'Deactivation jobs exist. The previous API cannot safely process them.';
                    END IF;
                END $$;
                """);
            Rename(migrationBuilder, "BulkActionJobs", "BulkDeleteJobs");
        }

        private static void Rename(MigrationBuilder migrationBuilder, string oldName, string newName)
        {
            migrationBuilder.RenameTable(name: oldName, newName: newName);
            migrationBuilder.RenameIndex(name: $"IX_{oldName}_OrganizationId", table: newName, newName: $"IX_{newName}_OrganizationId");
            migrationBuilder.RenameIndex(name: $"IX_{oldName}_Status_ExpiresAt", table: newName, newName: $"IX_{newName}_Status_ExpiresAt");
            migrationBuilder.Sql($"""
                ALTER TABLE "{newName}" RENAME CONSTRAINT "PK_{oldName}" TO "PK_{newName}";
                ALTER TABLE "{newName}" RENAME CONSTRAINT "FK_{oldName}_Organizations_OrganizationId" TO "FK_{newName}_Organizations_OrganizationId";
                """);
        }
    }
}
