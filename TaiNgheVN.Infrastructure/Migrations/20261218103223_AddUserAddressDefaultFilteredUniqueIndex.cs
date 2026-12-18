using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TaiNgheVN.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddUserAddressDefaultFilteredUniqueIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // ISSUE-DB-015 data cleanup BEFORE adding the filtered unique index: legacy
            // read-then-write code could leave multiple defaults per user. Keep the
            // deterministic smallest Id default and clear the rest (no rows deleted).
            migrationBuilder.Sql("""
                UPDATE "UserAddresses"
                SET "IsDefault" = 0
                WHERE "IsDefault" = 1
                  AND "Id" NOT IN (
                      SELECT MIN("Id") FROM "UserAddresses"
                      WHERE "IsDefault" = 1
                      GROUP BY "UserId"
                  );
                """);

            // Users that have addresses but zero defaults get their smallest Id promoted
            // so the app invariant (>= 1 default whenever an address exists) holds at migration time.
            migrationBuilder.Sql("""
                UPDATE "UserAddresses"
                SET "IsDefault" = 1
                WHERE "Id" IN (
                    SELECT MIN("Id") FROM "UserAddresses" GROUP BY "UserId"
                )
                  AND "UserId" IN (
                      SELECT "UserId" FROM "UserAddresses"
                      GROUP BY "UserId"
                      HAVING SUM(CASE WHEN "IsDefault" = 1 THEN 1 ELSE 0 END) = 0
                  );
                """);

            migrationBuilder.CreateIndex(
                name: "UX_UserAddresses_UserId_Default",
                table: "UserAddresses",
                column: "UserId",
                unique: true,
                filter: "\"IsDefault\" = 1");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "UX_UserAddresses_UserId_Default",
                table: "UserAddresses");
        }
    }
}
