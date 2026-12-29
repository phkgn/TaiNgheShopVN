using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace TaiNgheVN.Infrastructure.Data;

/// <summary>
/// Enables EF Core design-time tooling (dotnet ef) to run directly against
/// TaiNgheVN.Infrastructure without booting the ASP.NET Core host.
/// </summary>
/// <remarks>
/// Provider selection:
/// <list type="bullet">
/// <item>Default (or <c>DatabaseProvider=Sqlite</c>): SQLite, connection from
/// <c>ConnectionStrings__DefaultConnection</c> or <c>Data Source=TaiNgheVN.db</c>.</item>
/// <item><c>DatabaseProvider=SqlServer</c>: SQL Server, connection from
/// <c>ConnectionStrings__DefaultConnection</c> or the local SQLEXPRESS default.</item>
/// </list>
/// WARNING: this factory returns the legacy <see cref="AppDbContext"/>, which owns the
/// existing SQLite migrations/snapshot. Do NOT run <c>dotnet ef migrations add</c> with
/// <c>--context AppDbContext</c> while <c>DatabaseProvider=SqlServer</c>; that would
/// scaffold SQL Server migrations against the old SQLite snapshot. Generate SQL Server
/// migrations with <c>--context SqlServerAppDbContext</c> (see
/// <see cref="SqlServerAppDbContextFactory"/>) instead.
/// </remarks>
public sealed class AppDbContextFactory : IDesignTimeDbContextFactory<AppDbContext>
{
    public const string DefaultSqliteConnectionString = "Data Source=TaiNgheVN.db";
    public const string ProviderEnvironmentVariable = "DatabaseProvider";

    public AppDbContext CreateDbContext(string[] args)
    {
        var provider = ResolveProvider();
        var optionsBuilder = new DbContextOptionsBuilder<AppDbContext>();

        if (string.Equals(provider, "SqlServer", StringComparison.OrdinalIgnoreCase))
        {
            optionsBuilder.UseSqlServer(SqlServerAppDbContextFactory.ResolveConnectionString());
        }
        else if (string.Equals(provider, "Sqlite", StringComparison.OrdinalIgnoreCase))
        {
            var configured = Environment.GetEnvironmentVariable(
                SqlServerAppDbContextFactory.ConnectionStringEnvironmentVariable);
            var connectionString = string.IsNullOrWhiteSpace(configured)
                ? DefaultSqliteConnectionString
                : configured.Trim();
            optionsBuilder.UseSqlite(connectionString);
        }
        else
        {
            throw new NotSupportedException(
                $"DatabaseProvider='{provider}' is not supported by {nameof(AppDbContextFactory)}. " +
                "Use 'Sqlite' (default) or 'SqlServer'. For SQL Server migrations use " +
                $"{nameof(SqlServerAppDbContextFactory)} / --context {nameof(SqlServerAppDbContext)}.");
        }

        return new AppDbContext(optionsBuilder.Options);
    }

    private static string ResolveProvider()
    {
        var configured = Environment.GetEnvironmentVariable(ProviderEnvironmentVariable);
        return string.IsNullOrWhiteSpace(configured) ? "Sqlite" : configured.Trim();
    }
}
