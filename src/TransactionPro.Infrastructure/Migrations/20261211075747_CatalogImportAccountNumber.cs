using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TransactionPro.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class CatalogImportAccountNumber : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "SecondaryKey",
                table: "InvoiceAttempts",
                type: "text",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_InvoiceAttempts_RealmId_ReferenceScope_SecondaryKey",
                table: "InvoiceAttempts",
                columns: new[] { "RealmId", "ReferenceScope", "SecondaryKey" },
                unique: true,
                filter: "\"SecondaryKey\" IS NOT NULL AND \"State\" <> 'Failed'");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DO $$
                BEGIN
                    IF EXISTS (SELECT 1 FROM "ImportJobs" WHERE "Entity" IN ('Item', 'Account')) THEN
                        RAISE EXCEPTION 'Item or Account import jobs exist. Downgrading would make their payloads unreadable.';
                    END IF;
                END $$;
                """);
            migrationBuilder.DropIndex(
                name: "IX_InvoiceAttempts_RealmId_ReferenceScope_SecondaryKey",
                table: "InvoiceAttempts");

            migrationBuilder.DropColumn(
                name: "SecondaryKey",
                table: "InvoiceAttempts");
        }
    }
}
