using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TransactionPro.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class LinkedDepositSourceReservations : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "DepositSourceReservations",
                columns: table => new
                {
                    RealmId = table.Column<string>(type: "text", nullable: false),
                    SourceType = table.Column<string>(type: "text", nullable: false),
                    SourceId = table.Column<string>(type: "text", nullable: false),
                    AttemptId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DepositSourceReservations", x => new { x.RealmId, x.SourceType, x.SourceId });
                    table.ForeignKey(
                        name: "FK_DepositSourceReservations_InvoiceAttempts_AttemptId",
                        column: x => x.AttemptId,
                        principalTable: "InvoiceAttempts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_DepositSourceReservations_AttemptId",
                table: "DepositSourceReservations",
                column: "AttemptId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "DepositSourceReservations");
        }
    }
}
