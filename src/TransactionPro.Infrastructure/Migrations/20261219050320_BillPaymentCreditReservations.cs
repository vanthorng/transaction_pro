using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TransactionPro.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class BillPaymentCreditReservations : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "BillPaymentCreditReservations",
                columns: table => new
                {
                    RealmId = table.Column<string>(type: "text", nullable: false),
                    VendorCreditId = table.Column<string>(type: "text", nullable: false),
                    AttemptId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BillPaymentCreditReservations", x => new { x.RealmId, x.VendorCreditId });
                    table.ForeignKey(
                        name: "FK_BillPaymentCreditReservations_InvoiceAttempts_AttemptId",
                        column: x => x.AttemptId,
                        principalTable: "InvoiceAttempts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_BillPaymentCreditReservations_AttemptId",
                table: "BillPaymentCreditReservations",
                column: "AttemptId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "BillPaymentCreditReservations");
        }
    }
}
