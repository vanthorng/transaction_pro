using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TransactionPro.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class PaymentCreditMemoReservations : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "PaymentCreditMemoReservations",
                columns: table => new
                {
                    RealmId = table.Column<string>(type: "text", nullable: false),
                    CreditMemoId = table.Column<string>(type: "text", nullable: false),
                    AttemptId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PaymentCreditMemoReservations", x => new { x.RealmId, x.CreditMemoId });
                    table.ForeignKey(
                        name: "FK_PaymentCreditMemoReservations_InvoiceAttempts_AttemptId",
                        column: x => x.AttemptId,
                        principalTable: "InvoiceAttempts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_PaymentCreditMemoReservations_AttemptId",
                table: "PaymentCreditMemoReservations",
                column: "AttemptId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DO $$
                BEGIN
                    IF EXISTS (SELECT 1 FROM "PaymentCreditMemoReservations") THEN
                        RAISE EXCEPTION 'Cannot downgrade with outstanding Payment Credit Memo reservations.';
                    END IF;
                END;
                $$;

                UPDATE "ImportJobs"
                SET "Status" = 'Expired', "PreviewVersion" = "PreviewVersion" + 1
                WHERE "Entity" = 'Payment' AND "Status" = 'Preview'
                  AND jsonb_path_exists("PayloadJson"::jsonb, '$[*].Allocations[*].CreditMemo');
                """);

            migrationBuilder.DropTable(
                name: "PaymentCreditMemoReservations");
        }
    }
}
