using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TaiNgheVN.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddOrderTransferNotifiedAtUtc : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "TransferNotifiedAtUtc",
                table: "Orders",
                type: "TEXT",
                nullable: true);

            // ISSUE-PAYMENT-012: backfill the durable notice flag for legacy orders once.
            // Prefer the earliest "Customer VietQR" audit log timestamp; if an order was already
            // marked PendingConfirmation by the PAYMENT-002 backfill without such a log, fall back
            // to OrderDate so existing notified state is not lost after upgrade.
            migrationBuilder.Sql("""
                UPDATE "Orders"
                SET "TransferNotifiedAtUtc" = COALESCE(
                    (SELECT MIN(l."Timestamp") FROM "OrderLogs" l
                     WHERE l."OrderId" = "Orders"."Id"
                       AND l."PerformedBy" = 'Customer VietQR'),
                    CASE WHEN "PaymentStatus" = 'PendingConfirmation' THEN "OrderDate" END
                )
                WHERE "PaymentMethod" = 'BankTransfer'
                  AND (
                      EXISTS (
                          SELECT 1 FROM "OrderLogs" l
                          WHERE l."OrderId" = "Orders"."Id"
                            AND l."PerformedBy" = 'Customer VietQR'
                      )
                      OR "PaymentStatus" = 'PendingConfirmation'
                  );
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "TransferNotifiedAtUtc",
                table: "Orders");
        }
    }
}
