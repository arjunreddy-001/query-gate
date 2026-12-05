using System.Data.Common;
using System.Text;
using DbAccessManager.Data;
using Microsoft.Data.SqlClient;

namespace DbAccessManager.Services.Providers;

public sealed class SqlServerDatabaseProvider : IDatabaseProvider
{
    public DatabaseEngine Engine => DatabaseEngine.SqlServer;
    public string DisplayName => "SQL Server";

    public DbConnection CreateConnection(string connectionString) => new SqlConnection(connectionString);

    public (bool Valid, string? Error) ValidateConnectionString(string connectionString)
    {
        try
        {
            _ = new SqlConnectionStringBuilder(connectionString);
            return (true, null);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    public async Task<(bool Ok, string Message)> TestAsync(string connectionString)
    {
        try
        {
            var builder = new SqlConnectionStringBuilder(connectionString) { ConnectTimeout = 10 };
            await using var conn = new SqlConnection(builder.ConnectionString);
            await conn.OpenAsync();
            return (true, $"Connected to {conn.DataSource} / {conn.Database} (SQL Server {conn.ServerVersion}).");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    public async Task<TargetTelemetry> CollectTelemetryAsync(string connectionString, CancellationToken ct = default)
    {
        int? activeConn = null;
        int? maxConn = null;
        string? dbSize = null;
        long? dbSizeBytes = null;
        double? cacheHit = null;
        int? blockedCount = null;

        try
        {
            var builder = new SqlConnectionStringBuilder(connectionString) { ConnectTimeout = 5 };
            await using var conn = new SqlConnection(builder.ConnectionString);
            await conn.OpenAsync(ct);

            // 1. Active & Max connections
            try
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandTimeout = 5;
                cmd.CommandText = "SELECT (SELECT count(*) FROM sys.dm_exec_sessions WHERE is_user_process = 1), @@MAX_CONNECTIONS;";
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                if (await reader.ReadAsync(ct))
                {
                    if (!reader.IsDBNull(0)) activeConn = reader.GetInt32(0);
                    if (!reader.IsDBNull(1))
                    {
                        var mc = reader.GetInt32(1);
                        maxConn = mc > 0 ? mc : 32767;
                    }
                }
            }
            catch { }

            // 3. Database Size
            try
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandTimeout = 5;
                cmd.CommandText = "SELECT COALESCE(SUM(CAST(size AS BIGINT)), 0) * 8192 FROM sys.database_files;";
                var res = await cmd.ExecuteScalarAsync(ct);
                if (res is not null && res != DBNull.Value)
                {
                    dbSizeBytes = Convert.ToInt64(res);
                    dbSize = TargetTelemetry.FormatSizeFromBytes(dbSizeBytes.Value);
                }
            }
            catch { }

            // 4. Cache Hit Ratio
            try
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandTimeout = 5;
                cmd.CommandText = @"SELECT TOP 1 CAST(ROUND(a.cntr_value * 100.0 / NULLIF(b.cntr_value, 0), 1) AS FLOAT)
                                    FROM sys.dm_os_performance_counters a
                                    JOIN sys.dm_os_performance_counters b ON b.counter_name = 'Buffer cache hit ratio base'
                                    WHERE a.counter_name = 'Buffer cache hit ratio';";
                var res = await cmd.ExecuteScalarAsync(ct);
                if (res is not null && res != DBNull.Value) cacheHit = Convert.ToDouble(res);
            }
            catch { }

            // 5. Blocked Queries Count
            try
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandTimeout = 5;
                cmd.CommandText = "SELECT count(*) FROM sys.dm_exec_requests WHERE blocking_session_id <> 0;";
                var res = await cmd.ExecuteScalarAsync(ct);
                if (res is not null && res != DBNull.Value) blockedCount = Convert.ToInt32(res);
            }
            catch { }
        }
        catch { }

        return new TargetTelemetry(activeConn, maxConn, dbSize, cacheHit, blockedCount, DatabaseSizeBytes: dbSizeBytes);
    }

    public void RegisterMessageListener(DbConnection connection, Action<string> onMessage)
    {
        if (connection is SqlConnection sqlConn)
        {
            sqlConn.InfoMessage += (_, e) => onMessage(e.Message);
        }
    }

    public (string Outcome, string ErrorMessage, int? ErrorLine) TranslateException(Exception ex, int timeoutSeconds)
    {
        if (ex is SqlException sqlEx)
        {
            var isTimeout = sqlEx.Number == -2;
            var msg = isTimeout ? $"Query timed out after {timeoutSeconds}s." : sqlEx.Message;
            return (isTimeout ? "Timeout" : "Error", msg, sqlEx.LineNumber > 0 ? sqlEx.LineNumber : null);
        }
        if (ex is TimeoutException)
        {
            return ("Timeout", $"Query timed out after {timeoutSeconds}s.", null);
        }
        return ("Error", ex.Message, null);
    }

    public async Task<List<DbObjectInfo>> LoadMetadataAsync(string connectionString, CancellationToken ct = default)
    {
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);
        var objects = new Dictionary<(string, string), DbObjectInfo>();

        await using (var cmd = new SqlCommand(@"SELECT s.name, o.name, o.type FROM sys.objects o JOIN sys.schemas s ON s.schema_id = o.schema_id
            WHERE o.type IN ('U','V','P','FN','IF','TF') AND o.is_ms_shipped = 0 ORDER BY s.name, o.name", conn) { CommandTimeout = 30 })
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            while (await r.ReadAsync(ct))
            {
                var sqlType = r.GetString(2).Trim();
                var type = sqlType switch { "U" => "Table", "V" => "View", "P" => "Procedure", _ => "Function" };
                objects[(r.GetString(0), r.GetString(1))] = new DbObjectInfo(r.GetString(0), r.GetString(1), type, [])
                {
                    IsTableValuedFunction = sqlType is "IF" or "TF"
                };
            }
        }

        await using (var cmd = new SqlCommand(@"SELECT ps.name, po.name, fk.name, rs.name, ro.name, pc.name, rc.name
            FROM sys.foreign_keys fk
            JOIN sys.foreign_key_columns fkc ON fkc.constraint_object_id = fk.object_id
            JOIN sys.objects po ON po.object_id = fk.parent_object_id
            JOIN sys.schemas ps ON ps.schema_id = po.schema_id
            JOIN sys.objects ro ON ro.object_id = fk.referenced_object_id
            JOIN sys.schemas rs ON rs.schema_id = ro.schema_id
            JOIN sys.columns pc ON pc.object_id = fkc.parent_object_id AND pc.column_id = fkc.parent_column_id
            JOIN sys.columns rc ON rc.object_id = fkc.referenced_object_id AND rc.column_id = fkc.referenced_column_id
            ORDER BY ps.name, po.name, fk.name, fkc.constraint_column_id", conn) { CommandTimeout = 30 })
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            while (await r.ReadAsync(ct))
            {
                if (!objects.TryGetValue((r.GetString(0), r.GetString(1)), out var source)
                    || !objects.ContainsKey((r.GetString(3), r.GetString(4)))) continue;
                var foreignKey = source.ForeignKeys.FirstOrDefault(f => f.Name == r.GetString(2));
                if (foreignKey is null)
                {
                    foreignKey = new DbForeignKeyInfo(r.GetString(2), r.GetString(3), r.GetString(4), []);
                    source.ForeignKeys.Add(foreignKey);
                }
                foreignKey.Columns.Add(new DbForeignKeyColumn(r.GetString(5), r.GetString(6)));
            }
        }

        await using (var cmd = new SqlCommand(@"SELECT s.name, o.name, c.name, t.name, c.is_nullable, c.is_identity, c.is_computed,
            CASE WHEN c.default_object_id != 0 THEN 1 ELSE 0 END AS has_default
            FROM sys.columns c JOIN sys.objects o ON o.object_id = c.object_id
            JOIN sys.schemas s ON s.schema_id = o.schema_id JOIN sys.types t ON t.user_type_id = c.user_type_id
            WHERE o.type IN ('U','V','IF','TF') AND o.is_ms_shipped = 0 ORDER BY c.column_id", conn) { CommandTimeout = 30 })
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            while (await r.ReadAsync(ct))
            {
                if (objects.TryGetValue((r.GetString(0), r.GetString(1)), out var o))
                {
                    var column = r.GetString(2);
                    var dataType = r.GetString(3);
                    var isNullable = r.GetBoolean(4);
                    var isIdentity = r.GetBoolean(5);
                    var isComputed = r.GetBoolean(6);
                    var hasDefault = r.GetInt32(7) == 1;

                    o.Columns.Add(column);
                    o.ColumnDetails.Add(new DbColumnInfo(column, dataType, isNullable, isIdentity, hasDefault, isComputed));
                }
            }
        }

        return objects.Values.ToList();
    }

    public async Task<ExecutionPlanDto?> ExplainPlanAsync(string connectionString, string sql, int timeoutSeconds, CancellationToken ct = default)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(ct);

        await using (var cmdOn = new SqlCommand("SET SHOWPLAN_XML ON;", connection) { CommandTimeout = timeoutSeconds })
        {
            await cmdOn.ExecuteNonQueryAsync(ct);
        }

        var xmlBuilder = new StringBuilder();
        try
        {
            await using var cmd = new SqlCommand(sql, connection) { CommandTimeout = timeoutSeconds };
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                if (reader.FieldCount > 0 && !reader.IsDBNull(0))
                {
                    xmlBuilder.Append(reader.GetString(0));
                }
            }
        }
        finally
        {
            try
            {
                await using var cmdOff = new SqlCommand("SET SHOWPLAN_XML OFF;", connection) { CommandTimeout = timeoutSeconds };
                await cmdOff.ExecuteNonQueryAsync(CancellationToken.None);
            }
            catch { }
        }

        var rawXml = xmlBuilder.ToString();
        return string.IsNullOrWhiteSpace(rawXml) ? null : ExecutionPlanParser.Parse(rawXml);
    }

    public async Task<List<TableIndexInfo>> GetIndexesAsync(string connectionString, string? schema = null, string? tableName = null, CancellationToken ct = default)
    {
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);

        const string idxSql = @"
            SELECT
                s.name AS schema_name,
                t.name AS table_name,
                i.name AS index_name,
                i.type_desc AS index_type,
                i.is_unique,
                i.is_primary_key,
                i.filter_definition,
                i.is_disabled,
                i.object_id,
                i.index_id,
                COALESCE(ps.used_bytes, 0) AS size_bytes
            FROM sys.indexes i
            JOIN sys.tables t ON t.object_id = i.object_id
            JOIN sys.schemas s ON s.schema_id = t.schema_id
            OUTER APPLY (
                SELECT SUM(CAST(p.used_page_count AS BIGINT)) * 8192 AS used_bytes
                FROM sys.dm_db_partition_stats p
                WHERE p.object_id = i.object_id AND p.index_id = i.index_id
            ) ps
            WHERE i.name IS NOT NULL
              AND t.is_ms_shipped = 0
              AND (@schema IS NULL OR s.name = @schema)
              AND (@table IS NULL OR t.name = @table)
            ORDER BY s.name, t.name, i.is_primary_key DESC, i.name;";

        var rawList = new List<(string Schema, string Table, string Name, string Type, bool Unique, bool Pk, string? Filter, bool Disabled, int ObjId, int IdxId, long SizeBytes)>();
        await using (var cmd = new SqlCommand(idxSql, conn) { CommandTimeout = 30 })
        {
            cmd.Parameters.AddWithValue("@schema", (object?)schema ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@table", (object?)tableName ?? DBNull.Value);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                rawList.Add((
                    r.GetString(0),
                    r.GetString(1),
                    r.GetString(2),
                    r.GetString(3),
                    r.GetBoolean(4),
                    r.GetBoolean(5),
                    r.IsDBNull(6) ? null : r.GetString(6),
                    r.GetBoolean(7),
                    r.GetInt32(8),
                    r.GetInt32(9),
                    r.GetInt64(10)));
            }
        }

        if (rawList.Count == 0) return [];

        const string colsSql = @"
            SELECT ic.object_id, ic.index_id, c.name, ic.is_included_column, ic.is_descending_key
            FROM sys.index_columns ic
            JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
            JOIN sys.tables t ON t.object_id = ic.object_id
            JOIN sys.schemas s ON s.schema_id = t.schema_id
            WHERE t.is_ms_shipped = 0
              AND (@schema IS NULL OR s.name = @schema)
              AND (@table IS NULL OR t.name = @table)
            ORDER BY ic.object_id, ic.index_id, ic.is_included_column, ic.key_ordinal, ic.index_column_id;";

        var keyMap = new Dictionary<(int, int), List<string>>();
        var incMap = new Dictionary<(int, int), List<string>>();
        await using (var cmd = new SqlCommand(colsSql, conn) { CommandTimeout = 30 })
        {
            cmd.Parameters.AddWithValue("@schema", (object?)schema ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@table", (object?)tableName ?? DBNull.Value);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var k = (r.GetInt32(0), r.GetInt32(1));
                var colName = r.GetString(2);
                var isIncluded = r.GetBoolean(3);
                var isDesc = r.GetBoolean(4);
                var map = isIncluded ? incMap : keyMap;
                if (!map.TryGetValue(k, out var list)) map[k] = list = [];
                list.Add(!isIncluded && isDesc ? $"{colName} DESC" : colName);
            }
        }

        var usageMap = new Dictionary<(int, int), (long Seeks, long Scans, long Updates)>();
        try
        {
            const string usageSql = @"
                SELECT object_id, index_id, user_seeks, user_scans, user_updates
                FROM sys.dm_db_index_usage_stats
                WHERE database_id = DB_ID();";
            await using var cmd = new SqlCommand(usageSql, conn) { CommandTimeout = 10 };
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                usageMap[(r.GetInt32(0), r.GetInt32(1))] = (r.GetInt64(2), r.GetInt64(3), r.GetInt64(4));
            }
        }
        catch { }

        return rawList.Select(x =>
        {
            var k = (x.ObjId, x.IdxId);
            var keys = keyMap.TryGetValue(k, out var kl) ? string.Join(", ", kl) : "";
            var incs = incMap.TryGetValue(k, out var il) ? string.Join(", ", il) : null;
            usageMap.TryGetValue(k, out var u);
            var hasUsage = usageMap.ContainsKey(k);
            return new TableIndexInfo(
                x.Schema,
                x.Table,
                x.Name,
                x.Type,
                x.Unique,
                x.Pk,
                keys,
                incs,
                x.Filter,
                x.SizeBytes,
                hasUsage ? u.Seeks : null,
                hasUsage ? u.Scans : null,
                hasUsage ? u.Updates : null,
                x.Disabled);
        }).ToList();
    }

    public async Task<List<MissingIndexRecommendation>> FindMissingIndexesAsync(string connectionString, string? schema = null, string? tableName = null, CancellationToken ct = default)
    {
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);

        var recommendations = new List<MissingIndexRecommendation>();

        // 1. DMV missing index recommendations
        try
        {
            const string dmvSql = @"
                SELECT TOP 50
                    OBJECT_SCHEMA_NAME(mid.object_id) AS schema_name,
                    OBJECT_NAME(mid.object_id) AS table_name,
                    mid.equality_columns,
                    mid.inequality_columns,
                    mid.included_columns,
                    ROUND(migs.avg_total_user_cost * migs.avg_user_impact * (migs.user_seeks + migs.user_scans), 1) AS impact_score,
                    migs.avg_user_impact,
                    (migs.user_seeks + migs.user_scans) AS total_reads
                FROM sys.dm_db_missing_index_groups mig
                JOIN sys.dm_db_missing_index_group_stats migs ON migs.group_handle = mig.index_group_handle
                JOIN sys.dm_db_missing_index_details mid ON mid.index_handle = mig.index_handle
                WHERE mid.database_id = DB_ID()
                  AND OBJECT_SCHEMA_NAME(mid.object_id) IS NOT NULL
                  AND (@schema IS NULL OR OBJECT_SCHEMA_NAME(mid.object_id) = @schema)
                  AND (@table IS NULL OR OBJECT_NAME(mid.object_id) = @table)
                ORDER BY impact_score DESC;";

            await using var cmd = new SqlCommand(dmvSql, conn) { CommandTimeout = 20 };
            cmd.Parameters.AddWithValue("@schema", (object?)schema ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@table", (object?)tableName ?? DBNull.Value);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var sch = r.GetString(0);
                var tbl = r.GetString(1);
                var eqCols = r.IsDBNull(2) ? "" : r.GetString(2);
                var ineqCols = r.IsDBNull(3) ? null : r.GetString(3);
                var incCols = r.IsDBNull(4) ? null : r.GetString(4);
                var score = r.IsDBNull(5) ? 0 : Convert.ToDouble(r.GetValue(5));
                var avgImpact = r.IsDBNull(6) ? 0 : Convert.ToDouble(r.GetValue(6));
                var reads = r.IsDBNull(7) ? 0 : Convert.ToInt64(r.GetValue(7));

                var keyParts = SplitCols(eqCols).Concat(SplitCols(ineqCols)).ToList();
                var incParts = SplitCols(incCols).ToList();
                var idxName = DbScriptBuilder.BuildDefaultIndexName(tbl, keyParts);
                var script = DbScriptBuilder.BuildGuardedIndexScript(
                    DatabaseEngine.SqlServer, sch, tbl, idxName, "NONCLUSTERED", false, keyParts, incParts);

                recommendations.Add(new MissingIndexRecommendation(
                    sch, tbl, eqCols, ineqCols, incCols,
                    Math.Round(avgImpact, 1),
                    $"DMV optimizer: ~{avgImpact:F0}% cost reduction across {reads:N0} seeks/scans (score {score:N0}).",
                    script,
                    "SQL Server DMV"));
            }
        }
        catch { }

        // 2. Unindexed foreign keys
        try
        {
            const string fkSql = @"
                SELECT
                    s.name AS schema_name,
                    t.name AS table_name,
                    c.name AS column_name,
                    fk.name AS fk_name
                FROM sys.foreign_keys fk
                JOIN sys.foreign_key_columns fkc ON fkc.constraint_object_id = fk.object_id
                JOIN sys.tables t ON t.object_id = fk.parent_object_id
                JOIN sys.schemas s ON s.schema_id = t.schema_id
                JOIN sys.columns c ON c.object_id = fkc.parent_object_id AND c.column_id = fkc.parent_column_id
                WHERE t.is_ms_shipped = 0
                  AND (@schema IS NULL OR s.name = @schema)
                  AND (@table IS NULL OR t.name = @table)
                  AND NOT EXISTS (
                      SELECT 1
                      FROM sys.index_columns ic
                      WHERE ic.object_id = fkc.parent_object_id
                        AND ic.column_id = fkc.parent_column_id
                        AND ic.key_ordinal = 1
                        AND ic.is_included_column = 0
                  )
                ORDER BY s.name, t.name, c.name;";

            await using var cmd = new SqlCommand(fkSql, conn) { CommandTimeout = 20 };
            cmd.Parameters.AddWithValue("@schema", (object?)schema ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@table", (object?)tableName ?? DBNull.Value);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var sch = r.GetString(0);
                var tbl = r.GetString(1);
                var col = r.GetString(2);
                var fkName = r.GetString(3);
                var idxName = DbScriptBuilder.BuildDefaultIndexName(tbl, [col]);
                var script = DbScriptBuilder.BuildGuardedIndexScript(
                    DatabaseEngine.SqlServer, sch, tbl, idxName, "NONCLUSTERED", false, [col]);

                recommendations.Add(new MissingIndexRecommendation(
                    sch, tbl, col, null, null, 25.0,
                    $"Unindexed foreign key column '{col}' ({fkName}) can cause table scans during joins and parent deletes.",
                    script,
                    "Foreign Key Check"));
            }
        }
        catch { }

        return recommendations;
    }

    public async Task<List<TableStorageInfo>> GetTableStorageAsync(string connectionString, CancellationToken ct = default)
    {
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);

        const string sql = @"
            SELECT
                s.name AS schema_name,
                t.name AS table_name,
                COALESCE(SUM(CASE WHEN p.index_id IN (0, 1) THEN p.rows ELSE 0 END), 0) AS row_count,
                COALESCE(SUM(a.total_pages), 0) * 8192 AS total_bytes,
                COALESCE(SUM(CASE WHEN p.index_id IN (0, 1) THEN a.data_pages ELSE 0 END), 0) * 8192 AS data_bytes,
                (COALESCE(SUM(a.used_pages), 0) - COALESCE(SUM(CASE WHEN p.index_id IN (0, 1) THEN a.data_pages ELSE 0 END), 0)) * 8192 AS index_bytes,
                (COALESCE(SUM(a.total_pages), 0) - COALESCE(SUM(a.used_pages), 0)) * 8192 AS unused_bytes,
                (SELECT COUNT(*) FROM sys.indexes ix WHERE ix.object_id = t.object_id AND ix.index_id > 0) AS index_count
            FROM sys.tables t
            JOIN sys.schemas s ON s.schema_id = t.schema_id
            JOIN sys.partitions p ON p.object_id = t.object_id
            JOIN sys.allocation_units a ON a.container_id = p.partition_id
            WHERE t.is_ms_shipped = 0
            GROUP BY t.object_id, s.name, t.name
            ORDER BY total_bytes DESC, s.name, t.name;";

        var list = new List<TableStorageInfo>();
        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 30 };
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            list.Add(new TableStorageInfo(
                r.GetString(0),
                r.GetString(1),
                r.GetInt64(2),
                r.GetInt64(3),
                Math.Max(0, r.GetInt64(4)),
                Math.Max(0, r.GetInt64(5)),
                Math.Max(0, r.GetInt64(6)),
                DeadTuples: null,
                IndexCount: r.GetInt32(7)));
        }
        return list;
    }

    public async Task<string?> GetGuardedObjectScriptAsync(string connectionString, string schema, string objectName, string objectType, ScriptMode mode, string? columnName = null, CancellationToken ct = default)
    {
        if (objectType.Equals("Column", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(columnName))
        {
            await using var conn = new SqlConnection(connectionString);
            await conn.OpenAsync(ct);
            const string colSql = @"
                SELECT c.name, t.name AS type_name, c.max_length, c.precision, c.scale, c.is_nullable, c.is_identity, dc.definition
                FROM sys.columns c
                JOIN sys.tables tbl ON tbl.object_id = c.object_id
                JOIN sys.schemas s ON s.schema_id = tbl.schema_id
                JOIN sys.types t ON t.user_type_id = c.user_type_id
                LEFT JOIN sys.default_constraints dc ON dc.object_id = c.default_object_id
                WHERE s.name = @schema AND tbl.name = @table AND c.name = @col;";
            await using var cmd = new SqlCommand(colSql, conn) { CommandTimeout = 15 };
            cmd.Parameters.AddWithValue("@schema", schema);
            cmd.Parameters.AddWithValue("@table", objectName);
            cmd.Parameters.AddWithValue("@col", columnName);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct)) return null;
            var spec = new ColumnDdlSpec(
                r.GetString(0),
                FormatSqlServerColumnType(r.GetString(1), r.GetInt16(2), r.GetByte(3), r.GetByte(4)),
                r.GetBoolean(5),
                r.IsDBNull(7) ? null : r.GetString(7),
                r.GetBoolean(6));
            return DbScriptBuilder.BuildGuardedColumnScript(DatabaseEngine.SqlServer, schema, objectName, spec, mode);
        }

        if (objectType.Equals("Table", StringComparison.OrdinalIgnoreCase))
        {
            await using var conn = new SqlConnection(connectionString);
            await conn.OpenAsync(ct);
            const string colsSql = @"
                SELECT c.name, t.name AS type_name, c.max_length, c.precision, c.scale, c.is_nullable, c.is_identity, dc.definition
                FROM sys.columns c
                JOIN sys.tables tbl ON tbl.object_id = c.object_id
                JOIN sys.schemas s ON s.schema_id = tbl.schema_id
                JOIN sys.types t ON t.user_type_id = c.user_type_id
                LEFT JOIN sys.default_constraints dc ON dc.object_id = c.default_object_id
                WHERE s.name = @schema AND tbl.name = @table
                ORDER BY c.column_id;";
            var cols = new List<ColumnDdlSpec>();
            await using (var cmd = new SqlCommand(colsSql, conn) { CommandTimeout = 15 })
            {
                cmd.Parameters.AddWithValue("@schema", schema);
                cmd.Parameters.AddWithValue("@table", objectName);
                await using var r = await cmd.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct))
                {
                    cols.Add(new ColumnDdlSpec(
                        r.GetString(0),
                        FormatSqlServerColumnType(r.GetString(1), r.GetInt16(2), r.GetByte(3), r.GetByte(4)),
                        r.GetBoolean(5),
                        r.IsDBNull(7) ? null : r.GetString(7),
                        r.GetBoolean(6)));
                }
            }
            if (cols.Count == 0) return null;

            const string pkSql = @"
                SELECT c.name
                FROM sys.indexes i
                JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
                JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
                JOIN sys.tables tbl ON tbl.object_id = i.object_id
                JOIN sys.schemas s ON s.schema_id = tbl.schema_id
                WHERE i.is_primary_key = 1 AND s.name = @schema AND tbl.name = @table
                ORDER BY ic.key_ordinal;";
            var pkCols = new List<string>();
            await using (var cmd = new SqlCommand(pkSql, conn) { CommandTimeout = 15 })
            {
                cmd.Parameters.AddWithValue("@schema", schema);
                cmd.Parameters.AddWithValue("@table", objectName);
                await using var r = await cmd.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct)) pkCols.Add(r.GetString(0));
            }

            return DbScriptBuilder.BuildGuardedTableScript(DatabaseEngine.SqlServer, schema, objectName, cols, pkCols, mode);
        }

        if (objectType.Equals("Procedure", StringComparison.OrdinalIgnoreCase) ||
            objectType.Equals("Function", StringComparison.OrdinalIgnoreCase) ||
            objectType.Equals("View", StringComparison.OrdinalIgnoreCase))
        {
            await using var conn = new SqlConnection(connectionString);
            await conn.OpenAsync(ct);
            const string defSql = @"
                SELECT m.definition
                FROM sys.sql_modules m
                JOIN sys.objects o ON o.object_id = m.object_id
                JOIN sys.schemas s ON s.schema_id = o.schema_id
                WHERE s.name = @schema AND o.name = @obj;";
            await using var cmd = new SqlCommand(defSql, conn) { CommandTimeout = 15 };
            cmd.Parameters.AddWithValue("@schema", schema);
            cmd.Parameters.AddWithValue("@obj", objectName);
            var raw = await cmd.ExecuteScalarAsync(ct) as string;
            return DbScriptBuilder.BuildGuardedRoutineOrViewScript(DatabaseEngine.SqlServer, schema, objectName, objectType, raw, mode);
        }

        return null;
    }

    private static IEnumerable<string> SplitCols(string? csv) =>
        string.IsNullOrWhiteSpace(csv)
            ? []
            : csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                 .Select(c => c.Trim('[', ']', '`', '"'));

    private static string FormatSqlServerColumnType(string typeName, short maxLen, byte precision, byte scale)
    {
        var lower = typeName.ToLowerInvariant();
        if (lower is "varchar" or "char" or "varbinary" or "binary")
        {
            return maxLen == -1 ? $"{typeName}(MAX)" : $"{typeName}({maxLen})";
        }
        if (lower is "nvarchar" or "nchar")
        {
            return maxLen == -1 ? $"{typeName}(MAX)" : $"{typeName}({maxLen / 2})";
        }
        if (lower is "decimal" or "numeric")
        {
            return $"{typeName}({precision}, {scale})";
        }
        if (lower is "datetime2" or "datetimeoffset" or "time")
        {
            return $"{typeName}({scale})";
        }
        return typeName;
    }
}
