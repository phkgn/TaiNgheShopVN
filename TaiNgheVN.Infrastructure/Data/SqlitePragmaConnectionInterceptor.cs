using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace TaiNgheVN.Infrastructure.Data;

/// <summary>
/// Applies per-connection SQLite PRAGMAs every time a connection is opened.
/// Unlike journal_mode=WAL (persisted in the DB header), busy_timeout, synchronous,
/// foreign_keys, and temp_store are session-scoped and must be set on every connection.
/// </summary>
public sealed class SqlitePragmaConnectionInterceptor : DbConnectionInterceptor
{
    private const string PragmaSql =
        "PRAGMA busy_timeout=5000; PRAGMA synchronous=NORMAL; PRAGMA foreign_keys=ON; PRAGMA temp_store=MEMORY;";

    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = PragmaSql;
        cmd.ExecuteNonQuery();
    }

    public override async Task ConnectionOpenedAsync(
        DbConnection connection,
        ConnectionEndEventData eventData,
        CancellationToken cancellationToken = default)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = PragmaSql;
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }
}
