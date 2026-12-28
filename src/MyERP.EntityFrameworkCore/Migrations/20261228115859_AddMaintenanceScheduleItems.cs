using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MyERP.Migrations
{
    /// <inheritdoc />
    public partial class AddMaintenanceScheduleItems : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "ItemId",
                table: "Ast_MaintenanceScheduleDetails",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "MaintenanceScheduleItemId",
                table: "Ast_MaintenanceScheduleDetails",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "SalesPersonId",
                table: "Ast_MaintenanceScheduleDetails",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "SerialNoId",
                table: "Ast_MaintenanceScheduleDetails",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "Ast_MaintenanceScheduleItems",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    MaintenanceScheduleId = table.Column<Guid>(type: "uuid", nullable: false),
                    RowNo = table.Column<int>(type: "integer", nullable: false),
                    ItemId = table.Column<Guid>(type: "uuid", nullable: false),
                    SerialNoId = table.Column<Guid>(type: "uuid", nullable: true),
                    SalesPersonId = table.Column<Guid>(type: "uuid", nullable: true),
                    StartDate = table.Column<DateTime>(type: "timestamp without time zone", nullable: false),
                    EndDate = table.Column<DateTime>(type: "timestamp without time zone", nullable: false),
                    Periodicity = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    NoOfVisits = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Ast_MaintenanceScheduleItems", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Ast_MaintenanceScheduleItems_Ast_MaintenanceSchedules_Maint~",
                        column: x => x.MaintenanceScheduleId,
                        principalTable: "Ast_MaintenanceSchedules",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Ast_MaintenanceScheduleItems_MaintenanceScheduleId",
                table: "Ast_MaintenanceScheduleItems",
                column: "MaintenanceScheduleId");

            migrationBuilder.CreateIndex(
                name: "IX_Ast_MaintenanceScheduleItems_SerialNoId",
                table: "Ast_MaintenanceScheduleItems",
                column: "SerialNoId");

            // Existing schedules hold one item on the header: give each its item row, then point its
            // visits at that row. Asset-only schedules have no item and stay header-only.
            migrationBuilder.Sql(@"
INSERT INTO ""Ast_MaintenanceScheduleItems""
    (""Id"", ""MaintenanceScheduleId"", ""RowNo"", ""ItemId"", ""SerialNoId"", ""SalesPersonId"", ""StartDate"", ""EndDate"", ""Periodicity"", ""NoOfVisits"")
SELECT gen_random_uuid(), s.""Id"", 1, COALESCE(s.""ItemId"", n.""ItemId""), s.""SerialNoId"", s.""SalesPersonId"", s.""StartDate"", s.""EndDate"", s.""Periodicity"",
    COALESCE(NULLIF(s.""NoOfVisits"", 0), NULLIF((SELECT COUNT(*) FROM ""Ast_MaintenanceScheduleDetails"" d WHERE d.""MaintenanceScheduleId"" = s.""Id""), 0), 1)
FROM ""Ast_MaintenanceSchedules"" s
LEFT JOIN ""Inv_SerialNos"" n ON n.""Id"" = s.""SerialNoId""
WHERE COALESCE(s.""ItemId"", n.""ItemId"") IS NOT NULL;

UPDATE ""Ast_MaintenanceScheduleDetails"" d
SET ""MaintenanceScheduleItemId"" = i.""Id"", ""ItemId"" = i.""ItemId"", ""SerialNoId"" = i.""SerialNoId"", ""SalesPersonId"" = i.""SalesPersonId""
FROM ""Ast_MaintenanceScheduleItems"" i
WHERE i.""MaintenanceScheduleId"" = d.""MaintenanceScheduleId"";

UPDATE ""Ast_MaintenanceScheduleDetails"" d
SET ""SalesPersonId"" = s.""SalesPersonId""
FROM ""Ast_MaintenanceSchedules"" s
WHERE s.""Id"" = d.""MaintenanceScheduleId"" AND d.""MaintenanceScheduleItemId"" IS NULL;
");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "Ast_MaintenanceScheduleItems");

            migrationBuilder.DropColumn(
                name: "ItemId",
                table: "Ast_MaintenanceScheduleDetails");

            migrationBuilder.DropColumn(
                name: "MaintenanceScheduleItemId",
                table: "Ast_MaintenanceScheduleDetails");

            migrationBuilder.DropColumn(
                name: "SalesPersonId",
                table: "Ast_MaintenanceScheduleDetails");

            migrationBuilder.DropColumn(
                name: "SerialNoId",
                table: "Ast_MaintenanceScheduleDetails");
        }
    }
}
