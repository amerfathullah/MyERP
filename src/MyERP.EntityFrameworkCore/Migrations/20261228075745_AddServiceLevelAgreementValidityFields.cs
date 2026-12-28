using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MyERP.Migrations
{
    /// <inheritdoc />
    public partial class AddServiceLevelAgreementValidityFields : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "DefaultPriority",
                table: "Sup_ServiceLevelAgreements",
                type: "character varying(50)",
                maxLength: 50,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "EndDate",
                table: "Sup_ServiceLevelAgreements",
                type: "timestamp without time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "StartDate",
                table: "Sup_ServiceLevelAgreements",
                type: "timestamp without time zone",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "DefaultPriority",
                table: "Sup_ServiceLevelAgreements");

            migrationBuilder.DropColumn(
                name: "EndDate",
                table: "Sup_ServiceLevelAgreements");

            migrationBuilder.DropColumn(
                name: "StartDate",
                table: "Sup_ServiceLevelAgreements");
        }
    }
}
