using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace GastroApp.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddTakeaway : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Address",
                table: "TableAccounts",
                type: "character varying(160)",
                maxLength: 160,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AddressNotes",
                table: "TableAccounts",
                type: "character varying(160)",
                maxLength: 160,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "Channel",
                table: "TableAccounts",
                type: "integer",
                nullable: false,
                defaultValue: 1);

            migrationBuilder.AddColumn<string>(
                name: "Courier",
                table: "TableAccounts",
                type: "character varying(40)",
                maxLength: 40,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "CustomerId",
                table: "TableAccounts",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "DispatchedAtUtc",
                table: "TableAccounts",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ExpectedPayment",
                table: "TableAccounts",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "PaysWith",
                table: "TableAccounts",
                type: "numeric(18,4)",
                precision: 18,
                scale: 4,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Phone",
                table: "TableAccounts",
                type: "character varying(30)",
                maxLength: 30,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Zone",
                table: "TableAccounts",
                type: "character varying(40)",
                maxLength: 40,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "PromisedAtUtc",
                table: "Orders",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "Customers",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    BusinessId = table.Column<int>(type: "integer", nullable: false),
                    Name = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    Phone = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    PhoneKey = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    Address = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: true),
                    AddressNotes = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: true),
                    Zone = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: true),
                    LastOrderAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Customers", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Customers_Businesses_BusinessId",
                        column: x => x.BusinessId,
                        principalTable: "Businesses",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_TableAccounts_CustomerId",
                table: "TableAccounts",
                column: "CustomerId");

            migrationBuilder.CreateIndex(
                name: "IX_Customers_BusinessId_PhoneKey",
                table: "Customers",
                columns: new[] { "BusinessId", "PhoneKey" },
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_TableAccounts_Customers_CustomerId",
                table: "TableAccounts",
                column: "CustomerId",
                principalTable: "Customers",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_TableAccounts_Customers_CustomerId",
                table: "TableAccounts");

            migrationBuilder.DropTable(
                name: "Customers");

            migrationBuilder.DropIndex(
                name: "IX_TableAccounts_CustomerId",
                table: "TableAccounts");

            migrationBuilder.DropColumn(
                name: "Address",
                table: "TableAccounts");

            migrationBuilder.DropColumn(
                name: "AddressNotes",
                table: "TableAccounts");

            migrationBuilder.DropColumn(
                name: "Channel",
                table: "TableAccounts");

            migrationBuilder.DropColumn(
                name: "Courier",
                table: "TableAccounts");

            migrationBuilder.DropColumn(
                name: "CustomerId",
                table: "TableAccounts");

            migrationBuilder.DropColumn(
                name: "DispatchedAtUtc",
                table: "TableAccounts");

            migrationBuilder.DropColumn(
                name: "ExpectedPayment",
                table: "TableAccounts");

            migrationBuilder.DropColumn(
                name: "PaysWith",
                table: "TableAccounts");

            migrationBuilder.DropColumn(
                name: "Phone",
                table: "TableAccounts");

            migrationBuilder.DropColumn(
                name: "Zone",
                table: "TableAccounts");

            migrationBuilder.DropColumn(
                name: "PromisedAtUtc",
                table: "Orders");
        }
    }
}
