using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TaiNgheVN.Infrastructure.Migrations.SqlServer
{
    /// <inheritdoc />
    public partial class AddVectorSyncOutbox : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "VectorSyncCheckpoints",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    Name = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    StartedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    CompletedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_VectorSyncCheckpoints", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "VectorSyncOutbox",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    EntityType = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                    EntityId = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    Action = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                    ContentHash = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    MetadataHash = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    OccurredAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    Status = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                    RetryCount = table.Column<int>(type: "int", nullable: false, defaultValue: 0),
                    LockedUntilUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    NextRetryAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    LastError = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_VectorSyncOutbox", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_VectorSyncCheckpoints_Name",
                table: "VectorSyncCheckpoints",
                column: "Name",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_VectorSyncOutbox_EntityType_EntityId_OccurredAtUtc",
                table: "VectorSyncOutbox",
                columns: new[] { "EntityType", "EntityId", "OccurredAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_VectorSyncOutbox_Status_NextRetryAtUtc_OccurredAtUtc",
                table: "VectorSyncOutbox",
                columns: new[] { "Status", "NextRetryAtUtc", "OccurredAtUtc" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "VectorSyncCheckpoints");

            migrationBuilder.DropTable(
                name: "VectorSyncOutbox");
        }
    }
}
