using Microsoft.EntityFrameworkCore;

namespace TaiNgheVN.Infrastructure.Data;

/// <summary>
/// SQL Server-bound <see cref="AppDbContext"/> used to own a dedicated SQL Server
/// migrations/snapshot set in the same assembly without touching the legacy SQLite
/// migrations tied to <see cref="AppDbContext"/>.
/// </summary>
/// <remarks>
/// The EF model is identical to <see cref="AppDbContext"/> except for provider-specific
/// configuration branched inside <see cref="AppDbContext.OnModelCreating"/> based on
/// <c>Database.IsSqlite()</c>/<c>Database.IsSqlServer()</c>.
/// </remarks>
public class SqlServerAppDbContext : AppDbContext
{
    public SqlServerAppDbContext(DbContextOptions<SqlServerAppDbContext> options)
        : base(options)
    {
    }
}
