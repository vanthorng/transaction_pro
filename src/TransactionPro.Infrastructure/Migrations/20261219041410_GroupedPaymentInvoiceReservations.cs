using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TransactionPro.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class GroupedPaymentInvoiceReservations : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "PaymentInvoiceReservations",
                columns: table => new
                {
                    RealmId = table.Column<string>(type: "text", nullable: false),
                    InvoiceId = table.Column<string>(type: "text", nullable: false),
                    AttemptId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PaymentInvoiceReservations", x => new { x.RealmId, x.InvoiceId });
                    table.ForeignKey(
                        name: "FK_PaymentInvoiceReservations_InvoiceAttempts_AttemptId",
                        column: x => x.AttemptId,
                        principalTable: "InvoiceAttempts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_PaymentInvoiceReservations_AttemptId",
                table: "PaymentInvoiceReservations",
                column: "AttemptId");

            // Existing queued and working single-invoice payments used SecondaryKey for this lock.
            migrationBuilder.Sql("""
                INSERT INTO "PaymentInvoiceReservations" ("RealmId", "InvoiceId", "AttemptId")
                SELECT "RealmId", "SecondaryKey", "Id"
                FROM "InvoiceAttempts"
                WHERE "ReferenceScope" = 'Payment' AND "SecondaryKey" IS NOT NULL
                    AND "State" IN ('PendingPaymentImport', 'WorkingPaymentImport')
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "PaymentInvoiceReservations");
        }
    }
}
