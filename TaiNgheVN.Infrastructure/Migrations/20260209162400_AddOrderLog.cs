using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TaiNgheVN.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddOrderLog : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "OrderLogs",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    OrderId = table.Column<int>(type: "INTEGER", nullable: false),
                    Timestamp = table.Column<DateTime>(type: "TEXT", nullable: false),
                    PerformedBy = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    UserId = table.Column<string>(type: "TEXT", nullable: true),
                    OldStatus = table.Column<string>(type: "TEXT", maxLength: 20, nullable: true),
                    NewStatus = table.Column<string>(type: "TEXT", maxLength: 20, nullable: false),
                    Note = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OrderLogs", x => x.Id);
                    table.ForeignKey(
                        name: "FK_OrderLogs_Orders_OrderId",
                        column: x => x.OrderId,
                        principalTable: "Orders",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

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

            migrationBuilder.CreateIndex(
                name: "IX_OrderLogs_OrderId",
                table: "OrderLogs",
                column: "OrderId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "OrderLogs");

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
    }
}
