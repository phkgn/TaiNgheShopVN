using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TaiNgheVN.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddOrderPaymentExpiresAtUtc : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "PaymentExpiresAtUtc",
                table: "Orders",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Orders_Status_PaymentExpiresAtUtc",
                table: "Orders",
                columns: new[] { "Status", "PaymentExpiresAtUtc" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Orders_Status_PaymentExpiresAtUtc",
                table: "Orders");

            migrationBuilder.DropColumn(
                name: "PaymentExpiresAtUtc",
                table: "Orders");
        }
    }
}
