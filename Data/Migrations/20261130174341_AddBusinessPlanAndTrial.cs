using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace GastroApp.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddBusinessPlanAndTrial : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "CurrentPeriodEndsAtUtc",
                table: "Businesses",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "PlanTier",
                table: "Businesses",
                type: "integer",
                nullable: false,
                defaultValue: 1);

            migrationBuilder.AddColumn<int>(
                name: "SubscriptionStatus",
                table: "Businesses",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTime>(
                name: "TrialEndsAtUtc",
                table: "Businesses",
                type: "timestamp with time zone",
                nullable: true);

            // Preserve full active access for any tenant created before commercial plan gating existed.
            migrationBuilder.Sql(
                "UPDATE \"Businesses\" SET \"PlanTier\" = 3, \"SubscriptionStatus\" = 1 WHERE \"TrialEndsAtUtc\" IS NULL;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "CurrentPeriodEndsAtUtc",
                table: "Businesses");

            migrationBuilder.DropColumn(
                name: "PlanTier",
                table: "Businesses");

            migrationBuilder.DropColumn(
                name: "SubscriptionStatus",
                table: "Businesses");

            migrationBuilder.DropColumn(
                name: "TrialEndsAtUtc",
                table: "Businesses");
        }
    }
}
