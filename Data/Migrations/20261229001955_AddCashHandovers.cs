using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace GastroApp.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddCashHandovers : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "HandoversJson",
                table: "CashRegisters",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "OpenedByUserId",
                table: "CashRegisters",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "OpenedByUsername",
                table: "CashRegisters",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "HandoversJson",
                table: "CashRegisters");

            migrationBuilder.DropColumn(
                name: "OpenedByUserId",
                table: "CashRegisters");

            migrationBuilder.DropColumn(
                name: "OpenedByUsername",
                table: "CashRegisters");
        }
    }
}
