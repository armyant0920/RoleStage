using Microsoft.EntityFrameworkCore;

namespace RoleStage.Data.SqlServer;

/// <summary>一個資料表占用的空間（含索引）與筆數。</summary>
public sealed record TableSize(string Name, long Bytes, long Rows);

/// <summary>
/// 資料庫的大小。DataFileBytes：資料檔的大小（含還沒用到的預留空間，SQL Server Express／LocalDB 的 10 GB 上限算這個）；
/// UsedBytes：資料實際占用；LogBytes：交易記錄檔；Express：是不是 Express 版（含 LocalDB）。
/// </summary>
public sealed record DatabaseSize(string Name, long DataFileBytes, long UsedBytes, long LogBytes, bool Express, IReadOnlyList<TableSize> Tables)
{
    /// <summary>Express 版每個資料庫的資料檔上限。</summary>
    public const long ExpressLimit = 10L * 1024 * 1024 * 1024;
}

/// <summary>SQL Server 專屬的維護：查詢大小、備份到指定的檔案。</summary>
public static class SqlServerMaintenance
{
    private sealed record Num(long Value);

    public static async Task<DatabaseSize> SizeAsync(RoleStageDb db, CancellationToken ct = default)
    {
        var data = (await db.Database.SqlQueryRaw<Num>("SELECT CAST(ISNULL(SUM(CAST(size AS bigint)), 0) * 8192 AS bigint) AS Value FROM sys.database_files WHERE type = 0").ToListAsync(ct)).Single().Value;
        var log = (await db.Database.SqlQueryRaw<Num>("SELECT CAST(ISNULL(SUM(CAST(size AS bigint)), 0) * 8192 AS bigint) AS Value FROM sys.database_files WHERE type = 1").ToListAsync(ct)).Single().Value;
        var used = (await db.Database.SqlQueryRaw<Num>("SELECT CAST(ISNULL(SUM(reserved_page_count), 0) * 8192 AS bigint) AS Value FROM sys.dm_db_partition_stats").ToListAsync(ct)).Single().Value;
        var edition = (await db.Database.SqlQueryRaw<Num>("SELECT CAST(SERVERPROPERTY('EngineEdition') AS bigint) AS Value").ToListAsync(ct)).Single().Value;
        var tables = await db.Database.SqlQueryRaw<TableSize>(
            "SELECT t.name AS Name, CAST(SUM(p.reserved_page_count) * 8192 AS bigint) AS Bytes, " +
            "CAST(SUM(CASE WHEN p.index_id IN (0, 1) THEN p.row_count ELSE 0 END) AS bigint) AS Rows " +
            "FROM sys.dm_db_partition_stats p JOIN sys.tables t ON p.object_id = t.object_id " +
            "WHERE t.name <> '__EFMigrationsHistory' GROUP BY t.name").ToListAsync(ct);
        return new DatabaseSize(db.Database.GetDbConnection().Database, data, used, log, edition == 4, tables.OrderByDescending(t => t.Bytes).ToList());
    }

    /// <summary>
    /// 完整備份到 path（SQL Server 那台電腦上的路徑；LocalDB 就是這台電腦）。COPY_ONLY：不影響其他備份的順序。
    /// </summary>
    public static async Task BackupAsync(RoleStageDb db, string path, CancellationToken ct = default)
    {
        var name = db.Database.GetDbConnection().Database;
        var old = db.Database.GetCommandTimeout();
        db.Database.SetCommandTimeout(TimeSpan.FromMinutes(30));
        try
        {
            await db.Database.ExecuteSqlRawAsync("BACKUP DATABASE @p0 TO DISK = @p1 WITH COPY_ONLY, INIT, NAME = N'RoleStage'",
                [new Microsoft.Data.SqlClient.SqlParameter("@p0", name), new Microsoft.Data.SqlClient.SqlParameter("@p1", path)], ct);
        }
        finally { db.Database.SetCommandTimeout(old); }
    }
}
