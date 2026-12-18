using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TaiNgheVN.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddVariantForeignKeys : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // ISSUE-DB-007 data cleanup/backfill BEFORE adding FK constraints: legacy rows used 0
            // as "no variant" and may contain dangling variant ids (variant deleted) or a variant
            // that belongs to another product. Keep the business row + VariantInfo snapshot and
            // normalize the reference to NULL so the new FK accepts existing data.
            migrationBuilder.Sql("""
                UPDATE "OrderItems"
                SET "VariantId" = NULL
                WHERE "VariantId" IS NOT NULL
                  AND (
                      "VariantId" <= 0
                      OR NOT EXISTS (
                          SELECT 1 FROM "ProductVariants" v
                          WHERE v."Id" = "OrderItems"."VariantId"
                            AND v."ProductId" = "OrderItems"."ProductId"
                      )
                  );
                """);

            migrationBuilder.Sql("""
                UPDATE "PurchaseOrderItems"
                SET "VariantId" = NULL
                WHERE "VariantId" IS NOT NULL
                  AND (
                      "VariantId" <= 0
                      OR NOT EXISTS (
                          SELECT 1 FROM "ProductVariants" v
                          WHERE v."Id" = "PurchaseOrderItems"."VariantId"
                            AND v."ProductId" = "PurchaseOrderItems"."ProductId"
                      )
                  );
                """);

            migrationBuilder.CreateIndex(
                name: "IX_PurchaseOrderItems_VariantId",
                table: "PurchaseOrderItems",
                column: "VariantId");

            migrationBuilder.CreateIndex(
                name: "IX_OrderItems_VariantId",
                table: "OrderItems",
                column: "VariantId");

            migrationBuilder.AddForeignKey(
                name: "FK_OrderItems_ProductVariants_VariantId",
                table: "OrderItems",
                column: "VariantId",
                principalTable: "ProductVariants",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_PurchaseOrderItems_ProductVariants_VariantId",
                table: "PurchaseOrderItems",
                column: "VariantId",
                principalTable: "ProductVariants",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_OrderItems_ProductVariants_VariantId",
                table: "OrderItems");

            migrationBuilder.DropForeignKey(
                name: "FK_PurchaseOrderItems_ProductVariants_VariantId",
                table: "PurchaseOrderItems");

            migrationBuilder.DropIndex(
                name: "IX_PurchaseOrderItems_VariantId",
                table: "PurchaseOrderItems");

            migrationBuilder.DropIndex(
                name: "IX_OrderItems_VariantId",
                table: "OrderItems");
        }
    }
}
