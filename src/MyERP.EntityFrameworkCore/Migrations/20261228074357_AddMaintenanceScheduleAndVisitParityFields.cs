using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MyERP.Migrations
{
    /// <inheritdoc />
    public partial class AddMaintenanceScheduleAndVisitParityFields : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "CustomerFeedback",
                table: "Ast_MaintenanceVisits",
                type: "character varying(2000)",
                maxLength: 2000,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "MaintenanceScheduleDetailId",
                table: "Ast_MaintenanceVisits",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "VisitTime",
                table: "Ast_MaintenanceVisits",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AlterColumn<string>(
                name: "WorkDone",
                table: "Ast_MaintenanceVisitPurposes",
                type: "character varying(4000)",
                maxLength: 4000,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "character varying(200)",
                oldMaxLength: 200);

            migrationBuilder.AddColumn<Guid>(
                name: "MaintenanceScheduleDetailId",
                table: "Ast_MaintenanceVisitPurposes",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "ServicePersonId",
                table: "Ast_MaintenanceVisitPurposes",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "NoOfVisits",
                table: "Ast_MaintenanceSchedules",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CompletionStatus",
                table: "Ast_MaintenanceScheduleDetails",
                type: "character varying(30)",
                maxLength: 30,
                nullable: false,
                defaultValue: "Pending");

            migrationBuilder.Sql(
                @"UPDATE ""Ast_MaintenanceScheduleDetails"" SET ""CompletionStatus"" = 'Fully Completed' WHERE ""IsCompleted"" = true;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "CustomerFeedback",
                table: "Ast_MaintenanceVisits");

            migrationBuilder.DropColumn(
                name: "MaintenanceScheduleDetailId",
                table: "Ast_MaintenanceVisits");

            migrationBuilder.DropColumn(
                name: "VisitTime",
                table: "Ast_MaintenanceVisits");

            migrationBuilder.DropColumn(
                name: "MaintenanceScheduleDetailId",
                table: "Ast_MaintenanceVisitPurposes");

            migrationBuilder.DropColumn(
                name: "ServicePersonId",
                table: "Ast_MaintenanceVisitPurposes");

            migrationBuilder.DropColumn(
                name: "NoOfVisits",
                table: "Ast_MaintenanceSchedules");

            migrationBuilder.DropColumn(
                name: "CompletionStatus",
                table: "Ast_MaintenanceScheduleDetails");

            migrationBuilder.AlterColumn<string>(
                name: "WorkDone",
                table: "Ast_MaintenanceVisitPurposes",
                type: "character varying(200)",
                maxLength: 200,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "character varying(4000)",
                oldMaxLength: 4000);
        }
    }
}
