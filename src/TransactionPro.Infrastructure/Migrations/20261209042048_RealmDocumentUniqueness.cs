using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TransactionPro.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class RealmDocumentUniqueness : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "RealmId",
                table: "InvoiceAttempts",
                type: "text",
                nullable: false,
                defaultValue: "");

            migrationBuilder.CreateIndex(
                name: "IX_InvoiceAttempts_RealmId_RefNumber",
                table: "InvoiceAttempts",
                columns: new[] { "RealmId", "RefNumber" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_InvoiceAttempts_RealmId_RefNumber",
                table: "InvoiceAttempts");

            migrationBuilder.DropColumn(
                name: "RealmId",
                table: "InvoiceAttempts");
        }
    }
}
