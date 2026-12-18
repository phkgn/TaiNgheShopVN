using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TaiNgheVN.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddChatMessageUserForeignKeys : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // ISSUE-MSG-011 data cleanup BEFORE adding the FKs (SQLite rebuild would reject
            // orphan references): drop legacy chat rows whose RoomId/SenderId no longer match
            // a real user or whose RoomId exceeds the 100-char column contract. Valid history
            // (including SenderName snapshots) is preserved.
            migrationBuilder.Sql("""
                DELETE FROM "ChatMessages"
                WHERE length("RoomId") > 100
                   OR NOT EXISTS (SELECT 1 FROM "AspNetUsers" u WHERE u."Id" = "ChatMessages"."RoomId")
                   OR NOT EXISTS (SELECT 1 FROM "AspNetUsers" u WHERE u."Id" = "ChatMessages"."SenderId");
                """);

            migrationBuilder.CreateIndex(
                name: "IX_ChatMessages_SenderId",
                table: "ChatMessages",
                column: "SenderId");

            migrationBuilder.AddForeignKey(
                name: "FK_ChatMessages_AspNetUsers_RoomId",
                table: "ChatMessages",
                column: "RoomId",
                principalTable: "AspNetUsers",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_ChatMessages_AspNetUsers_SenderId",
                table: "ChatMessages",
                column: "SenderId",
                principalTable: "AspNetUsers",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_ChatMessages_AspNetUsers_RoomId",
                table: "ChatMessages");

            migrationBuilder.DropForeignKey(
                name: "FK_ChatMessages_AspNetUsers_SenderId",
                table: "ChatMessages");

            migrationBuilder.DropIndex(
                name: "IX_ChatMessages_SenderId",
                table: "ChatMessages");
        }
    }
}
