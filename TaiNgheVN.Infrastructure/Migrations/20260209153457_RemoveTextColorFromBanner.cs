using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TaiNgheVN.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class RemoveTextColorFromBanner : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "TextColor",
                table: "Banners");

            migrationBuilder.UpdateData(
                table: "Products",
                keyColumn: "Id",
                keyValue: 1,
                columns: new[] { "ConcurrencyStamp", "CreatedDate" },
                values: new object[] { "e616384f-2e02-4070-9642-8cf970b9c78e", new DateTime(2026, 2, 9, 15, 34, 56, 546, DateTimeKind.Utc).AddTicks(8923) });

            migrationBuilder.UpdateData(
                table: "Products",
                keyColumn: "Id",
                keyValue: 2,
                columns: new[] { "ConcurrencyStamp", "CreatedDate" },
                values: new object[] { "4aa455a5-7a07-4ddb-ae1b-2c64bae2436b", new DateTime(2026, 2, 9, 15, 34, 56, 546, DateTimeKind.Utc).AddTicks(8938) });

            migrationBuilder.UpdateData(
                table: "Products",
                keyColumn: "Id",
                keyValue: 3,
                columns: new[] { "ConcurrencyStamp", "CreatedDate" },
                values: new object[] { "79774c7b-e145-4a64-b097-32dcd3fea66a", new DateTime(2026, 2, 9, 15, 34, 56, 546, DateTimeKind.Utc).AddTicks(8952) });

            migrationBuilder.UpdateData(
                table: "Products",
                keyColumn: "Id",
                keyValue: 4,
                columns: new[] { "ConcurrencyStamp", "CreatedDate" },
                values: new object[] { "63fa448c-d423-4c23-bef3-9e631a0a8e56", new DateTime(2026, 2, 9, 15, 34, 56, 546, DateTimeKind.Utc).AddTicks(8956) });

            migrationBuilder.UpdateData(
                table: "Products",
                keyColumn: "Id",
                keyValue: 5,
                columns: new[] { "ConcurrencyStamp", "CreatedDate" },
                values: new object[] { "78200866-8a9a-469e-8f0f-b3ceb3ee560f", new DateTime(2026, 2, 9, 15, 34, 56, 546, DateTimeKind.Utc).AddTicks(8960) });

            migrationBuilder.UpdateData(
                table: "Products",
                keyColumn: "Id",
                keyValue: 6,
                columns: new[] { "ConcurrencyStamp", "CreatedDate" },
                values: new object[] { "a0e3e12e-53f8-4fe5-878b-990a364e88c1", new DateTime(2026, 2, 9, 15, 34, 56, 546, DateTimeKind.Utc).AddTicks(8963) });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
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
    }
}
