using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace GastroApp.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddFiscalRecovery : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "CustomerVatCondition",
                table: "FiscalDocuments",
                type: "integer",
                nullable: false,
                defaultValue: 5);

            migrationBuilder.AddColumn<DateOnly>(
                name: "IssuedOn",
                table: "FiscalDocuments",
                type: "date",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "SentVoucherNumber",
                table: "FiscalDocuments",
                type: "bigint",
                nullable: true);

            // Until now, a customer with CUIT was always Responsable Inscripto.
            migrationBuilder.Sql("UPDATE \"FiscalDocuments\" SET \"CustomerVatCondition\" = 1 WHERE \"CustomerDocType\" = 80");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "CustomerVatCondition",
                table: "FiscalDocuments");

            migrationBuilder.DropColumn(
                name: "IssuedOn",
                table: "FiscalDocuments");

            migrationBuilder.DropColumn(
                name: "SentVoucherNumber",
                table: "FiscalDocuments");
        }
    }
}
