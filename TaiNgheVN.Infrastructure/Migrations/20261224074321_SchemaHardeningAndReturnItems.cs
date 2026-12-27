using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

#pragma warning disable CA1814 // Prefer jagged arrays over multidimensional

namespace TaiNgheVN.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class SchemaHardeningAndReturnItems : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_PointTransactions_AspNetUsers_UserId",
                table: "PointTransactions");

            migrationBuilder.DropForeignKey(
                name: "FK_ReturnRequests_AspNetUsers_UserId",
                table: "ReturnRequests");

            // Note: Removed EF auto-generated DeleteData calls for Categories/Products/ProductVariants/Coupons/Banners
            // after removing HasData from AppDbContext, so existing rows are never deleted.

            // Rebuild UserCartItems directly in SQL so legacy VariantId = 0 / orphan VariantIds are converted
            // to NULL and deduplicated BEFORE the new FK to ProductVariants and filtered unique indexes apply.
            migrationBuilder.Sql("""
                CREATE TABLE "UserCartItems_new" (
                    "Id" INTEGER NOT NULL CONSTRAINT "PK_UserCartItems" PRIMARY KEY AUTOINCREMENT,
                    "AddedDate" TEXT NOT NULL,
                    "ProductId" INTEGER NOT NULL,
                    "Quantity" INTEGER NOT NULL,
                    "UserCartId" INTEGER NOT NULL,
                    "VariantId" INTEGER NULL,
                    CONSTRAINT "FK_UserCartItems_ProductVariants_VariantId" FOREIGN KEY ("VariantId") REFERENCES "ProductVariants" ("Id") ON DELETE CASCADE,
                    CONSTRAINT "FK_UserCartItems_Products_ProductId" FOREIGN KEY ("ProductId") REFERENCES "Products" ("Id") ON DELETE CASCADE,
                    CONSTRAINT "FK_UserCartItems_UserCarts_UserCartId" FOREIGN KEY ("UserCartId") REFERENCES "UserCarts" ("Id") ON DELETE CASCADE
                );

                INSERT INTO "UserCartItems_new" ("Id", "AddedDate", "ProductId", "Quantity", "UserCartId", "VariantId")
                SELECT
                    MIN("Id"),
                    MIN("AddedDate"),
                    "ProductId",
                    SUM("Quantity"),
                    "UserCartId",
                    CASE
                        WHEN "VariantId" = 0 OR "VariantId" NOT IN (SELECT "Id" FROM "ProductVariants") THEN NULL
                        ELSE "VariantId"
                    END AS "NormalizedVariantId"
                FROM "UserCartItems"
                GROUP BY
                    "UserCartId",
                    "ProductId",
                    CASE
                        WHEN "VariantId" = 0 OR "VariantId" NOT IN (SELECT "Id" FROM "ProductVariants") THEN NULL
                        ELSE "VariantId"
                    END;

                DROP TABLE "UserCartItems";
                ALTER TABLE "UserCartItems_new" RENAME TO "UserCartItems";

                CREATE INDEX "IX_UserCartItems_ProductId" ON "UserCartItems" ("ProductId");
                CREATE INDEX "IX_UserCartItems_VariantId" ON "UserCartItems" ("VariantId");
                CREATE UNIQUE INDEX "UX_UserCartItems_Cart_Product_NoVariant" ON "UserCartItems" ("UserCartId", "ProductId") WHERE "VariantId" IS NULL;
                CREATE UNIQUE INDEX "UX_UserCartItems_Cart_Product_Variant" ON "UserCartItems" ("UserCartId", "ProductId", "VariantId") WHERE "VariantId" IS NOT NULL;
                """);

            migrationBuilder.AlterColumn<string>(
                name: "Email",
                table: "Subscribers",
                type: "TEXT",
                maxLength: 200,
                nullable: false,
                collation: "NOCASE",
                oldClrType: typeof(string),
                oldType: "TEXT",
                oldMaxLength: 200);

            migrationBuilder.AddColumn<DateTime>(
                name: "CompletedAt",
                table: "ReturnRequests",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CompletedBy",
                table: "ReturnRequests",
                type: "TEXT",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RefundMethod",
                table: "ReturnRequests",
                type: "TEXT",
                maxLength: 50,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RefundTransactionRef",
                table: "ReturnRequests",
                type: "TEXT",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AlterColumn<string>(
                name: "SKU",
                table: "ProductVariants",
                type: "TEXT",
                maxLength: 50,
                nullable: false,
                collation: "NOCASE",
                oldClrType: typeof(string),
                oldType: "TEXT",
                oldMaxLength: 50);

            migrationBuilder.AddColumn<bool>(
                name: "IsActive",
                table: "ProductVariants",
                type: "INTEGER",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<bool>(
                name: "IsActive",
                table: "Products",
                type: "INTEGER",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<string>(
                name: "ProductName",
                table: "OrderItems",
                type: "TEXT",
                maxLength: 200,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "Sku",
                table: "OrderItems",
                type: "TEXT",
                maxLength: 50,
                nullable: true);

            // Backfill ProductName and Sku snapshots for existing OrderItems.
            migrationBuilder.Sql("""
                UPDATE "OrderItems"
                SET "ProductName" = COALESCE((SELECT p."Name" FROM "Products" p WHERE p."Id" = "OrderItems"."ProductId"), ''),
                    "Sku" = (SELECT pv."SKU" FROM "ProductVariants" pv WHERE pv."Id" = "OrderItems"."VariantId");
                """);

            migrationBuilder.AlterColumn<string>(
                name: "Code",
                table: "Coupons",
                type: "TEXT",
                maxLength: 50,
                nullable: false,
                collation: "NOCASE",
                oldClrType: typeof(string),
                oldType: "TEXT",
                oldMaxLength: 50);

            migrationBuilder.CreateTable(
                name: "ReturnRequestItems",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    ReturnRequestId = table.Column<int>(type: "INTEGER", nullable: false),
                    OrderItemId = table.Column<int>(type: "INTEGER", nullable: false),
                    Quantity = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReturnRequestItems", x => x.Id);
                    table.CheckConstraint("CK_ReturnRequestItems_Quantity_Positive", "\"Quantity\" > 0");
                    table.ForeignKey(
                        name: "FK_ReturnRequestItems_OrderItems_OrderItemId",
                        column: x => x.OrderItemId,
                        principalTable: "OrderItems",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ReturnRequestItems_ReturnRequests_ReturnRequestId",
                        column: x => x.ReturnRequestId,
                        principalTable: "ReturnRequests",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            // Migrate existing ReturnRequests.ItemsJson rows into ReturnRequestItems BEFORE dropping ItemsJson.
            migrationBuilder.Sql("""
                INSERT INTO "ReturnRequestItems" ("ReturnRequestId", "OrderItemId", "Quantity")
                SELECT
                    r."Id",
                    CAST(COALESCE(json_extract(j.value, '$.OrderItemId'), json_extract(j.value, '$.orderItemId')) AS INTEGER) AS OrderItemId,
                    SUM(CAST(COALESCE(json_extract(j.value, '$.Quantity'), json_extract(j.value, '$.quantity')) AS INTEGER)) AS Quantity
                FROM "ReturnRequests" r
                JOIN json_each(r."ItemsJson") j
                WHERE r."ItemsJson" IS NOT NULL
                  AND r."ItemsJson" <> ''
                  AND json_valid(r."ItemsJson") = 1
                  AND CAST(COALESCE(json_extract(j.value, '$.Quantity'), json_extract(j.value, '$.quantity')) AS INTEGER) > 0
                  AND CAST(COALESCE(json_extract(j.value, '$.OrderItemId'), json_extract(j.value, '$.orderItemId')) AS INTEGER) IN (SELECT "Id" FROM "OrderItems")
                GROUP BY r."Id", CAST(COALESCE(json_extract(j.value, '$.OrderItemId'), json_extract(j.value, '$.orderItemId')) AS INTEGER);
                """);

            // Validate that every non-empty ItemsJson payload was migrated before dropping the column.
            // A temporary trigger raises ABORT when any row contains malformed JSON, a missing/invalid
            // OrderItemId or Quantity, or produced zero ReturnRequestItems rows, so legacy data can
            // never be silently discarded leaving an empty return request.
            migrationBuilder.Sql("""
                DROP TRIGGER IF EXISTS "__Wave4_MigrationGuard_ReturnItems";
                DROP TABLE IF EXISTS "__Wave4_MigrationGuard";
                CREATE TEMP TABLE "__Wave4_MigrationGuard" ("Probe" INTEGER NOT NULL);
                CREATE TEMP TRIGGER "__Wave4_MigrationGuard_ReturnItems"
                BEFORE INSERT ON "__Wave4_MigrationGuard"
                WHEN EXISTS (
                    SELECT 1
                    FROM "ReturnRequests" r
                    WHERE r."ItemsJson" IS NOT NULL
                      AND TRIM(r."ItemsJson") <> ''
                      AND (
                          json_valid(r."ItemsJson") = 0
                          OR NOT EXISTS (
                              SELECT 1 FROM "ReturnRequestItems" i
                              WHERE i."ReturnRequestId" = r."Id"
                          )
                          OR EXISTS (
                              SELECT 1
                              FROM json_each(
                                  CASE WHEN json_valid(r."ItemsJson") = 1 THEN r."ItemsJson" ELSE '[]' END
                              ) j
                              WHERE COALESCE(json_extract(j.value, '$.OrderItemId'), json_extract(j.value, '$.orderItemId')) IS NULL
                                 OR CAST(COALESCE(json_extract(j.value, '$.OrderItemId'), json_extract(j.value, '$.orderItemId')) AS INTEGER) NOT IN (SELECT "Id" FROM "OrderItems")
                                 OR COALESCE(json_extract(j.value, '$.Quantity'), json_extract(j.value, '$.quantity')) IS NULL
                                 OR CAST(COALESCE(json_extract(j.value, '$.Quantity'), json_extract(j.value, '$.quantity')) AS INTEGER) <= 0
                          )
                      )
                )
                BEGIN
                    SELECT RAISE(ABORT, 'SchemaHardeningAndReturnItems: ReturnRequests.ItemsJson contains malformed JSON, invalid/missing OrderItemId references, or unmigrated items; aborting before dropping ItemsJson');
                END;
                INSERT INTO "__Wave4_MigrationGuard" ("Probe") VALUES (1);
                DROP TRIGGER IF EXISTS "__Wave4_MigrationGuard_ReturnItems";
                DROP TABLE IF EXISTS "__Wave4_MigrationGuard";
                """);

            migrationBuilder.DropColumn(
                name: "ItemsJson",
                table: "ReturnRequests");

            migrationBuilder.AddCheckConstraint(
                name: "CK_Reviews_Rating_Range",
                table: "Reviews",
                sql: "\"Rating\" >= 1 AND \"Rating\" <= 5");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ProductVariants_Price_NonNegative",
                table: "ProductVariants",
                sql: "\"Price\" >= 0");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ProductVariants_Stock_NonNegative",
                table: "ProductVariants",
                sql: "\"Stock\" >= 0");

            migrationBuilder.CreateIndex(
                name: "IX_Products_Brand",
                table: "Products",
                column: "Brand");

            migrationBuilder.CreateIndex(
                name: "IX_Products_CreatedDate",
                table: "Products",
                column: "CreatedDate");

            migrationBuilder.AddCheckConstraint(
                name: "CK_Products_Price_NonNegative",
                table: "Products",
                sql: "\"Price\" >= 0");

            migrationBuilder.AddCheckConstraint(
                name: "CK_Products_Stock_NonNegative",
                table: "Products",
                sql: "\"Stock\" >= 0");

            migrationBuilder.CreateIndex(
                name: "IX_Orders_OrderDate",
                table: "Orders",
                column: "OrderDate");

            migrationBuilder.CreateIndex(
                name: "IX_Orders_Status_OrderDate",
                table: "Orders",
                columns: new[] { "Status", "OrderDate" });

            migrationBuilder.CreateIndex(
                name: "IX_Orders_UserId_OrderDate",
                table: "Orders",
                columns: new[] { "UserId", "OrderDate" });

            migrationBuilder.AddCheckConstraint(
                name: "CK_OrderItems_Quantity_Positive",
                table: "OrderItems",
                sql: "\"Quantity\" > 0");

            migrationBuilder.AddCheckConstraint(
                name: "CK_OrderItems_ReturnedQuantity_Range",
                table: "OrderItems",
                sql: "\"ReturnedQuantity\" >= 0 AND \"ReturnedQuantity\" <= \"Quantity\"");

            migrationBuilder.AddCheckConstraint(
                name: "CK_AspNetUsers_Points_NonNegative",
                table: "AspNetUsers",
                sql: "\"MembershipPoints\" >= 0 AND \"PointsDebt\" >= 0");

            migrationBuilder.CreateIndex(
                name: "IX_ReturnRequestItems_OrderItemId",
                table: "ReturnRequestItems",
                column: "OrderItemId");

            migrationBuilder.CreateIndex(
                name: "IX_ReturnRequestItems_ReturnRequestId_OrderItemId",
                table: "ReturnRequestItems",
                columns: new[] { "ReturnRequestId", "OrderItemId" },
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_PointTransactions_AspNetUsers_UserId",
                table: "PointTransactions",
                column: "UserId",
                principalTable: "AspNetUsers",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_ReturnRequests_AspNetUsers_UserId",
                table: "ReturnRequests",
                column: "UserId",
                principalTable: "AspNetUsers",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_PointTransactions_AspNetUsers_UserId",
                table: "PointTransactions");

            migrationBuilder.DropForeignKey(
                name: "FK_ReturnRequests_AspNetUsers_UserId",
                table: "ReturnRequests");

            migrationBuilder.DropForeignKey(
                name: "FK_UserCartItems_ProductVariants_VariantId",
                table: "UserCartItems");

            // Restore legacy ReturnRequests.ItemsJson from ReturnRequestItems BEFORE dropping the table,
            // so rolling back never discards return line items.
            migrationBuilder.AddColumn<string>(
                name: "ItemsJson",
                table: "ReturnRequests",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.Sql("""
                UPDATE "ReturnRequests"
                SET "ItemsJson" = (
                    SELECT json_group_array(
                        json_object('OrderItemId', x."OrderItemId", 'Quantity', x."Quantity")
                    )
                    FROM (
                        SELECT "OrderItemId", "Quantity"
                        FROM "ReturnRequestItems"
                        WHERE "ReturnRequestId" = "ReturnRequests"."Id"
                        ORDER BY "OrderItemId", "Id"
                    ) AS x
                )
                WHERE EXISTS (
                    SELECT 1 FROM "ReturnRequestItems" i
                    WHERE i."ReturnRequestId" = "ReturnRequests"."Id"
                );
                """);

            migrationBuilder.DropTable(
                name: "ReturnRequestItems");

            migrationBuilder.DropIndex(
                name: "IX_UserCartItems_VariantId",
                table: "UserCartItems");

            migrationBuilder.DropIndex(
                name: "UX_UserCartItems_Cart_Product_NoVariant",
                table: "UserCartItems");

            migrationBuilder.DropIndex(
                name: "UX_UserCartItems_Cart_Product_Variant",
                table: "UserCartItems");

            migrationBuilder.DropCheckConstraint(
                name: "CK_Reviews_Rating_Range",
                table: "Reviews");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ProductVariants_Price_NonNegative",
                table: "ProductVariants");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ProductVariants_Stock_NonNegative",
                table: "ProductVariants");

            migrationBuilder.DropIndex(
                name: "IX_Products_Brand",
                table: "Products");

            migrationBuilder.DropIndex(
                name: "IX_Products_CreatedDate",
                table: "Products");

            migrationBuilder.DropCheckConstraint(
                name: "CK_Products_Price_NonNegative",
                table: "Products");

            migrationBuilder.DropCheckConstraint(
                name: "CK_Products_Stock_NonNegative",
                table: "Products");

            migrationBuilder.DropIndex(
                name: "IX_Orders_OrderDate",
                table: "Orders");

            migrationBuilder.DropIndex(
                name: "IX_Orders_Status_OrderDate",
                table: "Orders");

            migrationBuilder.DropIndex(
                name: "IX_Orders_UserId_OrderDate",
                table: "Orders");

            migrationBuilder.DropCheckConstraint(
                name: "CK_OrderItems_Quantity_Positive",
                table: "OrderItems");

            migrationBuilder.DropCheckConstraint(
                name: "CK_OrderItems_ReturnedQuantity_Range",
                table: "OrderItems");

            migrationBuilder.DropCheckConstraint(
                name: "CK_AspNetUsers_Points_NonNegative",
                table: "AspNetUsers");

            migrationBuilder.DropColumn(
                name: "CompletedAt",
                table: "ReturnRequests");

            migrationBuilder.DropColumn(
                name: "CompletedBy",
                table: "ReturnRequests");

            migrationBuilder.DropColumn(
                name: "RefundMethod",
                table: "ReturnRequests");

            migrationBuilder.DropColumn(
                name: "RefundTransactionRef",
                table: "ReturnRequests");

            migrationBuilder.DropColumn(
                name: "IsActive",
                table: "ProductVariants");

            migrationBuilder.DropColumn(
                name: "IsActive",
                table: "Products");

            migrationBuilder.DropColumn(
                name: "ProductName",
                table: "OrderItems");

            migrationBuilder.DropColumn(
                name: "Sku",
                table: "OrderItems");

            migrationBuilder.AlterColumn<int>(
                name: "VariantId",
                table: "UserCartItems",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0,
                oldClrType: typeof(int),
                oldType: "INTEGER",
                oldNullable: true);

            migrationBuilder.AlterColumn<string>(
                name: "Email",
                table: "Subscribers",
                type: "TEXT",
                maxLength: 200,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "TEXT",
                oldMaxLength: 200,
                oldCollation: "NOCASE");

            migrationBuilder.AlterColumn<string>(
                name: "SKU",
                table: "ProductVariants",
                type: "TEXT",
                maxLength: 50,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "TEXT",
                oldMaxLength: 50,
                oldCollation: "NOCASE");

            migrationBuilder.AlterColumn<string>(
                name: "Code",
                table: "Coupons",
                type: "TEXT",
                maxLength: 50,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "TEXT",
                oldMaxLength: 50,
                oldCollation: "NOCASE");

            migrationBuilder.CreateIndex(
                name: "IX_UserCartItems_UserCartId_ProductId_VariantId",
                table: "UserCartItems",
                columns: new[] { "UserCartId", "ProductId", "VariantId" },
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_PointTransactions_AspNetUsers_UserId",
                table: "PointTransactions",
                column: "UserId",
                principalTable: "AspNetUsers",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_ReturnRequests_AspNetUsers_UserId",
                table: "ReturnRequests",
                column: "UserId",
                principalTable: "AspNetUsers",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);
        }
    }
}
