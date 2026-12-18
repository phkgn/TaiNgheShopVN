using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TaiNgheVN.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class MakeVariantIdsNullable : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<int>(
                name: "VariantId",
                table: "PurchaseOrderItems",
                type: "INTEGER",
                nullable: true,
                oldClrType: typeof(int),
                oldType: "INTEGER");

            migrationBuilder.AlterColumn<int>(
                name: "VariantId",
                table: "OrderItems",
                type: "INTEGER",
                nullable: true,
                oldClrType: typeof(int),
                oldType: "INTEGER");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Restore legacy sentinel 0 before making VariantId non-nullable again.
            migrationBuilder.Sql("""
                UPDATE "OrderItems" SET "VariantId" = 0 WHERE "VariantId" IS NULL;
                """);
            migrationBuilder.Sql("""
                UPDATE "PurchaseOrderItems" SET "VariantId" = 0 WHERE "VariantId" IS NULL;
                """);

            migrationBuilder.AlterColumn<int>(
                name: "VariantId",
                table: "PurchaseOrderItems",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0,
                oldClrType: typeof(int),
                oldType: "INTEGER",
                oldNullable: true);

            migrationBuilder.AlterColumn<int>(
                name: "VariantId",
                table: "OrderItems",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0,
                oldClrType: typeof(int),
                oldType: "INTEGER",
                oldNullable: true);
        }
    }
}
