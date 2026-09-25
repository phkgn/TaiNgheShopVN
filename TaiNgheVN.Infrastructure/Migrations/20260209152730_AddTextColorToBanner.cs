using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TaiNgheVN.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddTextColorToBanner : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "TextColor",
                table: "Banners",
                type: "TEXT",
                maxLength: 7,
                nullable: false,
                defaultValue: "");

            migrationBuilder.UpdateData(
                table: "Banners",
                keyColumn: "Id",
                keyValue: 1,
                column: "TextColor",
                value: "#ffffff");

            migrationBuilder.UpdateData(
                table: "Banners",
                keyColumn: "Id",
                keyValue: 2,
                column: "TextColor",
                value: "#ffffff");

            migrationBuilder.UpdateData(
                table: "Banners",
                keyColumn: "Id",
                keyValue: 3,
                column: "TextColor",
                value: "#ffffff");

            migrationBuilder.UpdateData(
                table: "Products",
                keyColumn: "Id",
                keyValue: 1,
                columns: new[] { "ConcurrencyStamp", "CreatedDate" },
                values: new object[] { "82da248c-5e22-49e3-8ab1-fbfe7cf8cc3c", new DateTime(2026, 2, 9, 15, 27, 28, 760, DateTimeKind.Utc).AddTicks(2492) });

            migrationBuilder.UpdateData(
                table: "Products",
                keyColumn: "Id",
                keyValue: 2,
                columns: new[] { "ConcurrencyStamp", "CreatedDate" },
                values: new object[] { "5da5064f-6234-4c8c-ad16-e1f948a17f4d", new DateTime(2026, 2, 9, 15, 27, 28, 760, DateTimeKind.Utc).AddTicks(2510) });

            migrationBuilder.UpdateData(
                table: "Products",
                keyColumn: "Id",
                keyValue: 3,
                columns: new[] { "ConcurrencyStamp", "CreatedDate" },
                values: new object[] { "87ff7b6f-fbe6-4468-8bdd-fc9b73664ade", new DateTime(2026, 2, 9, 15, 27, 28, 760, DateTimeKind.Utc).AddTicks(2524) });

            migrationBuilder.UpdateData(
                table: "Products",
                keyColumn: "Id",
                keyValue: 4,
                columns: new[] { "ConcurrencyStamp", "CreatedDate" },
                values: new object[] { "13ab51e0-9029-4426-9bac-605f39bfb2cf", new DateTime(2026, 2, 9, 15, 27, 28, 760, DateTimeKind.Utc).AddTicks(2527) });

            migrationBuilder.UpdateData(
                table: "Products",
                keyColumn: "Id",
                keyValue: 5,
                columns: new[] { "ConcurrencyStamp", "CreatedDate" },
                values: new object[] { "dfd248bf-9f0c-4cf0-a9c4-660013487f33", new DateTime(2026, 2, 9, 15, 27, 28, 760, DateTimeKind.Utc).AddTicks(2594) });

            migrationBuilder.UpdateData(
                table: "Products",
                keyColumn: "Id",
                keyValue: 6,
                columns: new[] { "ConcurrencyStamp", "CreatedDate" },
                values: new object[] { "afda6681-327e-4f61-bad0-073866f19ebc", new DateTime(2026, 2, 9, 15, 27, 28, 760, DateTimeKind.Utc).AddTicks(2598) });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "TextColor",
                table: "Banners");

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
    }
}
