using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace GastroApp.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddOrderPreparation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Orders_BranchId",
                table: "Orders");

            migrationBuilder.AddColumn<string>(
                name: "PreparationArea",
                table: "ProductCategories",
                type: "character varying(40)",
                maxLength: 40,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "SkipsPreparation",
                table: "ProductCategories",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateOnly>(
                name: "BusinessDay",
                table: "Orders",
                type: "date",
                nullable: false,
                defaultValue: new DateOnly(1, 1, 1));

            migrationBuilder.AddColumn<DateTime>(
                name: "CancelledAtUtc",
                table: "Orders",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "CancelledByUserId",
                table: "Orders",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "Channel",
                table: "Orders",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTime>(
                name: "DeliveredAtUtc",
                table: "Orders",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "Number",
                table: "Orders",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "PreparationArea",
                table: "OrderLines",
                type: "character varying(40)",
                maxLength: 40,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "ReadyAtUtc",
                table: "OrderLines",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "Status",
                table: "OrderLines",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            // Orders received before the kitchen screen existed: numbered per day and closed, because nobody followed them.
            // The tests also run the migrations on SQLite, always on an empty table.
            if (ActiveProvider == "Npgsql.EntityFrameworkCore.PostgreSQL")
            {
                migrationBuilder.Sql("""
                UPDATE "Orders" AS o
                SET "Number" = n.number, "BusinessDay" = n.day, "Channel" = 1, "DeliveredAtUtc" = o."ReceivedAtUtc"
                FROM (
                    SELECT "Id", ("ReceivedAtUtc" AT TIME ZONE 'America/Argentina/Buenos_Aires')::date AS day,
                        ROW_NUMBER() OVER (PARTITION BY "BranchId", ("ReceivedAtUtc" AT TIME ZONE 'America/Argentina/Buenos_Aires')::date ORDER BY "Id") AS number
                    FROM "Orders") AS n
                WHERE n."Id" = o."Id";
                """);
            }

            migrationBuilder.CreateIndex(
                name: "IX_Orders_BranchId_BusinessDay_Number",
                table: "Orders",
                columns: new[] { "BranchId", "BusinessDay", "Number" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Orders_BranchId_BusinessDay_Number",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "PreparationArea",
                table: "ProductCategories");

            migrationBuilder.DropColumn(
                name: "SkipsPreparation",
                table: "ProductCategories");

            migrationBuilder.DropColumn(
                name: "BusinessDay",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "CancelledAtUtc",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "CancelledByUserId",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "Channel",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "DeliveredAtUtc",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "Number",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "PreparationArea",
                table: "OrderLines");

            migrationBuilder.DropColumn(
                name: "ReadyAtUtc",
                table: "OrderLines");

            migrationBuilder.DropColumn(
                name: "Status",
                table: "OrderLines");

            migrationBuilder.CreateIndex(
                name: "IX_Orders_BranchId",
                table: "Orders",
                column: "BranchId");
        }
    }
}
