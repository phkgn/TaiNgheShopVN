using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TaiNgheVN.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddPaymentTransactions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "PaymentTransactions",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    OrderId = table.Column<int>(type: "INTEGER", nullable: false),
                    Provider = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    ProviderOrderId = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    RequestId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                    Amount = table.Column<long>(type: "INTEGER", nullable: false),
                    Status = table.Column<string>(type: "TEXT", maxLength: 20, nullable: false),
                    TransId = table.Column<string>(type: "TEXT", maxLength: 100, nullable: true),
                    PayUrl = table.Column<string>(type: "TEXT", maxLength: 1000, nullable: true),
                    QrCodeUrl = table.Column<string>(type: "TEXT", maxLength: 1000, nullable: true),
                    DeepLink = table.Column<string>(type: "TEXT", maxLength: 1000, nullable: true),
                    ResultCode = table.Column<int>(type: "INTEGER", nullable: true),
                    Note = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    CompletedAt = table.Column<DateTime>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PaymentTransactions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_PaymentTransactions_Orders_OrderId",
                        column: x => x.OrderId,
                        principalTable: "Orders",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_PaymentTransactions_OrderId_Status",
                table: "PaymentTransactions",
                columns: new[] { "OrderId", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_PaymentTransactions_ProviderOrderId",
                table: "PaymentTransactions",
                column: "ProviderOrderId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PaymentTransactions_TransId",
                table: "PaymentTransactions",
                column: "TransId");

            // Backward-compatible backfill from legacy Orders state (Wave 7A payment fields).
            // Paid MoMo orders (with a provider transId) become Paid transaction rows; legacy
            // pending MoMo orders that already persisted a ProviderOrderId become Pending rows.
            migrationBuilder.Sql("""
                INSERT INTO "PaymentTransactions"
                    ("OrderId","Provider","ProviderOrderId","RequestId","Amount","Status","TransId",
                     "PayUrl","QrCodeUrl","DeepLink","ResultCode","Note","CreatedAt","CompletedAt")
                SELECT
                    o."Id",
                    'MoMo',
                    COALESCE(NULLIF(o."ProviderOrderId", ''), 'LEGACY-MOMO-' || o."Id" || '-' || o."ProviderTransactionId"),
                    NULL,
                    o."DiscountedTotal",
                    'Paid',
                    o."ProviderTransactionId",
                    NULL, NULL, NULL,
                    0,
                    'Backfilled from legacy paid MoMo order',
                    COALESCE(o."PaidAtUtc", o."OrderDate"),
                    COALESCE(o."PaidAtUtc", o."OrderDate")
                FROM "Orders" o
                WHERE o."PaymentMethod" = 'MoMo'
                  AND o."PaymentStatus" = 'Paid'
                  AND o."ProviderTransactionId" IS NOT NULL
                  AND o."ProviderTransactionId" <> ''
                  AND NOT EXISTS (
                      SELECT 1 FROM "PaymentTransactions" t
                      WHERE t."ProviderOrderId" = COALESCE(NULLIF(o."ProviderOrderId", ''), 'LEGACY-MOMO-' || o."Id" || '-' || o."ProviderTransactionId")
                  );
                """);

            migrationBuilder.Sql("""
                INSERT INTO "PaymentTransactions"
                    ("OrderId","Provider","ProviderOrderId","RequestId","Amount","Status","TransId",
                     "PayUrl","QrCodeUrl","DeepLink","ResultCode","Note","CreatedAt","CompletedAt")
                SELECT
                    o."Id",
                    'MoMo',
                    o."ProviderOrderId",
                    NULL,
                    o."DiscountedTotal",
                    'Pending',
                    NULL,
                    NULL, NULL, NULL,
                    NULL,
                    'Backfilled pending legacy MoMo transaction',
                    o."OrderDate",
                    NULL
                FROM "Orders" o
                WHERE o."PaymentMethod" = 'MoMo'
                  AND o."Status" = 'Pending'
                  AND o."PaymentStatus" = 'Pending'
                  AND o."ProviderOrderId" IS NOT NULL
                  AND o."ProviderOrderId" <> ''
                  AND NOT EXISTS (
                      SELECT 1 FROM "PaymentTransactions" t
                      WHERE t."ProviderOrderId" = o."ProviderOrderId"
                  );
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "PaymentTransactions");
        }
    }
}
