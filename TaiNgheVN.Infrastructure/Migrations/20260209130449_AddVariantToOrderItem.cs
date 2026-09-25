using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TaiNgheVN.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddVariantToOrderItem : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "VariantId",
                table: "OrderItems",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "VariantInfo",
                table: "OrderItems",
                type: "TEXT",
                nullable: true);

            migrationBuilder.UpdateData(
                table: "Products",
                keyColumn: "Id",
                keyValue: 1,
                columns: new[] { "ConcurrencyStamp", "CreatedDate" },
                values: new object[] { "76181384-4966-48c4-8be2-d4324dd9f5d2", new DateTime(2026, 2, 9, 13, 4, 48, 257, DateTimeKind.Utc).AddTicks(8759) });

            migrationBuilder.UpdateData(
                table: "Products",
                keyColumn: "Id",
                keyValue: 2,
                columns: new[] { "ConcurrencyStamp", "CreatedDate" },
                values: new object[] { "6fc0b75a-ecd1-4a69-b275-0579d4175d28", new DateTime(2026, 2, 9, 13, 4, 48, 257, DateTimeKind.Utc).AddTicks(8782) });

            migrationBuilder.UpdateData(
                table: "Products",
                keyColumn: "Id",
                keyValue: 3,
                columns: new[] { "ConcurrencyStamp", "CreatedDate" },
                values: new object[] { "cdfb46e0-28cc-492a-b49f-8c0360ec5825", new DateTime(2026, 2, 9, 13, 4, 48, 257, DateTimeKind.Utc).AddTicks(8806) });

            migrationBuilder.UpdateData(
                table: "Products",
                keyColumn: "Id",
                keyValue: 4,
                columns: new[] { "ConcurrencyStamp", "CreatedDate" },
                values: new object[] { "44b33184-77c0-4452-9138-95c8a12364fd", new DateTime(2026, 2, 9, 13, 4, 48, 257, DateTimeKind.Utc).AddTicks(8809) });

            migrationBuilder.UpdateData(
                table: "Products",
                keyColumn: "Id",
                keyValue: 5,
                columns: new[] { "ConcurrencyStamp", "CreatedDate" },
                values: new object[] { "2519140d-e4ba-4f10-b3d3-1164efc92ba4", new DateTime(2026, 2, 9, 13, 4, 48, 257, DateTimeKind.Utc).AddTicks(8813) });

            migrationBuilder.UpdateData(
                table: "Products",
                keyColumn: "Id",
                keyValue: 6,
                columns: new[] { "ConcurrencyStamp", "CreatedDate" },
                values: new object[] { "98837e24-a6e3-4a5d-8860-54e9b50328d4", new DateTime(2026, 2, 9, 13, 4, 48, 257, DateTimeKind.Utc).AddTicks(8816) });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "VariantId",
                table: "OrderItems");

            migrationBuilder.DropColumn(
                name: "VariantInfo",
                table: "OrderItems");

            migrationBuilder.UpdateData(
                table: "Products",
                keyColumn: "Id",
                keyValue: 1,
                columns: new[] { "ConcurrencyStamp", "CreatedDate" },
                values: new object[] { "04ce8cf2-99ec-412d-b436-7eff1c85cad9", new DateTime(2026, 2, 8, 20, 9, 51, 475, DateTimeKind.Utc).AddTicks(2836) });

            migrationBuilder.UpdateData(
                table: "Products",
                keyColumn: "Id",
                keyValue: 2,
                columns: new[] { "ConcurrencyStamp", "CreatedDate" },
                values: new object[] { "bc0f19ce-4bae-44e3-9aac-c1a51ffcc619", new DateTime(2026, 2, 8, 20, 9, 51, 475, DateTimeKind.Utc).AddTicks(2856) });

            migrationBuilder.UpdateData(
                table: "Products",
                keyColumn: "Id",
                keyValue: 3,
                columns: new[] { "ConcurrencyStamp", "CreatedDate" },
                values: new object[] { "b980ce84-4c39-40b8-b5d5-7d7119598f0d", new DateTime(2026, 2, 8, 20, 9, 51, 475, DateTimeKind.Utc).AddTicks(2867) });

            migrationBuilder.UpdateData(
                table: "Products",
                keyColumn: "Id",
                keyValue: 4,
                columns: new[] { "ConcurrencyStamp", "CreatedDate" },
                values: new object[] { "fb051efb-5206-4dd1-a742-39b1e65cbe24", new DateTime(2026, 2, 8, 20, 9, 51, 475, DateTimeKind.Utc).AddTicks(2871) });

            migrationBuilder.UpdateData(
                table: "Products",
                keyColumn: "Id",
                keyValue: 5,
                columns: new[] { "ConcurrencyStamp", "CreatedDate" },
                values: new object[] { "adcd2c88-8085-4f30-b52e-b6b86f1d8184", new DateTime(2026, 2, 8, 20, 9, 51, 475, DateTimeKind.Utc).AddTicks(2875) });

            migrationBuilder.UpdateData(
                table: "Products",
                keyColumn: "Id",
                keyValue: 6,
                columns: new[] { "ConcurrencyStamp", "CreatedDate" },
                values: new object[] { "85c927d9-fc1d-4eea-8505-29afd1a1d273", new DateTime(2026, 2, 8, 20, 9, 51, 475, DateTimeKind.Utc).AddTicks(2878) });
        }
    }
}
