using System.Data.Common;
using System.Text;
using System.Text.Json;
using DbAccessManager.Data;
using MySqlConnector;

namespace DbAccessManager.Services.Providers;

public class MySqlDatabaseProvider : IDatabaseProvider
{
    public virtual DatabaseEngine Engine => DatabaseEngine.MySql;
    public virtual string DisplayName => "MySQL";

    public DbConnection CreateConnection(string connectionString) => new MySqlConnection(connectionString);

    public (bool Valid, string? Error) ValidateConnectionString(string connectionString)
    {
        try
        {
            _ = new MySqlConnectionStringBuilder(connectionString);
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
            var builder = new MySqlConnectionStringBuilder(connectionString) { ConnectionTimeout = 10 };
            await using var conn = new MySqlConnection(builder.ConnectionString);
            await conn.OpenAsync();
            return (true, $"Connected to {conn.DataSource} / {conn.Database} ({DisplayName} {conn.ServerVersion}).");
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
            var builder = new MySqlConnectionStringBuilder(connectionString) { ConnectionTimeout = 5 };
            await using var conn = new MySqlConnection(builder.ConnectionString);
            await conn.OpenAsync(ct);

            // 1. Active & Max connections
            try
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandTimeout = 5;
                cmd.CommandText = "SHOW STATUS LIKE 'Threads_connected';";
                await using var r1 = await cmd.ExecuteReaderAsync(ct);
                if (await r1.ReadAsync(ct) && int.TryParse(r1.GetString(1), out var ac))
                {
                    activeConn = ac;
                }
            }
            catch { }

            try
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandTimeout = 5;
                cmd.CommandText = "SHOW VARIABLES LIKE 'max_connections';";
                await using var r2 = await cmd.ExecuteReaderAsync(ct);
                if (await r2.ReadAsync(ct) && int.TryParse(r2.GetString(1), out var mc))
                {
                    maxConn = mc;
                }
            }
            catch { }

            // 3. Database Size
            try
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandTimeout = 5;
                cmd.CommandText = "SELECT COALESCE(SUM(data_length + index_length), 0) FROM information_schema.tables WHERE table_schema = DATABASE();";
                var res = await cmd.ExecuteScalarAsync(ct);
                if (res is not null && res != DBNull.Value)
                {
                    dbSizeBytes = Convert.ToInt64(res);
                    dbSize = TargetTelemetry.FormatSizeFromBytes(dbSizeBytes.Value);
                }
            }
            catch { }

            // 4. Cache Hit Ratio (InnoDB Buffer Pool Hit Ratio)
            try
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandTimeout = 5;
                cmd.CommandText = "SHOW STATUS WHERE Variable_name IN ('Innodb_buffer_pool_read_requests', 'Innodb_buffer_pool_reads');";
                await using var r3 = await cmd.ExecuteReaderAsync(ct);
                long readRequests = 0;
                long reads = 0;
                while (await r3.ReadAsync(ct))
                {
                    var name = r3.GetString(0);
                    if (name.Equals("Innodb_buffer_pool_read_requests", StringComparison.OrdinalIgnoreCase) && long.TryParse(r3.GetString(1), out var rr))
                        readRequests = rr;
                    else if (name.Equals("Innodb_buffer_pool_reads", StringComparison.OrdinalIgnoreCase) && long.TryParse(r3.GetString(1), out var rd))
                        reads = rd;
                }
                if (readRequests > 0)
                {
                    var hit = (readRequests - reads) * 100.0 / readRequests;
                    cacheHit = Math.Round(Math.Clamp(hit, 0.0, 100.0), 1);
                }
            }
            catch { }

            // 5. Blocked Queries Count
            try
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandTimeout = 5;
                cmd.CommandText = "SELECT count(*) FROM information_schema.processlist WHERE state LIKE '%lock%' OR state LIKE '%Waiting for%';";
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
        if (connection is MySqlConnection mysqlConn)
        {
            mysqlConn.InfoMessage += (_, e) =>
            {
                foreach (var err in e.Errors) onMessage(err.Message);
            };
        }
    }

    public (string Outcome, string ErrorMessage, int? ErrorLine) TranslateException(Exception ex, int timeoutSeconds)
    {
        if (ex is MySqlException mex)
        {
            var isTimeout = mex.Number == 1317 || mex.Message.Contains("timeout", StringComparison.OrdinalIgnoreCase);
            var msg = isTimeout ? $"Query timed out after {timeoutSeconds}s." : mex.Message;
            int? line = null;
            var match = System.Text.RegularExpressions.Regex.Match(mex.Message, @"at line (\d+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (match.Success && int.TryParse(match.Groups[1].Value, out var l)) line = l;
            return (isTimeout ? "Timeout" : "Error", msg, line);
        }
        if (ex is TimeoutException)
        {
            return ("Timeout", $"Query timed out after {timeoutSeconds}s.", null);
        }
        return ("Error", ex.Message, null);
    }

    public async Task<List<DbObjectInfo>> LoadMetadataAsync(string connectionString, CancellationToken ct = default)
    {
        await using var conn = new MySqlConnection(connectionString);
        await conn.OpenAsync(ct);
        var objects = new Dictionary<(string, string), DbObjectInfo>();

        // Tables and Views
        const string tablesSql = @"
            SELECT TABLE_SCHEMA, TABLE_NAME, TABLE_TYPE
            FROM information_schema.TABLES
            WHERE TABLE_SCHEMA = DATABASE()
            ORDER BY TABLE_NAME;";
        await using (var cmd = new MySqlCommand(tablesSql, conn) { CommandTimeout = 30 })
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            while (await r.ReadAsync(ct))
            {
                var schema = r.GetString(0);
                var name = r.GetString(1);
                var rawType = r.GetString(2);
                var type = rawType.Equals("VIEW", StringComparison.OrdinalIgnoreCase) ? "View" : "Table";
                objects[(schema, name)] = new DbObjectInfo(schema, name, type, []);
            }
        }

        // Routines
        const string routinesSql = @"
            SELECT ROUTINE_SCHEMA, ROUTINE_NAME, ROUTINE_TYPE
            FROM information_schema.ROUTINES
            WHERE ROUTINE_SCHEMA = DATABASE()
            ORDER BY ROUTINE_NAME;";
        await using (var cmd = new MySqlCommand(routinesSql, conn) { CommandTimeout = 30 })
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            while (await r.ReadAsync(ct))
            {
                var schema = r.GetString(0);
                var name = r.GetString(1);
                var routineType = r.GetString(2);
                var type = routineType.Equals("PROCEDURE", StringComparison.OrdinalIgnoreCase) ? "Procedure" : "Function";
                objects[(schema, name)] = new DbObjectInfo(schema, name, type, []);
            }
        }

        // Foreign keys
        const string fkSql = @"
            SELECT
                CONSTRAINT_NAME,
                TABLE_SCHEMA,
                TABLE_NAME,
                COLUMN_NAME,
                REFERENCED_TABLE_SCHEMA,
                REFERENCED_TABLE_NAME,
                REFERENCED_COLUMN_NAME
            FROM information_schema.KEY_COLUMN_USAGE
            WHERE TABLE_SCHEMA = DATABASE()
              AND REFERENCED_TABLE_NAME IS NOT NULL
            ORDER BY TABLE_NAME, CONSTRAINT_NAME, ORDINAL_POSITION;";
        await using (var cmd = new MySqlCommand(fkSql, conn) { CommandTimeout = 30 })
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            while (await r.ReadAsync(ct))
            {
                var constraintName = r.GetString(0);
                var schema = r.GetString(1);
                var table = r.GetString(2);
                var col = r.GetString(3);
                var refSchema = r.GetString(4);
                var refTable = r.GetString(5);
                var refCol = r.GetString(6);

                if (!objects.TryGetValue((schema, table), out var source)) continue;
                var fk = source.ForeignKeys.FirstOrDefault(f => f.Name == constraintName);
                if (fk is null)
                {
                    fk = new DbForeignKeyInfo(constraintName, refSchema, refTable, []);
                    source.ForeignKeys.Add(fk);
                }
                fk.Columns.Add(new DbForeignKeyColumn(col, refCol));
            }
        }

        // Columns
        const string colsSql = @"
            SELECT TABLE_SCHEMA, TABLE_NAME, COLUMN_NAME, DATA_TYPE, IS_NULLABLE,
                   COLUMN_DEFAULT, EXTRA
            FROM information_schema.COLUMNS
            WHERE TABLE_SCHEMA = DATABASE()
            ORDER BY TABLE_NAME, ORDINAL_POSITION;";
        await using (var cmd = new MySqlCommand(colsSql, conn) { CommandTimeout = 30 })
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            while (await r.ReadAsync(ct))
            {
                var schema = r.GetString(0);
                var table = r.GetString(1);
                if (!objects.TryGetValue((schema, table), out var o)) continue;

                var column = r.GetString(2);
                var dataType = r.GetString(3);
                var isNullable = r.GetString(4).Equals("YES", StringComparison.OrdinalIgnoreCase);
                var hasDefault = !r.IsDBNull(5);
                var extra = r.IsDBNull(6) ? "" : r.GetString(6);
                var isIdentity = extra.Contains("auto_increment", StringComparison.OrdinalIgnoreCase);
                var isComputed = extra.Contains("GENERATED", StringComparison.OrdinalIgnoreCase);

                o.Columns.Add(column);
                o.ColumnDetails.Add(new DbColumnInfo(column, dataType, isNullable, isIdentity, hasDefault, isComputed));
            }
        }

        return objects.Values.ToList();
    }

    public async Task<ExecutionPlanDto?> ExplainPlanAsync(string connectionString, string sql, int timeoutSeconds, CancellationToken ct = default)
    {
        await using var connection = new MySqlConnection(connectionString);
        await connection.OpenAsync(ct);

        // Try EXPLAIN FORMAT=JSON first
        try
        {
            var planJson = string.Empty;
            var explainQuery = $"EXPLAIN FORMAT=JSON {sql.TrimEnd(';')};";
            await using var cmd = new MySqlCommand(explainQuery, connection) { CommandTimeout = timeoutSeconds };
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct) && reader.FieldCount > 0 && !reader.IsDBNull(0))
            {
                planJson = reader.GetString(0);
            }

            if (!string.IsNullOrWhiteSpace(planJson))
            {
                var dto = new ExecutionPlanDto { RawXml = planJson };
                try
                {
                    using var doc = JsonDocument.Parse(planJson);
                    var root = doc.RootElement;
                    if (root.TryGetProperty("query_block", out var qb))
                    {
                        if (qb.TryGetProperty("cost_info", out var ci) && ci.TryGetProperty("query_cost", out var qc))
                        {
                            if (double.TryParse(qc.GetString() ?? qc.GetRawText(), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var cost))
                                dto.TotalCost = cost;
                        }

                        var nodeId = 1;
                        ParseMySqlBlock(qb, dto, ref nodeId, null);
                    }
                }
                catch
                {
                    // Fallback: raw json preserved in RawXml
                }
                return dto;
            }
        }
        catch
        {
            // Fall back to standard tabular EXPLAIN
        }

        // Fallback: standard tabular EXPLAIN
        try
        {
            var explainQuery = $"EXPLAIN {sql.TrimEnd(';')};";
            await using var cmd = new MySqlCommand(explainQuery, connection) { CommandTimeout = timeoutSeconds };
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            var rawText = new StringBuilder();
            var dto = new ExecutionPlanDto();
            var nodeId = 1;

            var cols = new List<string>();
            for (var i = 0; i < reader.FieldCount; i++) cols.Add(reader.GetName(i));
            rawText.AppendLine(string.Join("\t", cols));

            while (await reader.ReadAsync(ct))
            {
                var rowVals = new List<string>();
                for (var i = 0; i < reader.FieldCount; i++)
                    rowVals.Add(reader.IsDBNull(i) ? "NULL" : reader.GetValue(i)?.ToString() ?? "");

                rawText.AppendLine(string.Join("\t", rowVals));

                var table = GetColVal(reader, cols, "table");
                var selectType = GetColVal(reader, cols, "select_type") ?? "SIMPLE";
                var accessType = GetColVal(reader, cols, "type") ?? "ALL";
                var rowsStr = GetColVal(reader, cols, "rows");
                var extra = GetColVal(reader, cols, "Extra") ?? "";
                _ = double.TryParse(rowsStr, out var rows);

                var isScan = accessType.Equals("ALL", StringComparison.OrdinalIgnoreCase);
                dto.Operators.Add(new PlanOperatorDto
                {
                    NodeId = nodeId++,
                    PhysicalOp = accessType,
                    LogicalOp = selectType,
                    TargetObject = table,
                    EstimatedRows = rows,
                    IsScan = isScan,
                    IsWarning = isScan && rows > 1000,
                    WarningMessage = isScan && rows > 1000 ? $"Full table scan on {table} with ~{rows:N0} estimated rows." : null
                });
            }

            dto.RawXml = rawText.ToString();
            return dto;
        }
        catch
        {
            return null;
        }
    }

    private static string? GetColVal(DbDataReader reader, List<string> cols, string colName)
    {
        var idx = cols.FindIndex(c => c.Equals(colName, StringComparison.OrdinalIgnoreCase));
        return idx >= 0 && !reader.IsDBNull(idx) ? reader.GetValue(idx)?.ToString() : null;
    }

    private static int? ParseMySqlBlock(JsonElement element, ExecutionPlanDto dto, ref int nodeId, int? parentNodeId)
    {
        int? createdNodeId = null;
        if (element.TryGetProperty("table", out var tbl))
        {
            var tableName = tbl.TryGetProperty("table_name", out var tn) ? tn.GetString() : "table";
            var accessType = tbl.TryGetProperty("access_type", out var at) ? at.GetString() ?? "ALL" : "ALL";
            var rowsExamined = tbl.TryGetProperty("rows_examined_per_scan", out var re) && re.TryGetInt64(out var r) ? (double)r : 0;
            var isScan = accessType.Equals("ALL", StringComparison.OrdinalIgnoreCase);

            createdNodeId = nodeId++;
            dto.Operators.Add(new PlanOperatorDto
            {
                NodeId = createdNodeId.Value,
                ParentNodeId = parentNodeId,
                PhysicalOp = accessType,
                LogicalOp = "TABLE ACCESS",
                TargetObject = tableName,
                EstimatedRows = rowsExamined,
                IsScan = isScan,
                IsWarning = isScan && rowsExamined > 1000,
                WarningMessage = isScan && rowsExamined > 1000 ? $"Full table scan on {tableName} with ~{rowsExamined:N0} examined rows." : null
            });

            if (isScan && rowsExamined > 500 && !string.IsNullOrWhiteSpace(tableName) &&
                tbl.TryGetProperty("attached_condition", out var condElem))
            {
                var condText = condElem.GetString() ?? "";
                var filterCols = System.Text.RegularExpressions.Regex.Matches(condText, @"`([a-zA-Z0-9_]+)`\s*(?:=|>|<|>=|<=|<>|IN|LIKE)", System.Text.RegularExpressions.RegexOptions.IgnoreCase)
                    .Select(m => m.Groups[1].Value)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Take(4)
                    .ToList();
                if (filterCols.Count > 0)
                {
                    var idxName = DbScriptBuilder.BuildDefaultIndexName(tableName, filterCols);
                    var ddl = DbScriptBuilder.BuildGuardedIndexScript(
                        DatabaseEngine.MySql, "", tableName, idxName, "BTREE", false, filterCols);
                    var mi = new PlanMissingIndexDto
                    {
                        Impact = Math.Min(90, Math.Round(Math.Min(100, rowsExamined / 100.0), 1)),
                        Table = tableName,
                        CreateIndexStatement = ddl
                    };
                    mi.EqualityColumns.AddRange(filterCols);
                    dto.MissingIndexes.Add(mi);
                }
            }
        }

        if (element.TryGetProperty("nested_loop", out var nl) && nl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in nl.EnumerateArray())
            {
                var childId = ParseMySqlBlock(item, dto, ref nodeId, createdNodeId ?? parentNodeId);
                if (childId.HasValue && createdNodeId.HasValue)
                {
                    var parentOp = dto.Operators.FirstOrDefault(o => o.NodeId == createdNodeId.Value);
                    if (parentOp != null && !parentOp.ChildrenNodeIds.Contains(childId.Value))
                    {
                        parentOp.ChildrenNodeIds.Add(childId.Value);
                    }
                }
            }
        }

        return createdNodeId;
    }

    public async Task<List<TableIndexInfo>> GetIndexesAsync(string connectionString, string? schema = null, string? tableName = null, CancellationToken ct = default)
    {
        await using var conn = new MySqlConnection(connectionString);
        await conn.OpenAsync(ct);

        const string sql = @"
            SELECT
                s.TABLE_SCHEMA,
                s.TABLE_NAME,
                s.INDEX_NAME,
                s.INDEX_TYPE,
                MIN(s.NON_UNIQUE) = 0 AS is_unique,
                s.INDEX_NAME = 'PRIMARY' AS is_primary,
                GROUP_CONCAT(s.COLUMN_NAME ORDER BY s.SEQ_IN_INDEX SEPARATOR ', ') AS key_columns,
                MAX(s.CARDINALITY) AS cardinality
            FROM information_schema.STATISTICS s
            WHERE s.TABLE_SCHEMA = COALESCE(@schema, DATABASE())
              AND (@table IS NULL OR s.TABLE_NAME = @table)
            GROUP BY s.TABLE_SCHEMA, s.TABLE_NAME, s.INDEX_NAME, s.INDEX_TYPE
            ORDER BY s.TABLE_SCHEMA, s.TABLE_NAME, is_primary DESC, s.INDEX_NAME;";

        var rawRows = new List<(string Schema, string Table, string Name, string Type, bool Unique, bool Pk, string Cols)>();
        await using (var cmd = new MySqlCommand(sql, conn) { CommandTimeout = 30 })
        {
            cmd.Parameters.AddWithValue("@schema", (object?)schema ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@table", (object?)tableName ?? DBNull.Value);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                rawRows.Add((
                    r.GetString(0),
                    r.GetString(1),
                    r.GetString(2),
                    r.GetString(3),
                    r.GetBoolean(4),
                    r.GetBoolean(5),
                    r.IsDBNull(6) ? "" : r.GetString(6)));
            }
        }

        var sizeMap = new Dictionary<(string, string, string), long>();
        try
        {
            const string sizeSql = @"
                SELECT
                    database_name,
                    table_name,
                    index_name,
                    SUM(stat_value) * @@innodb_page_size AS size_bytes
                FROM mysql.innodb_index_stats
                WHERE database_name = COALESCE(@schema, DATABASE())
                  AND stat_name = 'size'
                GROUP BY database_name, table_name, index_name;";
            await using var cmd = new MySqlCommand(sizeSql, conn) { CommandTimeout = 10 };
            cmd.Parameters.AddWithValue("@schema", (object?)schema ?? DBNull.Value);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var bytes = r.IsDBNull(3) ? 0L : Convert.ToInt64(r.GetValue(3));
                sizeMap[(r.GetString(0), r.GetString(1), r.GetString(2))] = bytes;
            }
        }
        catch { }

        return rawRows.Select(x =>
        {
            sizeMap.TryGetValue((x.Schema, x.Table, x.Name), out var bytes);
            return new TableIndexInfo(
                x.Schema,
                x.Table,
                x.Name,
                x.Type,
                x.Unique,
                x.Pk,
                x.Cols,
                SizeBytes: bytes);
        }).ToList();
    }

    public async Task<List<MissingIndexRecommendation>> FindMissingIndexesAsync(string connectionString, string? schema = null, string? tableName = null, CancellationToken ct = default)
    {
        await using var conn = new MySqlConnection(connectionString);
        await conn.OpenAsync(ct);

        var list = new List<MissingIndexRecommendation>();

        // 1. Unindexed foreign keys
        try
        {
            const string fkSql = @"
                SELECT
                    kcu.TABLE_SCHEMA,
                    kcu.TABLE_NAME,
                    kcu.COLUMN_NAME,
                    kcu.CONSTRAINT_NAME
                FROM information_schema.KEY_COLUMN_USAGE kcu
                WHERE kcu.TABLE_SCHEMA = COALESCE(@schema, DATABASE())
                  AND (@table IS NULL OR kcu.TABLE_NAME = @table)
                  AND kcu.REFERENCED_TABLE_NAME IS NOT NULL
                  AND kcu.ORDINAL_POSITION = 1
                  AND NOT EXISTS (
                      SELECT 1
                      FROM information_schema.STATISTICS s
                      WHERE s.TABLE_SCHEMA = kcu.TABLE_SCHEMA
                        AND s.TABLE_NAME = kcu.TABLE_NAME
                        AND s.COLUMN_NAME = kcu.COLUMN_NAME
                        AND s.SEQ_IN_INDEX = 1
                  )
                ORDER BY kcu.TABLE_NAME, kcu.COLUMN_NAME;";
            await using var cmd = new MySqlCommand(fkSql, conn) { CommandTimeout = 20 };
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
                var ddl = DbScriptBuilder.BuildGuardedIndexScript(Engine, sch, tbl, idxName, "BTREE", false, [col]);
                list.Add(new MissingIndexRecommendation(
                    sch, tbl, col, null, null, 35.0,
                    $"Unindexed foreign key column '{col}' ({fkName}) can cause full table scans on joins and deletes.",
                    ddl,
                    "Foreign Key Check"));
            }
        }
        catch { }

        // 2. Full table scan stats from sys schema (when accessible)
        try
        {
            const string scanSql = @"
                SELECT
                    object_schema,
                    object_name,
                    rows_full_scanned,
                    latency
                FROM sys.schema_tables_with_full_table_scans
                WHERE object_schema = COALESCE(@schema, DATABASE())
                  AND (@table IS NULL OR object_name = @table)
                  AND rows_full_scanned > 5000
                ORDER BY rows_full_scanned DESC
                LIMIT 15;";
            await using var cmd = new MySqlCommand(scanSql, conn) { CommandTimeout = 10 };
            cmd.Parameters.AddWithValue("@schema", (object?)schema ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@table", (object?)tableName ?? DBNull.Value);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var sch = r.GetString(0);
                var tbl = r.GetString(1);
                var rowsScanned = Convert.ToInt64(r.GetValue(2));
                if (list.Any(x => x.Schema.Equals(sch, StringComparison.OrdinalIgnoreCase) && x.TableName.Equals(tbl, StringComparison.OrdinalIgnoreCase)))
                    continue;

                var idxName = DbScriptBuilder.BuildDefaultIndexName(tbl, ["filter_col"]);
                var ddl = DbScriptBuilder.BuildGuardedIndexScript(Engine, sch, tbl, idxName, "BTREE", false, ["filter_col"]);
                list.Add(new MissingIndexRecommendation(
                    sch, tbl, "filter_col", null, null, 40.0,
                    $"Detected {rowsScanned:N0} rows read via full table scans. Replace 'filter_col' with your WHERE/JOIN column before applying.",
                    ddl,
                    "Full Table Scan Monitor"));
            }
        }
        catch { }

        return list;
    }

    public async Task<List<TableStorageInfo>> GetTableStorageAsync(string connectionString, CancellationToken ct = default)
    {
        await using var conn = new MySqlConnection(connectionString);
        await conn.OpenAsync(ct);

        const string sql = @"
            SELECT
                t.TABLE_SCHEMA,
                t.TABLE_NAME,
                COALESCE(t.TABLE_ROWS, 0) AS est_rows,
                COALESCE(t.DATA_LENGTH, 0) AS data_bytes,
                COALESCE(t.INDEX_LENGTH, 0) AS index_bytes,
                COALESCE(t.DATA_FREE, 0) AS free_bytes,
                (SELECT COUNT(DISTINCT s.INDEX_NAME)
                 FROM information_schema.STATISTICS s
                 WHERE s.TABLE_SCHEMA = t.TABLE_SCHEMA AND s.TABLE_NAME = t.TABLE_NAME) AS index_count
            FROM information_schema.TABLES t
            WHERE t.TABLE_SCHEMA = DATABASE()
              AND t.TABLE_TYPE = 'BASE TABLE'
            ORDER BY (COALESCE(t.DATA_LENGTH, 0) + COALESCE(t.INDEX_LENGTH, 0)) DESC, t.TABLE_NAME;";

        var list = new List<TableStorageInfo>();
        await using var cmd = new MySqlCommand(sql, conn) { CommandTimeout = 30 };
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            var dataBytes = Convert.ToInt64(r.GetValue(3));
            var indexBytes = Convert.ToInt64(r.GetValue(4));
            var freeBytes = Convert.ToInt64(r.GetValue(5));
            list.Add(new TableStorageInfo(
                r.GetString(0),
                r.GetString(1),
                Convert.ToInt64(r.GetValue(2)),
                dataBytes + indexBytes + freeBytes,
                dataBytes,
                indexBytes,
                freeBytes,
                DeadTuples: null,
                IndexCount: Convert.ToInt32(r.GetValue(6))));
        }
        return list;
    }

    public async Task<string?> GetGuardedObjectScriptAsync(string connectionString, string schema, string objectName, string objectType, ScriptMode mode, string? columnName = null, CancellationToken ct = default)
    {
        await using var conn = new MySqlConnection(connectionString);
        await conn.OpenAsync(ct);

        if (objectType.Equals("Column", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(columnName))
        {
            const string colSql = @"
                SELECT COLUMN_NAME, COLUMN_TYPE, IS_NULLABLE, COLUMN_DEFAULT, EXTRA
                FROM information_schema.COLUMNS
                WHERE TABLE_SCHEMA = COALESCE(NULLIF(@schema, ''), DATABASE())
                  AND TABLE_NAME = @table
                  AND COLUMN_NAME = @col;";
            await using var cmd = new MySqlCommand(colSql, conn) { CommandTimeout = 15 };
            cmd.Parameters.AddWithValue("@schema", schema);
            cmd.Parameters.AddWithValue("@table", objectName);
            cmd.Parameters.AddWithValue("@col", columnName);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct)) return null;
            var spec = new ColumnDdlSpec(
                r.GetString(0),
                r.GetString(1),
                r.GetString(2).Equals("YES", StringComparison.OrdinalIgnoreCase),
                r.IsDBNull(3) ? null : FormatMySqlDefault(r.GetString(3)),
                !r.IsDBNull(4) && r.GetString(4).Contains("auto_increment", StringComparison.OrdinalIgnoreCase));
            var targetSchema = string.IsNullOrWhiteSpace(schema) ? conn.Database : schema;
            return DbScriptBuilder.BuildGuardedColumnScript(Engine, targetSchema, objectName, spec, mode);
        }

        if (objectType.Equals("Table", StringComparison.OrdinalIgnoreCase))
        {
            const string colsSql = @"
                SELECT COLUMN_NAME, COLUMN_TYPE, IS_NULLABLE, COLUMN_DEFAULT, EXTRA, COLUMN_KEY
                FROM information_schema.COLUMNS
                WHERE TABLE_SCHEMA = COALESCE(NULLIF(@schema, ''), DATABASE())
                  AND TABLE_NAME = @table
                ORDER BY ORDINAL_POSITION;";
            var cols = new List<ColumnDdlSpec>();
            var pkCols = new List<string>();
            await using (var cmd = new MySqlCommand(colsSql, conn) { CommandTimeout = 15 })
            {
                cmd.Parameters.AddWithValue("@schema", schema);
                cmd.Parameters.AddWithValue("@table", objectName);
                await using var r = await cmd.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct))
                {
                    var name = r.GetString(0);
                    cols.Add(new ColumnDdlSpec(
                        name,
                        r.GetString(1),
                        r.GetString(2).Equals("YES", StringComparison.OrdinalIgnoreCase),
                        r.IsDBNull(3) ? null : FormatMySqlDefault(r.GetString(3)),
                        !r.IsDBNull(4) && r.GetString(4).Contains("auto_increment", StringComparison.OrdinalIgnoreCase)));
                    if (!r.IsDBNull(5) && r.GetString(5).Equals("PRI", StringComparison.OrdinalIgnoreCase))
                    {
                        pkCols.Add(name);
                    }
                }
            }
            if (cols.Count == 0) return null;
            var targetSchema = string.IsNullOrWhiteSpace(schema) ? conn.Database : schema;
            return DbScriptBuilder.BuildGuardedTableScript(Engine, targetSchema, objectName, cols, pkCols, mode);
        }

        if (objectType.Equals("View", StringComparison.OrdinalIgnoreCase) ||
            objectType.Equals("Procedure", StringComparison.OrdinalIgnoreCase) ||
            objectType.Equals("Function", StringComparison.OrdinalIgnoreCase))
        {
            var kind = objectType.ToUpperInvariant() switch
            {
                "PROCEDURE" => "PROCEDURE",
                "FUNCTION" => "FUNCTION",
                _ => "VIEW"
            };
            var qualified = DbScriptBuilder.QuoteQualified(Engine, string.IsNullOrWhiteSpace(schema) ? null : schema, objectName);
            string? raw = null;
            try
            {
                await using var cmd = new MySqlCommand($"SHOW CREATE {kind} {qualified};", conn) { CommandTimeout = 15 };
                await using var r = await cmd.ExecuteReaderAsync(ct);
                if (await r.ReadAsync(ct))
                {
                    // SHOW CREATE VIEW col 1 is Create View; SHOW CREATE PROCEDURE/FUNCTION col 2 is Create Procedure/Function
                    var colIdx = kind == "VIEW" ? 1 : 2;
                    if (r.FieldCount > colIdx && !r.IsDBNull(colIdx))
                    {
                        raw = r.GetString(colIdx);
                    }
                }
            }
            catch { }
            return DbScriptBuilder.BuildGuardedRoutineOrViewScript(Engine, schema, objectName, objectType, raw, mode);
        }

        return null;
    }

    private static string FormatMySqlDefault(string val)
    {
        if (val.Equals("CURRENT_TIMESTAMP", StringComparison.OrdinalIgnoreCase) ||
            val.Equals("CURRENT_TIMESTAMP()", StringComparison.OrdinalIgnoreCase) ||
            decimal.TryParse(val, out _))
        {
            return val;
        }
        return $"'{val.Replace("'", "''")}'";
    }
}
