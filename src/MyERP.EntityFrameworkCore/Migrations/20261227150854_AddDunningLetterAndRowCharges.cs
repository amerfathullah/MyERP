using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MyERP.Migrations
{
    /// <inheritdoc />
    public partial class AddDunningLetterAndRowCharges : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "BodyText",
                table: "Sal_Dunnings",
                type: "character varying(8000)",
                maxLength: 8000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ClosingText",
                table: "Sal_Dunnings",
                type: "character varying(8000)",
                maxLength: 8000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Language",
                table: "Sal_Dunnings",
                type: "character varying(10)",
                maxLength: 10,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "SupersededById",
                table: "Sal_Dunnings",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "DunningLevel",
                table: "Sal_DunningOverduePayments",
                type: "integer",
                nullable: false,
                defaultValue: 1);

            migrationBuilder.AddColumn<decimal>(
                name: "InterestAmount",
                table: "Sal_DunningOverduePayments",
                type: "numeric(18,2)",
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<DateTime>(
                name: "InterestFrom",
                table: "Sal_DunningOverduePayments",
                type: "timestamp without time zone",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Sal_Dunnings_SupersededById",
                table: "Sal_Dunnings",
                column: "SupersededById");

            migrationBuilder.AddForeignKey(
                name: "FK_Sal_Dunnings_Sal_Dunnings_SupersededById",
                table: "Sal_Dunnings",
                column: "SupersededById",
                principalTable: "Sal_Dunnings",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Sal_Dunnings_Sal_Dunnings_SupersededById",
                table: "Sal_Dunnings");

            migrationBuilder.DropIndex(
                name: "IX_Sal_Dunnings_SupersededById",
                table: "Sal_Dunnings");

            migrationBuilder.DropColumn(
                name: "BodyText",
                table: "Sal_Dunnings");

            migrationBuilder.DropColumn(
                name: "ClosingText",
                table: "Sal_Dunnings");

            migrationBuilder.DropColumn(
                name: "Language",
                table: "Sal_Dunnings");

            migrationBuilder.DropColumn(
                name: "SupersededById",
                table: "Sal_Dunnings");

            migrationBuilder.DropColumn(
                name: "DunningLevel",
                table: "Sal_DunningOverduePayments");

            migrationBuilder.DropColumn(
                name: "InterestAmount",
                table: "Sal_DunningOverduePayments");

            migrationBuilder.DropColumn(
                name: "InterestFrom",
                table: "Sal_DunningOverduePayments");
        }
    }
}
