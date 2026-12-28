using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MyERP.Migrations
{
    /// <inheritdoc />
    public partial class AddPaymentRequestSettlements : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "LastEmailSentAt",
                table: "Acc_PaymentRequests",
                type: "timestamp without time zone",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "MuteEmail",
                table: "Acc_PaymentRequests",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<Guid>(
                name: "PaymentRequestId",
                table: "Acc_PaymentEntries",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "Acc_PaymentRequestSettlements",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: true),
                    PaymentRequestId = table.Column<Guid>(type: "uuid", nullable: false),
                    PaymentEntryId = table.Column<Guid>(type: "uuid", nullable: false),
                    PaymentNumber = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                    PostingDate = table.Column<DateTime>(type: "timestamp without time zone", nullable: false),
                    AgainstVoucherType = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    AgainstVoucherId = table.Column<Guid>(type: "uuid", nullable: false),
                    Amount = table.Column<decimal>(type: "numeric(18,2)", nullable: false),
                    IsReversed = table.Column<bool>(type: "boolean", nullable: false),
                    ExtraProperties = table.Column<string>(type: "text", nullable: false),
                    ConcurrencyStamp = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    CreationTime = table.Column<DateTime>(type: "timestamp without time zone", nullable: false),
                    CreatorId = table.Column<Guid>(type: "uuid", nullable: true),
                    LastModificationTime = table.Column<DateTime>(type: "timestamp without time zone", nullable: true),
                    LastModifierId = table.Column<Guid>(type: "uuid", nullable: true),
                    IsDeleted = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    DeleterId = table.Column<Guid>(type: "uuid", nullable: true),
                    DeletionTime = table.Column<DateTime>(type: "timestamp without time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Acc_PaymentRequestSettlements", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Acc_PaymentRequestSettlements_Acc_PaymentEntries_PaymentEnt~",
                        column: x => x.PaymentEntryId,
                        principalTable: "Acc_PaymentEntries",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_Acc_PaymentRequestSettlements_Acc_PaymentRequests_PaymentRe~",
                        column: x => x.PaymentRequestId,
                        principalTable: "Acc_PaymentRequests",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Acc_PaymentRequestSettlements_PaymentEntryId",
                table: "Acc_PaymentRequestSettlements",
                column: "PaymentEntryId");

            migrationBuilder.CreateIndex(
                name: "IX_Acc_PaymentRequestSettlements_PaymentRequestId",
                table: "Acc_PaymentRequestSettlements",
                column: "PaymentRequestId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "Acc_PaymentRequestSettlements");

            migrationBuilder.DropColumn(
                name: "LastEmailSentAt",
                table: "Acc_PaymentRequests");

            migrationBuilder.DropColumn(
                name: "MuteEmail",
                table: "Acc_PaymentRequests");

            migrationBuilder.DropColumn(
                name: "PaymentRequestId",
                table: "Acc_PaymentEntries");
        }
    }
}
