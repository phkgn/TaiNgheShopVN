using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace TaiNgheVN.Infrastructure.Data;

/// <summary>
/// Enables EF Core design-time tooling (dotnet ef migrations) to run directly against
/// TaiNgheVN.Infrastructure without booting the ASP.NET Core host.
/// </summary>
public sealed class AppDbContextFactory : IDesignTimeDbContextFactory<AppDbContext>
{
    public AppDbContext CreateDbContext(string[] args)
    {
        var optionsBuilder = new DbContextOptionsBuilder<AppDbContext>();
        optionsBuilder.UseSqlite("Data Source=TaiNgheVN.db");
        return new AppDbContext(optionsBuilder.Options);
    }
}
