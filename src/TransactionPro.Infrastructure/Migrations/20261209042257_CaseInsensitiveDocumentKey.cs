using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TransactionPro.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class CaseInsensitiveDocumentKey : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_InvoiceAttempts_RealmId_RefNumber",
                table: "InvoiceAttempts");

            migrationBuilder.AddColumn<string>(
                name: "RefNumberKey",
                table: "InvoiceAttempts",
                type: "text",
                nullable: false,
                computedColumnSql: "upper(\"RefNumber\")",
                stored: true);

            migrationBuilder.CreateIndex(
                name: "IX_InvoiceAttempts_RealmId_RefNumberKey",
                table: "InvoiceAttempts",
                columns: new[] { "RealmId", "RefNumberKey" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_InvoiceAttempts_RealmId_RefNumberKey",
                table: "InvoiceAttempts");

            migrationBuilder.DropColumn(
                name: "RefNumberKey",
                table: "InvoiceAttempts");

            migrationBuilder.CreateIndex(
                name: "IX_InvoiceAttempts_RealmId_RefNumber",
                table: "InvoiceAttempts",
                columns: new[] { "RealmId", "RefNumber" },
                unique: true);
        }
    }
}
