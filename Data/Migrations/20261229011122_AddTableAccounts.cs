using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace GastroApp.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddTableAccounts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "OrderLineId",
                table: "StockMovements",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "AccountId",
                table: "Sales",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "OrderLineId",
                table: "SaleItems",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "AccountId",
                table: "Orders",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "StockSettledAtUtc",
                table: "Orders",
                type: "timestamp with time zone",
                nullable: true);

            // Orders from before did not touch the stock: they must not discount it now.
            migrationBuilder.Sql("UPDATE \"Orders\" SET \"StockSettledAtUtc\" = \"ReceivedAtUtc\"");

            migrationBuilder.CreateTable(
                name: "TableAccounts",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    BusinessId = table.Column<int>(type: "integer", nullable: false),
                    BranchId = table.Column<int>(type: "integer", nullable: false),
                    Name = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    NameKey = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    Guests = table.Column<int>(type: "integer", nullable: true),
                    WaiterUserId = table.Column<int>(type: "integer", nullable: false),
                    WaiterUsername = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    OpenedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ClosedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TableAccounts", x => x.Id);
                    table.ForeignKey(
                        name: "FK_TableAccounts_Branches_BranchId",
                        column: x => x.BranchId,
                        principalTable: "Branches",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_TableAccounts_Businesses_BusinessId",
                        column: x => x.BusinessId,
                        principalTable: "Businesses",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Orders_AccountId",
                table: "Orders",
                column: "AccountId");

            migrationBuilder.CreateIndex(
                name: "IX_Orders_PendingStock",
                table: "Orders",
                column: "BranchId",
                filter: "\"StockSettledAtUtc\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_TableAccounts_BranchId_NameKey",
                table: "TableAccounts",
                columns: new[] { "BranchId", "NameKey" },
                unique: true,
                filter: "\"ClosedAtUtc\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_TableAccounts_BusinessId_BranchId_ClosedAtUtc",
                table: "TableAccounts",
                columns: new[] { "BusinessId", "BranchId", "ClosedAtUtc" });

            migrationBuilder.AddForeignKey(
                name: "FK_Orders_TableAccounts_AccountId",
                table: "Orders",
                column: "AccountId",
                principalTable: "TableAccounts",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Orders_TableAccounts_AccountId",
                table: "Orders");

            migrationBuilder.DropTable(
                name: "TableAccounts");

            migrationBuilder.DropIndex(
                name: "IX_Orders_AccountId",
                table: "Orders");

            migrationBuilder.DropIndex(
                name: "IX_Orders_PendingStock",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "OrderLineId",
                table: "StockMovements");

            migrationBuilder.DropColumn(
                name: "AccountId",
                table: "Sales");

            migrationBuilder.DropColumn(
                name: "OrderLineId",
                table: "SaleItems");

            migrationBuilder.DropColumn(
                name: "AccountId",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "StockSettledAtUtc",
                table: "Orders");
        }
    }
}
