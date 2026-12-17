using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TaiNgheVN.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class ReconcileStockSsot : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.UpdateData(
                table: "Products",
                keyColumn: "Id",
                keyValue: 1,
                column: "Stock",
                value: 35);

            // Reconcile historical drift: for every product that has variants, Product.Stock
            // is an aggregate that must equal SUM(ProductVariant.Stock). Products without
            // variants keep their own authoritative Product.Stock value untouched.
            migrationBuilder.Sql("""
                UPDATE "Products"
                SET "Stock" = (
                    SELECT COALESCE(SUM(v."Stock"), 0)
                    FROM "ProductVariants" v
                    WHERE v."ProductId" = "Products"."Id"
                )
                WHERE EXISTS (
                    SELECT 1
                    FROM "ProductVariants" v
                    WHERE v."ProductId" = "Products"."Id"
                );
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.UpdateData(
                table: "Products",
                keyColumn: "Id",
                keyValue: 1,
                column: "Stock",
                value: 25);
        }
    }
}
