using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TaiNgheVN.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class DropTextColorColumn : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.UpdateData(
                table: "Products",
                keyColumn: "Id",
                keyValue: 1,
                columns: new[] { "ConcurrencyStamp", "CreatedDate" },
                values: new object[] { "ae2846bd-0d11-45e8-9356-4c1e57659b18", new DateTime(2026, 2, 9, 15, 54, 16, 747, DateTimeKind.Utc).AddTicks(6484) });

            migrationBuilder.UpdateData(
                table: "Products",
                keyColumn: "Id",
                keyValue: 2,
                columns: new[] { "ConcurrencyStamp", "CreatedDate" },
                values: new object[] { "02bf2f4c-4dd5-4c42-86f4-447aa68b00cd", new DateTime(2026, 2, 9, 15, 54, 16, 747, DateTimeKind.Utc).AddTicks(6545) });

            migrationBuilder.UpdateData(
                table: "Products",
                keyColumn: "Id",
                keyValue: 3,
                columns: new[] { "ConcurrencyStamp", "CreatedDate" },
                values: new object[] { "cc78cf85-3292-4e4e-bd36-a12796237d10", new DateTime(2026, 2, 9, 15, 54, 16, 747, DateTimeKind.Utc).AddTicks(6560) });

            migrationBuilder.UpdateData(
                table: "Products",
                keyColumn: "Id",
                keyValue: 4,
                columns: new[] { "ConcurrencyStamp", "CreatedDate" },
                values: new object[] { "1955b115-473e-4c72-b72a-e22772bc8c7a", new DateTime(2026, 2, 9, 15, 54, 16, 747, DateTimeKind.Utc).AddTicks(6565) });

            migrationBuilder.UpdateData(
                table: "Products",
                keyColumn: "Id",
                keyValue: 5,
                columns: new[] { "ConcurrencyStamp", "CreatedDate" },
                values: new object[] { "a101e3f5-87a2-4ed5-8621-07d30fee8244", new DateTime(2026, 2, 9, 15, 54, 16, 747, DateTimeKind.Utc).AddTicks(6569) });

            migrationBuilder.UpdateData(
                table: "Products",
                keyColumn: "Id",
                keyValue: 6,
                columns: new[] { "ConcurrencyStamp", "CreatedDate" },
                values: new object[] { "acee67c2-9d64-4f3d-94fc-9b7d2c3a659c", new DateTime(2026, 2, 9, 15, 54, 16, 747, DateTimeKind.Utc).AddTicks(6572) });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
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
    }
}
