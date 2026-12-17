using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TaiNgheVN.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddOrderPaymentState : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "PaidAmount",
                table: "Orders",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "PaidAtUtc",
                table: "Orders",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PaymentStatus",
                table: "Orders",
                type: "TEXT",
                maxLength: 24,
                nullable: false,
                defaultValue: "Unpaid");

            migrationBuilder.AddColumn<string>(
                name: "ProviderOrderId",
                table: "Orders",
                type: "TEXT",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ProviderTransactionId",
                table: "Orders",
                type: "TEXT",
                maxLength: 100,
                nullable: true);

            // Backward-compatible backfill for legacy orders created before payment state existed.
            // Never invent a Paid state without evidence: only MoMo success logs and Delivered COD
            // are treated as paid; legacy online orders without proof stay Pending/PendingConfirmation.
            migrationBuilder.Sql("""
                UPDATE "Orders"
                SET "PaymentStatus" = CASE
                    WHEN "PaymentMethod" = 'COD' THEN
                        CASE WHEN "Status" = 'Delivered' THEN 'Paid' ELSE 'Unpaid' END
                    WHEN "PaymentMethod" = 'MoMo' THEN
                        CASE
                            WHEN EXISTS (
                                SELECT 1 FROM "OrderLogs" l
                                WHERE l."OrderId" = "Orders"."Id"
                                  AND l."PerformedBy" NOT LIKE '%(orphan)%'
                                  AND l."Note" LIKE '%Mã GD: %'
                            ) THEN 'Paid'
                            WHEN "Status" = 'Pending' THEN 'Pending'
                            ELSE 'Unpaid'
                        END
                    WHEN "PaymentMethod" = 'BankTransfer' THEN
                        CASE
                            WHEN EXISTS (
                                SELECT 1 FROM "OrderLogs" l
                                WHERE l."OrderId" = "Orders"."Id"
                                  AND l."PerformedBy" = 'Customer VietQR'
                            ) THEN 'PendingConfirmation'
                            ELSE 'Pending'
                        END
                    ELSE 'Unpaid'
                END;
                """);

            migrationBuilder.Sql("""
                UPDATE "Orders"
                SET "PaidAtUtc" = (
                        SELECT l."Timestamp" FROM "OrderLogs" l
                        WHERE l."OrderId" = "Orders"."Id"
                          AND l."PerformedBy" NOT LIKE '%(orphan)%'
                          AND l."Note" LIKE '%Mã GD: %'
                        ORDER BY l."Timestamp" LIMIT 1
                    ),
                    "ProviderTransactionId" = (
                        SELECT rtrim(substr(l."Note", instr(l."Note", 'Mã GD: ') + 7), ')')
                        FROM "OrderLogs" l
                        WHERE l."OrderId" = "Orders"."Id"
                          AND l."PerformedBy" NOT LIKE '%(orphan)%'
                          AND l."Note" LIKE '%Mã GD: %'
                        ORDER BY l."Timestamp" LIMIT 1
                    ),
                    "PaidAmount" = "DiscountedTotal"
                WHERE "PaymentMethod" = 'MoMo' AND "PaymentStatus" = 'Paid';
                """);

            migrationBuilder.Sql("""
                UPDATE "Orders"
                SET "PaidAtUtc" = COALESCE(
                        (SELECT l."Timestamp" FROM "OrderLogs" l
                         WHERE l."OrderId" = "Orders"."Id" AND l."NewStatus" = 'Delivered'
                         ORDER BY l."Timestamp" DESC LIMIT 1),
                        "OrderDate"
                    ),
                    "PaidAmount" = "DiscountedTotal"
                WHERE "PaymentMethod" = 'COD' AND "Status" = 'Delivered';
                """);

            migrationBuilder.CreateIndex(
                name: "IX_Orders_ProviderOrderId",
                table: "Orders",
                column: "ProviderOrderId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Orders_ProviderTransactionId",
                table: "Orders",
                column: "ProviderTransactionId",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Orders_ProviderOrderId",
                table: "Orders");

            migrationBuilder.DropIndex(
                name: "IX_Orders_ProviderTransactionId",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "PaidAmount",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "PaidAtUtc",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "PaymentStatus",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "ProviderOrderId",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "ProviderTransactionId",
                table: "Orders");
        }
    }
}
