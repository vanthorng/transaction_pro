using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TransactionPro.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class BillImports : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_InvoiceAttempts_RealmId_RefNumberKey",
                table: "InvoiceAttempts");

            migrationBuilder.AddColumn<string>(
                name: "ReferenceScope",
                table: "InvoiceAttempts",
                type: "text",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "Entity",
                table: "ImportJobs",
                type: "text",
                nullable: false,
                defaultValue: "Invoice");

            migrationBuilder.CreateIndex(
                name: "IX_InvoiceAttempts_RealmId_ReferenceScope_RefNumberKey",
                table: "InvoiceAttempts",
                columns: new[] { "RealmId", "ReferenceScope", "RefNumberKey" },
                unique: true,
                filter: "\"State\" <> 'Failed'");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DO $$
                BEGIN
                    IF EXISTS (SELECT 1 FROM "ImportJobs" WHERE "Entity" <> 'Invoice') THEN
                        RAISE EXCEPTION 'Non-invoice import jobs exist. Downgrading would make their payloads unreadable.';
                    END IF;
                END $$;
                """);
            migrationBuilder.DropIndex(
                name: "IX_InvoiceAttempts_RealmId_ReferenceScope_RefNumberKey",
                table: "InvoiceAttempts");

            migrationBuilder.DropColumn(
                name: "ReferenceScope",
                table: "InvoiceAttempts");

            migrationBuilder.DropColumn(
                name: "Entity",
                table: "ImportJobs");

            migrationBuilder.CreateIndex(
                name: "IX_InvoiceAttempts_RealmId_RefNumberKey",
                table: "InvoiceAttempts",
                columns: new[] { "RealmId", "RefNumberKey" },
                unique: true,
                filter: "\"State\" <> 'Failed'");
        }
    }
}
