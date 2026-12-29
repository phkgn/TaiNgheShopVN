using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace TaiNgheVN.Infrastructure.Data;

/// <summary>
/// Design-time factory for SQL Server migrations. Use this context (and NOT
/// <see cref="AppDbContext"/>) when scaffolding the SQL Server migration set:
/// <code>
/// dotnet ef migrations add InitialSqlServer `
///   --project TaiNgheVN.Infrastructure `
///   --startup-project TaiNgheVN.Web `
///   --context SqlServerAppDbContext `
///   --output-dir Migrations/SqlServer
/// </code>
/// Connection string defaults to local SQLEXPRESS and can be overridden with the
/// <c>ConnectionStrings__DefaultConnection</c> environment variable.
/// </summary>
public sealed class SqlServerAppDbContextFactory : IDesignTimeDbContextFactory<SqlServerAppDbContext>
{
    public const string DefaultConnectionString =
        @"Server=.\SQLEXPRESS;Database=TaiNgheVN;Trusted_Connection=True;TrustServerCertificate=True;MultipleActiveResultSets=True";

    public const string ConnectionStringEnvironmentVariable = "ConnectionStrings__DefaultConnection";

    /// <summary>
    /// Returns the SQL Server connection string from <c>ConnectionStrings__DefaultConnection</c>
    /// when set, otherwise the local SQLEXPRESS default.
    /// </summary>
    public static string ResolveConnectionString()
    {
        var configured = Environment.GetEnvironmentVariable(ConnectionStringEnvironmentVariable);
        return string.IsNullOrWhiteSpace(configured)
            ? DefaultConnectionString
            : configured.Trim();
    }

    public SqlServerAppDbContext CreateDbContext(string[] args)
    {
        var provider = Environment.GetEnvironmentVariable(AppDbContextFactory.ProviderEnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(provider)
            && !string.Equals(provider.Trim(), "SqlServer", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"{nameof(SqlServerAppDbContextFactory)} always targets SqlServer, but " +
                $"{AppDbContextFactory.ProviderEnvironmentVariable}='{provider}' was set. " +
                "Unset it or set it to 'SqlServer' when working with SQL Server migrations.");
        }

        var optionsBuilder = new DbContextOptionsBuilder<SqlServerAppDbContext>();
        optionsBuilder.UseSqlServer(ResolveConnectionString());
        return new SqlServerAppDbContext(optionsBuilder.Options);
    }
}
