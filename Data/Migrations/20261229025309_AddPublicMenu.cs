using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace GastroApp.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddPublicMenu : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Description",
                table: "Products",
                type: "character varying(300)",
                maxLength: 300,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "HiddenFromMenu",
                table: "Products",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "PublicMenuCode",
                table: "Branches",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Branches_PublicMenuCode",
                table: "Branches",
                column: "PublicMenuCode",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Branches_PublicMenuCode",
                table: "Branches");

            migrationBuilder.DropColumn(
                name: "Description",
                table: "Products");

            migrationBuilder.DropColumn(
                name: "HiddenFromMenu",
                table: "Products");

            migrationBuilder.DropColumn(
                name: "PublicMenuCode",
                table: "Branches");
        }
    }
}
