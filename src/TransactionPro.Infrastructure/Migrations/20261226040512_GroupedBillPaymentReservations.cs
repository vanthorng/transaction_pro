using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TransactionPro.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class GroupedBillPaymentReservations : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "BillPaymentBillReservations",
                columns: table => new
                {
                    RealmId = table.Column<string>(type: "text", nullable: false),
                    BillId = table.Column<string>(type: "text", nullable: false),
                    AttemptId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BillPaymentBillReservations", x => new { x.RealmId, x.BillId });
                    table.ForeignKey(
                        name: "FK_BillPaymentBillReservations_InvoiceAttempts_AttemptId",
                        column: x => x.AttemptId,
                        principalTable: "InvoiceAttempts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_BillPaymentBillReservations_AttemptId",
                table: "BillPaymentBillReservations",
                column: "AttemptId");

            migrationBuilder.Sql("""
                INSERT INTO "BillPaymentBillReservations" ("RealmId", "BillId", "AttemptId")
                SELECT "RealmId", "SecondaryKey", "Id"
                FROM "InvoiceAttempts"
                WHERE "ReferenceScope" = 'BillPayment'
                  AND "SecondaryKey" IS NOT NULL AND "State" <> 'Failed';
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DO $$
                BEGIN
                    IF EXISTS (
                        SELECT 1 FROM "BillPaymentBillReservations" AS reservation
                        JOIN "InvoiceAttempts" AS attempt ON attempt."Id" = reservation."AttemptId"
                        WHERE attempt."SecondaryKey" IS NULL
                    ) THEN
                        RAISE EXCEPTION 'Cannot downgrade with outstanding grouped Bill Payments.';
                    END IF;
                END;
                $$;
                """);

            migrationBuilder.DropTable(
                name: "BillPaymentBillReservations");
        }
    }
}
