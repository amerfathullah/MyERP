using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MyERP.Migrations
{
    /// <inheritdoc />
    public partial class AddSalesInvoiceItemAssetValues : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "AssetGrossValue",
                table: "Sal_SalesInvoiceItems",
                type: "numeric(18,4)",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "AssetValueAfterDepreciation",
                table: "Sal_SalesInvoiceItems",
                type: "numeric(18,4)",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "AssetGrossValue",
                table: "Sal_SalesInvoiceItems");

            migrationBuilder.DropColumn(
                name: "AssetValueAfterDepreciation",
                table: "Sal_SalesInvoiceItems");
        }
    }
}
