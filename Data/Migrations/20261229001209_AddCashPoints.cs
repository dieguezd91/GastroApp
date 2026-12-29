using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace GastroApp.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddCashPoints : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_PosCartDrafts_ActivePerOperator",
                table: "PosCartDrafts");

            migrationBuilder.DropIndex(
                name: "IX_CashRegisters_SingleOpenPerBranch",
                table: "CashRegisters");

            migrationBuilder.AddColumn<string>(
                name: "CashPoint",
                table: "PosCartDrafts",
                type: "character varying(40)",
                maxLength: 40,
                nullable: false,
                // Existing records belong to the point every business starts with.
                defaultValue: "Caja principal");

            migrationBuilder.AddColumn<string>(
                name: "PointName",
                table: "CashRegisters",
                type: "character varying(40)",
                maxLength: 40,
                nullable: false,
                // Existing records belong to the point every business starts with.
                defaultValue: "Caja principal");

            migrationBuilder.CreateIndex(
                name: "IX_PosCartDrafts_ActivePerOperatorAndPoint",
                table: "PosCartDrafts",
                columns: new[] { "BusinessId", "BranchId", "OwnerUserId", "CashPoint" },
                unique: true,
                filter: "\"Status\" = 0");

            migrationBuilder.CreateIndex(
                name: "IX_CashRegisters_SingleOpenPerPoint",
                table: "CashRegisters",
                columns: new[] { "BusinessId", "BranchId", "PointName" },
                unique: true,
                filter: "\"IsOpen\" = true");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_PosCartDrafts_ActivePerOperatorAndPoint",
                table: "PosCartDrafts");

            migrationBuilder.DropIndex(
                name: "IX_CashRegisters_SingleOpenPerPoint",
                table: "CashRegisters");

            migrationBuilder.DropColumn(
                name: "CashPoint",
                table: "PosCartDrafts");

            migrationBuilder.DropColumn(
                name: "PointName",
                table: "CashRegisters");

            migrationBuilder.CreateIndex(
                name: "IX_PosCartDrafts_ActivePerOperator",
                table: "PosCartDrafts",
                columns: new[] { "BusinessId", "BranchId", "OwnerUserId" },
                unique: true,
                filter: "\"Status\" = 0");

            migrationBuilder.CreateIndex(
                name: "IX_CashRegisters_SingleOpenPerBranch",
                table: "CashRegisters",
                columns: new[] { "BusinessId", "BranchId" },
                unique: true,
                filter: "\"IsOpen\" = true");
        }
    }
}
