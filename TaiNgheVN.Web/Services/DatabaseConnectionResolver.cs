using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;

namespace TaiNgheVN.Web.Services;

/// <summary>
/// Resolves application/DB paths deterministically so the SQLite database selected at
/// runtime never depends on the process current working directory (ISSUE-DB-010).
/// Relative SQLite Data Source values resolve against the source project directory
/// (when running a project build) or the application base directory (published build);
/// absolute paths and <c>:memory:</c> are preserved unchanged.
/// </summary>
public static class DatabaseConnectionResolver
{
    public static string ResolveApplicationRoot(string appBaseDirectory)
    {
        if (string.IsNullOrWhiteSpace(appBaseDirectory))
            throw new ArgumentException("Application base directory is required.", nameof(appBaseDirectory));

        var baseDirectory = Path.GetFullPath(appBaseDirectory);
        var current = new DirectoryInfo(baseDirectory);
        while (current is not null)
        {
            if (current.EnumerateFiles("*.csproj", SearchOption.TopDirectoryOnly).Any())
                return current.FullName;
            current = current.Parent;
        }

        return baseDirectory;
    }

    public static string ResolveSqliteConnectionString(string? connectionString, string appBaseDirectory)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException(
                "ConnectionStrings:DefaultConnection chưa được cấu hình. " +
                "Đặt ConnectionStrings__DefaultConnection hoặc ConnectionStrings:DefaultConnection trong appsettings.json.");
        }

        if (string.IsNullOrWhiteSpace(appBaseDirectory))
            throw new ArgumentException("Application base directory is required.", nameof(appBaseDirectory));

        SqliteConnectionStringBuilder builder;
        try
        {
            builder = new SqliteConnectionStringBuilder(connectionString);
        }
        catch (ArgumentException ex)
        {
            throw new InvalidOperationException(
                "ConnectionStrings:DefaultConnection không phải chuỗi kết nối SQLite hợp lệ.", ex);
        }

        if (string.IsNullOrWhiteSpace(builder.DataSource))
        {
            throw new InvalidOperationException(
                "ConnectionStrings:DefaultConnection phải chỉ định Data Source hợp lệ cho SQLite.");
        }

        if (!IsRelativeFilePath(builder.DataSource))
            return builder.ToString();

        var applicationRoot = ResolveApplicationRoot(appBaseDirectory);
        builder.DataSource = Path.GetFullPath(Path.Combine(applicationRoot, builder.DataSource));
        return builder.ToString();
    }

    /// <summary>
    /// Validates a SQL Server connection string without rewriting server/database values
    /// (SQL Server names are not file paths and must never be resolved against the app root).
    /// </summary>
    public static string ResolveSqlServerConnectionString(string? connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException(
                "ConnectionStrings:DefaultConnection chưa được cấu hình. " +
                "Đặt ConnectionStrings__DefaultConnection hoặc ConnectionStrings:DefaultConnection trong appsettings.json.");
        }

        SqlConnectionStringBuilder builder;
        try
        {
            builder = new SqlConnectionStringBuilder(connectionString);
        }
        catch (ArgumentException ex)
        {
            throw new InvalidOperationException(
                "ConnectionStrings:DefaultConnection không phải chuỗi kết nối SQL Server hợp lệ.", ex);
        }

        if (string.IsNullOrWhiteSpace(builder.DataSource))
        {
            throw new InvalidOperationException(
                "ConnectionStrings:DefaultConnection phải chỉ định Server/Data Source hợp lệ cho SQL Server.");
        }

        if (string.IsNullOrWhiteSpace(builder.InitialCatalog) && string.IsNullOrWhiteSpace(builder.AttachDBFilename))
        {
            throw new InvalidOperationException(
                "ConnectionStrings:DefaultConnection phải chỉ định Database/Initial Catalog hợp lệ cho SQL Server.");
        }

        return builder.ConnectionString;
    }

    private static bool IsRelativeFilePath(string dataSource)
    {
        if (string.Equals(dataSource, ":memory:", StringComparison.OrdinalIgnoreCase))
            return false;
        if (dataSource.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            return false;
        return !Path.IsPathRooted(dataSource);
    }
}
