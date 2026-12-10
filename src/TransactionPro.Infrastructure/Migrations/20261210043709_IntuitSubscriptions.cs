using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TransactionPro.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class IntuitSubscriptions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "IntuitHandoffs",
                columns: table => new
                {
                    CodeHash = table.Column<string>(type: "text", nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ConsumedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_IntuitHandoffs", x => x.CodeHash);
                    table.ForeignKey(
                        name: "FK_IntuitHandoffs_AspNetUsers_UserId",
                        column: x => x.UserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "IntuitSignInStates",
                columns: table => new
                {
                    StateHash = table.Column<string>(type: "text", nullable: false),
                    NonceHash = table.Column<string>(type: "text", nullable: false),
                    LinkingUserId = table.Column<Guid>(type: "uuid", nullable: true),
                    ExpiresAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ConsumedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_IntuitSignInStates", x => x.StateHash);
                    table.ForeignKey(
                        name: "FK_IntuitSignInStates_AspNetUsers_LinkingUserId",
                        column: x => x.LinkingUserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id");
                });

            migrationBuilder.CreateTable(
                name: "OrganizationSubscriptions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    OrganizationId = table.Column<Guid>(type: "uuid", nullable: false),
                    PlanKey = table.Column<string>(type: "text", nullable: false),
                    Interval = table.Column<string>(type: "text", nullable: false),
                    Status = table.Column<string>(type: "text", nullable: false),
                    StartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    EndsAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CreatedByUserId = table.Column<Guid>(type: "uuid", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OrganizationSubscriptions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_OrganizationSubscriptions_Organizations_OrganizationId",
                        column: x => x.OrganizationId,
                        principalTable: "Organizations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "TrialClaims",
                columns: table => new
                {
                    ProviderSubject = table.Column<string>(type: "text", nullable: false),
                    OrganizationId = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TrialClaims", x => x.ProviderSubject);
                    table.ForeignKey(
                        name: "FK_TrialClaims_AspNetUsers_UserId",
                        column: x => x.UserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_TrialClaims_Organizations_OrganizationId",
                        column: x => x.OrganizationId,
                        principalTable: "Organizations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_IntuitHandoffs_UserId",
                table: "IntuitHandoffs",
                column: "UserId");

            migrationBuilder.CreateIndex(
                name: "IX_IntuitSignInStates_LinkingUserId",
                table: "IntuitSignInStates",
                column: "LinkingUserId");

            migrationBuilder.CreateIndex(
                name: "IX_OrganizationSubscriptions_OrganizationId_PlanKey",
                table: "OrganizationSubscriptions",
                columns: new[] { "OrganizationId", "PlanKey" },
                unique: true,
                filter: "\"PlanKey\" = 'trial'");

            migrationBuilder.CreateIndex(
                name: "IX_OrganizationSubscriptions_OrganizationId_Status",
                table: "OrganizationSubscriptions",
                columns: new[] { "OrganizationId", "Status" },
                unique: true,
                filter: "\"Status\" = 'PendingBilling'");

            migrationBuilder.CreateIndex(
                name: "IX_TrialClaims_OrganizationId",
                table: "TrialClaims",
                column: "OrganizationId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_TrialClaims_UserId",
                table: "TrialClaims",
                column: "UserId");

            migrationBuilder.Sql("""
                INSERT INTO "OrganizationSubscriptions"
                    ("Id", "OrganizationId", "PlanKey", "Interval", "Status", "StartedAt", "EndsAt", "CreatedByUserId", "CreatedAt", "UpdatedAt")
                SELECT gen_random_uuid(), "Id", 'trial', 'Trial',
                    CASE WHEN "TrialEndsAt" > now() THEN 'TrialActive' ELSE 'TrialExpired' END,
                    "TrialStartedAt", "TrialEndsAt", NULL, now(), now()
                FROM "Organizations"
                WHERE "TrialStartedAt" IS NOT NULL AND "TrialEndsAt" IS NOT NULL
                ON CONFLICT DO NOTHING;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "IntuitHandoffs");

            migrationBuilder.DropTable(
                name: "IntuitSignInStates");

            migrationBuilder.DropTable(
                name: "OrganizationSubscriptions");

            migrationBuilder.DropTable(
                name: "TrialClaims");
        }
    }
}
