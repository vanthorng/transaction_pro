using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TransactionPro.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class IntuitSignInRetention : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_TrialClaims_OrganizationId",
                table: "TrialClaims");

            migrationBuilder.CreateIndex(
                name: "IX_TrialClaims_OrganizationId",
                table: "TrialClaims",
                column: "OrganizationId");

            migrationBuilder.CreateIndex(
                name: "IX_IntuitSignInStates_ExpiresAt",
                table: "IntuitSignInStates",
                column: "ExpiresAt");

            migrationBuilder.CreateIndex(
                name: "IX_IntuitHandoffs_ExpiresAt",
                table: "IntuitHandoffs",
                column: "ExpiresAt");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_TrialClaims_OrganizationId",
                table: "TrialClaims");

            migrationBuilder.DropIndex(
                name: "IX_IntuitSignInStates_ExpiresAt",
                table: "IntuitSignInStates");

            migrationBuilder.DropIndex(
                name: "IX_IntuitHandoffs_ExpiresAt",
                table: "IntuitHandoffs");

            migrationBuilder.CreateIndex(
                name: "IX_TrialClaims_OrganizationId",
                table: "TrialClaims",
                column: "OrganizationId",
                unique: true);
        }
    }
}
