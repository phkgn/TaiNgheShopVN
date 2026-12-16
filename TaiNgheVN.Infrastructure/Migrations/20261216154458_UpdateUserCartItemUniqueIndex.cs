using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TaiNgheVN.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class UpdateUserCartItemUniqueIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_UserCartItems_UserCartId_ProductId",
                table: "UserCartItems");

            migrationBuilder.UpdateData(
                table: "Products",
                keyColumn: "Id",
                keyValue: 1,
                columns: new[] { "ConcurrencyStamp", "CreatedDate" },
                values: new object[] { "dddff6fa-b68e-4ddc-8446-b5e0e1b3314a", new DateTime(2026, 12, 16, 15, 44, 56, 618, DateTimeKind.Utc).AddTicks(3788) });

            migrationBuilder.UpdateData(
                table: "Products",
                keyColumn: "Id",
                keyValue: 2,
                columns: new[] { "ConcurrencyStamp", "CreatedDate" },
                values: new object[] { "1ad83bd4-6066-4922-8318-a17945d562e4", new DateTime(2026, 12, 16, 15, 44, 56, 618, DateTimeKind.Utc).AddTicks(3803) });

            migrationBuilder.UpdateData(
                table: "Products",
                keyColumn: "Id",
                keyValue: 3,
                columns: new[] { "ConcurrencyStamp", "CreatedDate" },
                values: new object[] { "5ec2a85a-5c7d-48c5-b809-eddb3cc58b02", new DateTime(2026, 12, 16, 15, 44, 56, 618, DateTimeKind.Utc).AddTicks(3822) });

            migrationBuilder.UpdateData(
                table: "Products",
                keyColumn: "Id",
                keyValue: 4,
                columns: new[] { "ConcurrencyStamp", "CreatedDate" },
                values: new object[] { "d6fd5f48-1714-4d37-9ad9-60e6c7dc989c", new DateTime(2026, 12, 16, 15, 44, 56, 618, DateTimeKind.Utc).AddTicks(3825) });

            migrationBuilder.UpdateData(
                table: "Products",
                keyColumn: "Id",
                keyValue: 5,
                columns: new[] { "ConcurrencyStamp", "CreatedDate" },
                values: new object[] { "3d872b70-8115-409a-bd07-73e485923794", new DateTime(2026, 12, 16, 15, 44, 56, 618, DateTimeKind.Utc).AddTicks(3828) });

            migrationBuilder.UpdateData(
                table: "Products",
                keyColumn: "Id",
                keyValue: 6,
                columns: new[] { "ConcurrencyStamp", "CreatedDate" },
                values: new object[] { "d54b15da-2666-41e1-9514-fe00f0df87de", new DateTime(2026, 12, 16, 15, 44, 56, 618, DateTimeKind.Utc).AddTicks(3831) });

            migrationBuilder.CreateIndex(
                name: "IX_UserCartItems_UserCartId_ProductId_VariantId",
                table: "UserCartItems",
                columns: new[] { "UserCartId", "ProductId", "VariantId" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_UserCartItems_UserCartId_ProductId_VariantId",
                table: "UserCartItems");

            migrationBuilder.UpdateData(
                table: "Products",
                keyColumn: "Id",
                keyValue: 1,
                columns: new[] { "ConcurrencyStamp", "CreatedDate" },
                values: new object[] { "61ffbdff-b3b4-4bd7-b76f-b6422fff7bd4", new DateTime(2026, 10, 27, 8, 44, 34, 321, DateTimeKind.Utc).AddTicks(9893) });

            migrationBuilder.UpdateData(
                table: "Products",
                keyColumn: "Id",
                keyValue: 2,
                columns: new[] { "ConcurrencyStamp", "CreatedDate" },
                values: new object[] { "db9a7d08-1d90-4c54-9eea-e94d372c97a6", new DateTime(2026, 10, 27, 8, 44, 34, 321, DateTimeKind.Utc).AddTicks(9933) });

            migrationBuilder.UpdateData(
                table: "Products",
                keyColumn: "Id",
                keyValue: 3,
                columns: new[] { "ConcurrencyStamp", "CreatedDate" },
                values: new object[] { "863305f0-ec94-4440-bda9-81e0e434bdc6", new DateTime(2026, 10, 27, 8, 44, 34, 321, DateTimeKind.Utc).AddTicks(9949) });

            migrationBuilder.UpdateData(
                table: "Products",
                keyColumn: "Id",
                keyValue: 4,
                columns: new[] { "ConcurrencyStamp", "CreatedDate" },
                values: new object[] { "d5f0ba18-aac8-425f-afd5-983806fe3dc3", new DateTime(2026, 10, 27, 8, 44, 34, 321, DateTimeKind.Utc).AddTicks(9952) });

            migrationBuilder.UpdateData(
                table: "Products",
                keyColumn: "Id",
                keyValue: 5,
                columns: new[] { "ConcurrencyStamp", "CreatedDate" },
                values: new object[] { "7ec94185-d7a7-4ff3-a5f9-952d995affd0", new DateTime(2026, 10, 27, 8, 44, 34, 321, DateTimeKind.Utc).AddTicks(9955) });

            migrationBuilder.UpdateData(
                table: "Products",
                keyColumn: "Id",
                keyValue: 6,
                columns: new[] { "ConcurrencyStamp", "CreatedDate" },
                values: new object[] { "90cf4fb1-d948-4538-a3a6-e3ae7c0e7d59", new DateTime(2026, 10, 27, 8, 44, 34, 321, DateTimeKind.Utc).AddTicks(9958) });

            migrationBuilder.CreateIndex(
                name: "IX_UserCartItems_UserCartId_ProductId",
                table: "UserCartItems",
                columns: new[] { "UserCartId", "ProductId" },
                unique: true);
        }
    }
}
