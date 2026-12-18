using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TaiNgheVN.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddOrderRefundState : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "RefundedAmount",
                table: "Orders",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<int>(
                name: "ReturnedQuantity",
                table: "OrderItems",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            // Backfill snapshot refund amount from already approved/completed return requests
            // (capped at goods paid = DiscountedTotal - ShippingFee), so existing refunded orders
            // are excluded from net revenue consistently after deployment.
            migrationBuilder.Sql("""
                UPDATE "Orders"
                SET "RefundedAmount" = MIN(
                    MAX(0, "DiscountedTotal" - MAX(0, "ShippingFee")),
                    COALESCE((
                        SELECT SUM(r."RefundAmount")
                        FROM "ReturnRequests" r
                        WHERE r."OrderId" = "Orders"."Id"
                          AND r."Status" IN ('Approved', 'Completed')
                    ), 0)
                );
                """);

            // Paid orders whose goods value was fully refunded move to PaymentStatus=Refunded;
            // partial refunds and never-paid orders keep their existing payment state.
            migrationBuilder.Sql("""
                UPDATE "Orders"
                SET "PaymentStatus" = 'Refunded'
                WHERE "PaymentStatus" = 'Paid'
                  AND ("DiscountedTotal" - MAX(0, "ShippingFee")) > 0
                  AND "RefundedAmount" >= ("DiscountedTotal" - MAX(0, "ShippingFee"));
                """);

            // Backfill per-item returned quantities from resolved ReturnRequest ItemsJson.
            migrationBuilder.Sql("""
                UPDATE "OrderItems"
                SET "ReturnedQuantity" = MIN(
                    "Quantity",
                    COALESCE((
                        SELECT SUM(CAST(json_extract(je.value, '$.Quantity') AS INTEGER))
                        FROM "ReturnRequests" r, json_each(r."ItemsJson") je
                        WHERE r."OrderId" = "OrderItems"."OrderId"
                          AND r."Status" IN ('Approved', 'Completed')
                          AND CAST(json_extract(je.value, '$.OrderItemId') AS INTEGER) = "OrderItems"."Id"
                          AND CAST(json_extract(je.value, '$.Quantity') AS INTEGER) > 0
                    ), 0)
                );
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "RefundedAmount",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "ReturnedQuantity",
                table: "OrderItems");
        }
    }
}
