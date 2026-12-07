using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AccessDesk.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddScimProvisioningAndCampaignScope : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "TrustBoundary",
                table: "AspNetUsers",
                type: "nvarchar(20)",
                maxLength: 20,
                nullable: false,
                // Everyone who already exists is staff until an operator says otherwise.
                defaultValue: "Internal");

            migrationBuilder.AddColumn<string>(
                name: "TrustBoundary",
                table: "Applications",
                type: "nvarchar(20)",
                maxLength: 20,
                nullable: false,
                defaultValue: "Internal");

            migrationBuilder.AddColumn<string>(
                name: "ClosureReason",
                table: "AccessReviews",
                type: "nvarchar(40)",
                maxLength: 40,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "LastReopenedAt",
                table: "AccessReviews",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ReopenCount",
                table: "AccessReviews",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<bool>(
                name: "RevokeOnNonResponse",
                table: "AccessReviews",
                type: "bit",
                nullable: false,
                // Amended from the scaffolded false: closing a campaign without a response has
                // always meant the access goes, and a campaign that already exists must not
                // start closing as consent.
                defaultValue: true);

            migrationBuilder.AddColumn<string>(
                name: "Scope",
                table: "AccessReviews",
                type: "nvarchar(30)",
                maxLength: 30,
                nullable: false,
                // Campaigns that already exist were "everything approved at the time".
                defaultValue: "AllActiveGrants");

            migrationBuilder.AddColumn<int>(
                name: "ScopeApplicationId",
                table: "AccessReviews",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ScopeManagerId",
                table: "AccessReviews",
                type: "int",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "ProvisioningTargets",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    Name = table.Column<string>(type: "nvarchar(120)", maxLength: 120, nullable: false),
                    ApplicationId = table.Column<int>(type: "int", nullable: false),
                    BaseUrl = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: false),
                    CredentialReference = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    GroupDisplayName = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    IsEnabled = table.Column<bool>(type: "bit", nullable: false),
                    LastReconciledAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    LastDriftCount = table.Column<int>(type: "int", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "datetime2", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ProvisioningTargets", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ProvisioningTargets_Applications_ApplicationId",
                        column: x => x.ApplicationId,
                        principalTable: "Applications",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ProvisionedIdentities",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    UserId = table.Column<int>(type: "int", nullable: false),
                    ProvisioningTargetId = table.Column<int>(type: "int", nullable: false),
                    ExternalId = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    UserName = table.Column<string>(type: "nvarchar(320)", maxLength: 320, nullable: false),
                    ObservedActive = table.Column<bool>(type: "bit", nullable: false),
                    ObservedGroups = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: false),
                    ObservedAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    LastOperationKey = table.Column<string>(type: "nvarchar(300)", maxLength: 300, nullable: true),
                    LastOperation = table.Column<string>(type: "nvarchar(30)", maxLength: 30, nullable: true),
                    LastAppliedAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    LastError = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "datetime2", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ProvisionedIdentities", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ProvisionedIdentities_AspNetUsers_UserId",
                        column: x => x.UserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_ProvisionedIdentities_ProvisioningTargets_ProvisioningTargetId",
                        column: x => x.ProvisioningTargetId,
                        principalTable: "ProvisioningTargets",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ProvisionedIdentities_ProvisioningTargetId",
                table: "ProvisionedIdentities",
                column: "ProvisioningTargetId");

            migrationBuilder.CreateIndex(
                name: "IX_ProvisionedIdentities_UserId_ProvisioningTargetId",
                table: "ProvisionedIdentities",
                columns: new[] { "UserId", "ProvisioningTargetId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ProvisioningTargets_ApplicationId",
                table: "ProvisioningTargets",
                column: "ApplicationId",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ProvisionedIdentities");

            migrationBuilder.DropTable(
                name: "ProvisioningTargets");

            migrationBuilder.DropColumn(
                name: "TrustBoundary",
                table: "AspNetUsers");

            migrationBuilder.DropColumn(
                name: "TrustBoundary",
                table: "Applications");

            migrationBuilder.DropColumn(
                name: "ClosureReason",
                table: "AccessReviews");

            migrationBuilder.DropColumn(
                name: "LastReopenedAt",
                table: "AccessReviews");

            migrationBuilder.DropColumn(
                name: "ReopenCount",
                table: "AccessReviews");

            migrationBuilder.DropColumn(
                name: "RevokeOnNonResponse",
                table: "AccessReviews");

            migrationBuilder.DropColumn(
                name: "Scope",
                table: "AccessReviews");

            migrationBuilder.DropColumn(
                name: "ScopeApplicationId",
                table: "AccessReviews");

            migrationBuilder.DropColumn(
                name: "ScopeManagerId",
                table: "AccessReviews");
        }
    }
}
