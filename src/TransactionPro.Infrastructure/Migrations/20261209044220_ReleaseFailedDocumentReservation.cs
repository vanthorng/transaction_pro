using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TransactionPro.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class ReleaseFailedDocumentReservation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_InvoiceAttempts_RealmId_RefNumberKey",
                table: "InvoiceAttempts");

            migrationBuilder.CreateIndex(
                name: "IX_InvoiceAttempts_RealmId_RefNumberKey",
                table: "InvoiceAttempts",
                columns: new[] { "RealmId", "RefNumberKey" },
                unique: true,
                filter: "\"State\" <> 'Failed'");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_InvoiceAttempts_RealmId_RefNumberKey",
                table: "InvoiceAttempts");

            migrationBuilder.CreateIndex(
                name: "IX_InvoiceAttempts_RealmId_RefNumberKey",
                table: "InvoiceAttempts",
                columns: new[] { "RealmId", "RefNumberKey" },
                unique: true);
        }
    }
}
