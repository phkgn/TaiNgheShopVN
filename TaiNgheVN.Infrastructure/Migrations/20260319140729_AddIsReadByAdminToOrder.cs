using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TaiNgheVN.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddIsReadByAdminToOrder : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "IsReadByAdmin",
                table: "Orders",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.UpdateData(
                table: "Products",
                keyColumn: "Id",
                keyValue: 1,
                columns: new[] { "ConcurrencyStamp", "CreatedDate" },
                values: new object[] { "52435951-b9c2-4adc-892d-a8495ee9c17d", new DateTime(2026, 3, 19, 14, 7, 28, 867, DateTimeKind.Utc).AddTicks(5747) });

            migrationBuilder.UpdateData(
                table: "Products",
                keyColumn: "Id",
                keyValue: 2,
                columns: new[] { "ConcurrencyStamp", "CreatedDate" },
                values: new object[] { "83ab2f76-71c5-46e7-88d2-dddfee763dc6", new DateTime(2026, 3, 19, 14, 7, 28, 867, DateTimeKind.Utc).AddTicks(5760) });

            migrationBuilder.UpdateData(
                table: "Products",
                keyColumn: "Id",
                keyValue: 3,
                columns: new[] { "ConcurrencyStamp", "CreatedDate" },
                values: new object[] { "2cf0b8d3-ddbe-45ca-a477-9a769a749fc1", new DateTime(2026, 3, 19, 14, 7, 28, 867, DateTimeKind.Utc).AddTicks(5773) });

            migrationBuilder.UpdateData(
                table: "Products",
                keyColumn: "Id",
                keyValue: 4,
                columns: new[] { "ConcurrencyStamp", "CreatedDate" },
                values: new object[] { "ad93e40d-b9ac-4ec5-a4cf-bcbfa92b8377", new DateTime(2026, 3, 19, 14, 7, 28, 867, DateTimeKind.Utc).AddTicks(5777) });

            migrationBuilder.UpdateData(
                table: "Products",
                keyColumn: "Id",
                keyValue: 5,
                columns: new[] { "ConcurrencyStamp", "CreatedDate" },
                values: new object[] { "88e09693-c4a6-42c2-a735-502e1170a728", new DateTime(2026, 3, 19, 14, 7, 28, 867, DateTimeKind.Utc).AddTicks(5780) });

            migrationBuilder.UpdateData(
                table: "Products",
                keyColumn: "Id",
                keyValue: 6,
                columns: new[] { "ConcurrencyStamp", "CreatedDate" },
                values: new object[] { "109b7ed6-4af2-402c-bc5f-20c5c5477e04", new DateTime(2026, 3, 19, 14, 7, 28, 867, DateTimeKind.Utc).AddTicks(5784) });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "IsReadByAdmin",
                table: "Orders");

            migrationBuilder.UpdateData(
                table: "Products",
                keyColumn: "Id",
                keyValue: 1,
                columns: new[] { "ConcurrencyStamp", "CreatedDate" },
                values: new object[] { "a4462e32-506d-4b89-b489-2558d0089142", new DateTime(2026, 2, 9, 16, 24, 0, 276, DateTimeKind.Utc).AddTicks(9090) });

            migrationBuilder.UpdateData(
                table: "Products",
                keyColumn: "Id",
                keyValue: 2,
                columns: new[] { "ConcurrencyStamp", "CreatedDate" },
                values: new object[] { "918ac2a4-ebee-46e1-87b8-7af9ac452d54", new DateTime(2026, 2, 9, 16, 24, 0, 276, DateTimeKind.Utc).AddTicks(9179) });

            migrationBuilder.UpdateData(
                table: "Products",
                keyColumn: "Id",
                keyValue: 3,
                columns: new[] { "ConcurrencyStamp", "CreatedDate" },
                values: new object[] { "b556365b-ca77-443c-847b-a942b3f8dff6", new DateTime(2026, 2, 9, 16, 24, 0, 276, DateTimeKind.Utc).AddTicks(9197) });

            migrationBuilder.UpdateData(
                table: "Products",
                keyColumn: "Id",
                keyValue: 4,
                columns: new[] { "ConcurrencyStamp", "CreatedDate" },
                values: new object[] { "63a0b19b-aa44-4a21-8648-552f731675b1", new DateTime(2026, 2, 9, 16, 24, 0, 276, DateTimeKind.Utc).AddTicks(9200) });

            migrationBuilder.UpdateData(
                table: "Products",
                keyColumn: "Id",
                keyValue: 5,
                columns: new[] { "ConcurrencyStamp", "CreatedDate" },
                values: new object[] { "7b259cae-5a91-452f-a3b8-74de83837da7", new DateTime(2026, 2, 9, 16, 24, 0, 276, DateTimeKind.Utc).AddTicks(9204) });

            migrationBuilder.UpdateData(
                table: "Products",
                keyColumn: "Id",
                keyValue: 6,
                columns: new[] { "ConcurrencyStamp", "CreatedDate" },
                values: new object[] { "526b57cd-0f7e-4f2b-b63d-8d7e49686079", new DateTime(2026, 2, 9, 16, 24, 0, 276, DateTimeKind.Utc).AddTicks(9207) });
        }
    }
}
