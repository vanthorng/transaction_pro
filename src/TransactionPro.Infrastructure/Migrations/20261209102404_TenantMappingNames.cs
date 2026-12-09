using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TransactionPro.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class TenantMappingNames : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_MappingPresets_OrganizationId",
                table: "MappingPresets");

            migrationBuilder.DropIndex(
                name: "IX_MappingPresets_RealmId_Region_Name",
                table: "MappingPresets");

            migrationBuilder.CreateIndex(
                name: "IX_MappingPresets_OrganizationId_RealmId_Region_Name",
                table: "MappingPresets",
                columns: new[] { "OrganizationId", "RealmId", "Region", "Name" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_MappingPresets_OrganizationId_RealmId_Region_Name",
                table: "MappingPresets");

            migrationBuilder.CreateIndex(
                name: "IX_MappingPresets_OrganizationId",
                table: "MappingPresets",
                column: "OrganizationId");

            migrationBuilder.CreateIndex(
                name: "IX_MappingPresets_RealmId_Region_Name",
                table: "MappingPresets",
                columns: new[] { "RealmId", "Region", "Name" },
                unique: true);
        }
    }
}
