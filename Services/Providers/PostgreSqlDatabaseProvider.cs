using System.Data.Common;
using System.Text.Json;
using DbAccessManager.Data;
using Microsoft.Extensions.Caching.Memory;
using Npgsql;

namespace DbAccessManager.Services.Providers;

public sealed class PostgreSqlDatabaseProvider : IDatabaseProvider, IDisposable
{
    private readonly MemoryCache _dataSources = new(new MemoryCacheOptions { SizeLimit = 64 });
    private readonly object _dsLock = new();

    public DatabaseEngine Engine => DatabaseEngine.PostgreSql;
    public string DisplayName => "PostgreSQL";

    private NpgsqlDataSource GetOrCreateDataSource(string connectionString)
    {
        if (_dataSources.TryGetValue(connectionString, out NpgsqlDataSource? existing) && existing is not null)
        {
            return existing;
        }

        lock (_dsLock)
        {
            if (_dataSources.TryGetValue(connectionString, out existing) && existing is not null)
            {
                return existing;
            }

            var created = NpgsqlDataSource.Create(connectionString);
            var options = new MemoryCacheEntryOptions()
                .SetSize(1)
                .SetSlidingExpiration(TimeSpan.FromMinutes(15))
                .RegisterPostEvictionCallback((_, value, _, _) =>
                {
                    if (value is NpgsqlDataSource ds)
                    {
                        try { ds.Dispose(); } catch { }
                    }
                });
            _dataSources.Set(connectionString, created, options);
            return created;
        }
    }

    public DbConnection CreateConnection(string connectionString) =>
        GetOrCreateDataSource(connectionString).CreateConnection();

    public void Dispose() => _dataSources.Dispose();

    public (bool Valid, string? Error) ValidateConnectionString(string connectionString)
    {
        try
        {
            _ = new NpgsqlConnectionStringBuilder(connectionString);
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
            var builder = new NpgsqlConnectionStringBuilder(connectionString) { Timeout = 10 };
            await using var conn = new NpgsqlConnection(builder.ConnectionString);
            await conn.OpenAsync();
            return (true, $"Connected to {conn.Host}:{conn.Port} / {conn.Database} (PostgreSQL {conn.ServerVersion}).");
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
            var builder = new NpgsqlConnectionStringBuilder(connectionString) { Timeout = 5 };
            await using var conn = new NpgsqlConnection(builder.ConnectionString);
            await conn.OpenAsync(ct);

            // 1. Active & Max connections
            try
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandTimeout = 5;
                cmd.CommandText = "SELECT (SELECT count(*)::int FROM pg_stat_activity), current_setting('max_connections')::int;";
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                if (await reader.ReadAsync(ct))
                {
                    if (!reader.IsDBNull(0)) activeConn = reader.GetInt32(0);
                    if (!reader.IsDBNull(1)) maxConn = reader.GetInt32(1);
                }
            }
            catch { }

            // 3. Database Size
            try
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandTimeout = 5;
                cmd.CommandText = "SELECT pg_database_size(current_database());";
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
                cmd.CommandText = "SELECT ROUND(sum(blks_hit) * 100.0 / nullif(sum(blks_hit + blks_read), 0), 1)::float FROM pg_stat_database WHERE datname = current_database();";
                var res = await cmd.ExecuteScalarAsync(ct);
                if (res is not null && res != DBNull.Value) cacheHit = Convert.ToDouble(res);
            }
            catch { }

            // 5. Blocked Queries Count
            try
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandTimeout = 5;
                cmd.CommandText = "SELECT count(*)::int FROM pg_stat_activity WHERE wait_event_type = 'Lock';";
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
        if (connection is NpgsqlConnection npgsqlConn)
        {
            npgsqlConn.Notice += (_, e) => onMessage(e.Notice.MessageText);
        }
    }

    public (string Outcome, string ErrorMessage, int? ErrorLine) TranslateException(Exception ex, int timeoutSeconds) =>
        TranslateException(ex, timeoutSeconds, null);

    public (string Outcome, string ErrorMessage, int? ErrorLine) TranslateException(Exception ex, int timeoutSeconds, string? sqlText)
    {
        if (ex is PostgresException pe)
        {
            var isTimeout = pe.SqlState == "57014"; // query_canceled
            var msg = isTimeout ? $"Query timed out after {timeoutSeconds}s." : pe.MessageText ?? pe.Message;
            int? line = !isTimeout && pe.Position > 0 && !string.IsNullOrEmpty(sqlText)
                ? GetLineFromPosition(sqlText, pe.Position)
                : null;
            return (isTimeout ? "Timeout" : "Error", msg, line);
        }
        if (ex is NpgsqlException nex && (nex.InnerException is TimeoutException || nex.Message.Contains("timeout", StringComparison.OrdinalIgnoreCase)))
        {
            return ("Timeout", $"Query timed out after {timeoutSeconds}s.", null);
        }
        if (ex is TimeoutException)
        {
            return ("Timeout", $"Query timed out after {timeoutSeconds}s.", null);
        }
        return ("Error", ex.Message, null);
    }

    internal static int GetLineFromPosition(string sqlText, int oneBasedPosition)
    {
        var limit = Math.Clamp(oneBasedPosition - 1, 0, sqlText.Length);
        var line = 1;
        for (var i = 0; i < limit; i++)
        {
            if (sqlText[i] == '\n') line++;
        }
        return line;
    }

    public async Task<List<DbObjectInfo>> LoadMetadataAsync(string connectionString, CancellationToken ct = default)
    {
        await using var conn = GetOrCreateDataSource(connectionString).CreateConnection();
        await conn.OpenAsync(ct);
        var objects = new Dictionary<(string, string), DbObjectInfo>();

        // Tables and Views
        const string tablesSql = @"
            SELECT table_schema, table_name, table_type
            FROM information_schema.tables
            WHERE table_schema NOT IN ('pg_catalog', 'information_schema')
            ORDER BY table_schema, table_name;";
        await using (var cmd = new NpgsqlCommand(tablesSql, conn) { CommandTimeout = 30 })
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

        // Routines (Procedures and Functions)
        const string routinesSql = @"
            SELECT routine_schema, routine_name, routine_type
            FROM information_schema.routines
            WHERE routine_schema NOT IN ('pg_catalog', 'information_schema')
            ORDER BY routine_schema, routine_name;";
        await using (var cmd = new NpgsqlCommand(routinesSql, conn) { CommandTimeout = 30 })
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
                tc.constraint_name,
                tc.table_schema,
                tc.table_name,
                kcu.column_name,
                ccu.table_schema AS foreign_table_schema,
                ccu.table_name AS foreign_table_name,
                ccu.column_name AS foreign_column_name
            FROM information_schema.table_constraints AS tc
            JOIN information_schema.key_column_usage AS kcu
              ON tc.constraint_name = kcu.constraint_name
              AND tc.table_schema = kcu.table_schema
            JOIN information_schema.constraint_column_usage AS ccu
              ON ccu.constraint_name = tc.constraint_name
              AND ccu.table_schema = tc.table_schema
            WHERE tc.constraint_type = 'FOREIGN KEY'
              AND tc.table_schema NOT IN ('pg_catalog', 'information_schema')
            ORDER BY tc.table_schema, tc.table_name, tc.constraint_name;";
        await using (var cmd = new NpgsqlCommand(fkSql, conn) { CommandTimeout = 30 })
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
            SELECT table_schema, table_name, column_name, data_type, is_nullable,
                   column_default, is_identity, is_generated
            FROM information_schema.columns
            WHERE table_schema NOT IN ('pg_catalog', 'information_schema')
            ORDER BY table_schema, table_name, ordinal_position;";
        await using (var cmd = new NpgsqlCommand(colsSql, conn) { CommandTimeout = 30 })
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
                var isIdentity = !r.IsDBNull(6) && r.GetString(6).Equals("YES", StringComparison.OrdinalIgnoreCase);
                var isComputed = !r.IsDBNull(7) && !r.GetString(7).Equals("NEVER", StringComparison.OrdinalIgnoreCase);

                o.Columns.Add(column);
                o.ColumnDetails.Add(new DbColumnInfo(column, dataType, isNullable, isIdentity, hasDefault, isComputed));
            }
        }

        return objects.Values.ToList();
    }

    public async Task<ExecutionPlanDto?> ExplainPlanAsync(string connectionString, string sql, int timeoutSeconds, CancellationToken ct = default)
    {
        await using var connection = GetOrCreateDataSource(connectionString).CreateConnection();
        await connection.OpenAsync(ct);

        var planJson = string.Empty;
        var explainQuery = $"EXPLAIN (FORMAT JSON) {sql.TrimEnd(';')};";
        await using (var cmd = new NpgsqlCommand(explainQuery, connection) { CommandTimeout = timeoutSeconds })
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            if (await reader.ReadAsync(ct) && reader.FieldCount > 0 && !reader.IsDBNull(0))
            {
                planJson = reader.GetString(0);
            }
        }

        if (string.IsNullOrWhiteSpace(planJson)) return null;

        var dto = new ExecutionPlanDto { RawXml = planJson };
        try
        {
            using var doc = JsonDocument.Parse(planJson);
            var root = doc.RootElement;
            var planElement = root.ValueKind == JsonValueKind.Array && root.GetArrayLength() > 0
                ? root[0].GetProperty("Plan")
                : root.GetProperty("Plan");

            if (planElement.TryGetProperty("Total Cost", out var totalCostElem))
                dto.TotalCost = totalCostElem.GetDouble();
            if (planElement.TryGetProperty("Plan Rows", out var rowsElem))
                dto.EstimatedRows = rowsElem.GetDouble();

            var nodeId = 1;
            ParsePlanElement(planElement, dto, ref nodeId, null);
        }
        catch
        {
            // Fallback: raw json preserved in RawXml
        }

        return dto;
    }

    private static int ParsePlanElement(JsonElement element, ExecutionPlanDto dto, ref int nodeId, int? parentNodeId)
    {
        var currentId = nodeId++;
        var nodeType = element.TryGetProperty("Node Type", out var nt) ? nt.GetString() ?? "Unknown" : "Unknown";
        var relation = element.TryGetProperty("Relation Name", out var rn) ? rn.GetString() : null;
        var totalCost = element.TryGetProperty("Total Cost", out var tc) ? tc.GetDouble() : 0;
        var estRows = element.TryGetProperty("Plan Rows", out var pr) ? pr.GetDouble() : 0;
        var isScan = nodeType.Contains("Scan", StringComparison.OrdinalIgnoreCase);
        var costPct = dto.TotalCost > 0 ? (totalCost / dto.TotalCost) * 100 : 0;

        var opDto = new PlanOperatorDto
        {
            NodeId = currentId,
            ParentNodeId = parentNodeId,
            PhysicalOp = nodeType,
            LogicalOp = nodeType,
            SubtreeCost = totalCost,
            OperatorCost = totalCost,
            CostPercentage = Math.Min(100, Math.Round(costPct, 1)),
            EstimatedRows = estRows,
            TargetObject = relation,
            IsScan = isScan,
            IsWarning = isScan && estRows > 1000,
            WarningMessage = isScan && estRows > 1000 ? $"Full sequential scan on {relation ?? "table"} with {estRows:N0} estimated rows." : null
        };
        dto.Operators.Add(opDto);

        if (nodeType.Equals("Seq Scan", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(relation) &&
            estRows > 500 &&
            element.TryGetProperty("Filter", out var filterElem))
        {
            var filterText = filterElem.GetString() ?? "";
            var filterCols = System.Text.RegularExpressions.Regex.Matches(filterText, @"\b([a-zA-Z_][a-zA-Z0-9_]*)\s*(?:=|>|<|>=|<=|<>|IN|LIKE|ILIKE)", System.Text.RegularExpressions.RegexOptions.IgnoreCase)
                .Select(m => m.Groups[1].Value)
                .Where(c => !c.Equals("AND", StringComparison.OrdinalIgnoreCase) && !c.Equals("OR", StringComparison.OrdinalIgnoreCase) && !c.Equals("NOT", StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(4)
                .ToList();
            if (filterCols.Count > 0)
            {
                var schema = element.TryGetProperty("Schema", out var schElem) ? schElem.GetString() ?? "public" : "public";
                var idxName = DbScriptBuilder.BuildDefaultIndexName(relation, filterCols);
                var ddl = DbScriptBuilder.BuildGuardedIndexScript(
                    DatabaseEngine.PostgreSql, schema, relation, idxName, "BTREE", false, filterCols);
                var mi = new PlanMissingIndexDto
                {
                    Impact = Math.Min(95, Math.Round(costPct, 1)),
                    Table = $"{schema}.{relation}",
                    CreateIndexStatement = ddl
                };
                mi.EqualityColumns.AddRange(filterCols);
                dto.MissingIndexes.Add(mi);
            }
        }

        if (element.TryGetProperty("Plans", out var childPlans) && childPlans.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in childPlans.EnumerateArray())
            {
                var childId = ParsePlanElement(child, dto, ref nodeId, currentId);
                opDto.ChildrenNodeIds.Add(childId);
            }
        }

        return currentId;
    }

    public async Task<List<TableIndexInfo>> GetIndexesAsync(string connectionString, string? schema = null, string? tableName = null, CancellationToken ct = default)
    {
        await using var conn = GetOrCreateDataSource(connectionString).CreateConnection();
        await conn.OpenAsync(ct);

        const string sql = @"
            SELECT
                ns.nspname AS schema_name,
                tbl.relname AS table_name,
                idx_cls.relname AS index_name,
                am.amname AS index_type,
                ix.indisunique AS is_unique,
                ix.indisprimary AS is_primary,
                COALESCE(
                    (SELECT string_agg(
                        CASE WHEN a.attname IS NOT NULL THEN a.attname ELSE 'expr' END, ', ' ORDER BY ord.pos)
                     FROM unnest(ix.indkey) WITH ORDINALITY AS ord(attnum, pos)
                     LEFT JOIN pg_attribute a ON a.attrelid = tbl.oid AND a.attnum = ord.attnum
                     WHERE ord.pos <= ix.indnkeyatts),
                    ''
                ) AS key_columns,
                NULLIF(
                    COALESCE(
                        (SELECT string_agg(a.attname, ', ' ORDER BY ord.pos)
                         FROM unnest(ix.indkey) WITH ORDINALITY AS ord(attnum, pos)
                         JOIN pg_attribute a ON a.attrelid = tbl.oid AND a.attnum = ord.attnum
                         WHERE ord.pos > ix.indnkeyatts),
                        ''
                    ),
                    ''
                ) AS included_columns,
                pg_get_expr(ix.indpred, ix.indrelid) AS filter_def,
                pg_relation_size(idx_cls.oid) AS size_bytes,
                COALESCE(st.idx_scan, 0) AS idx_scan,
                COALESCE(st.idx_tup_read, 0) AS idx_tup_read,
                NOT ix.indisvalid AS is_disabled
            FROM pg_index ix
            JOIN pg_class tbl ON tbl.oid = ix.indrelid
            JOIN pg_namespace ns ON ns.oid = tbl.relnamespace
            JOIN pg_class idx_cls ON idx_cls.oid = ix.indexrelid
            JOIN pg_am am ON am.oid = idx_cls.relam
            LEFT JOIN pg_stat_user_indexes st ON st.indexrelid = idx_cls.oid
            WHERE ns.nspname NOT IN ('pg_catalog', 'information_schema', 'pg_toast')
              AND tbl.relkind IN ('r', 'p')
              AND (@schema IS NULL OR ns.nspname = @schema)
              AND (@table IS NULL OR tbl.relname = @table)
            ORDER BY ns.nspname, tbl.relname, ix.indisprimary DESC, idx_cls.relname;";

        var list = new List<TableIndexInfo>();
        await using var cmd = new NpgsqlCommand(sql, conn) { CommandTimeout = 30 };
        cmd.Parameters.Add(new NpgsqlParameter("@schema", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)schema ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("@table", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)tableName ?? DBNull.Value });
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            list.Add(new TableIndexInfo(
                r.GetString(0),
                r.GetString(1),
                r.GetString(2),
                r.GetString(3).ToUpperInvariant(),
                r.GetBoolean(4),
                r.GetBoolean(5),
                r.IsDBNull(6) ? "" : r.GetString(6),
                r.IsDBNull(7) ? null : r.GetString(7),
                r.IsDBNull(8) ? null : r.GetString(8),
                r.IsDBNull(9) ? 0 : r.GetInt64(9),
                UserSeeks: r.IsDBNull(10) ? null : r.GetInt64(10),
                UserScans: r.IsDBNull(11) ? null : r.GetInt64(11),
                UserUpdates: null,
                IsDisabled: r.GetBoolean(12)));
        }
        return list;
    }

    public async Task<List<MissingIndexRecommendation>> FindMissingIndexesAsync(string connectionString, string? schema = null, string? tableName = null, CancellationToken ct = default)
    {
        await using var conn = GetOrCreateDataSource(connectionString).CreateConnection();
        await conn.OpenAsync(ct);

        var list = new List<MissingIndexRecommendation>();

        // 1. Unindexed foreign keys
        try
        {
            const string fkSql = @"
                SELECT
                    ns.nspname AS schema_name,
                    tbl.relname AS table_name,
                    att.attname AS column_name,
                    con.conname AS fk_name
                FROM pg_constraint con
                JOIN pg_class tbl ON tbl.oid = con.conrelid
                JOIN pg_namespace ns ON ns.oid = tbl.relnamespace
                JOIN pg_attribute att ON att.attrelid = con.conrelid AND att.attnum = con.conkey[1]
                WHERE con.contype = 'f'
                  AND ns.nspname NOT IN ('pg_catalog', 'information_schema', 'pg_toast')
                  AND (@schema IS NULL OR ns.nspname = @schema)
                  AND (@table IS NULL OR tbl.relname = @table)
                  AND NOT EXISTS (
                      SELECT 1 FROM pg_index ix
                      WHERE ix.indrelid = con.conrelid
                        AND ix.indisvalid
                        AND ix.indkey[0] = con.conkey[1]
                  )
                ORDER BY ns.nspname, tbl.relname, att.attname;";
            await using var cmd = new NpgsqlCommand(fkSql, conn) { CommandTimeout = 20 };
            cmd.Parameters.Add(new NpgsqlParameter("@schema", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)schema ?? DBNull.Value });
            cmd.Parameters.Add(new NpgsqlParameter("@table", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)tableName ?? DBNull.Value });
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var sch = r.GetString(0);
                var tbl = r.GetString(1);
                var col = r.GetString(2);
                var fkName = r.GetString(3);
                var idxName = DbScriptBuilder.BuildDefaultIndexName(tbl, [col]);
                var ddl = DbScriptBuilder.BuildGuardedIndexScript(
                    DatabaseEngine.PostgreSql, sch, tbl, idxName, "BTREE", false, [col]);
                list.Add(new MissingIndexRecommendation(
                    sch, tbl, col, null, null, 35.0,
                    $"Unindexed foreign key column '{col}' ({fkName}) leads to sequential scans on joins and deletes.",
                    ddl,
                    "Foreign Key Check"));
            }
        }
        catch { }

        // 2. High sequential scan tables
        try
        {
            const string seqSql = @"
                SELECT
                    s.schemaname,
                    s.relname,
                    s.seq_scan,
                    s.idx_scan,
                    s.seq_tup_read,
                    s.n_live_tup,
                    (SELECT a.attname
                     FROM pg_attribute a
                     WHERE a.attrelid = s.relid AND a.attnum > 0 AND NOT a.attisdropped
                     ORDER BY CASE WHEN a.attname IN ('created_at','updated_at','status','tenant_id','user_id') THEN 0 ELSE 1 END, a.attnum
                     LIMIT 1) AS candidate_col
                FROM pg_stat_user_tables s
                WHERE s.seq_scan > COALESCE(s.idx_scan, 0)
                  AND s.seq_tup_read > 5000
                  AND s.n_live_tup > 500
                  AND (@schema IS NULL OR s.schemaname = @schema)
                  AND (@table IS NULL OR s.relname = @table)
                ORDER BY s.seq_tup_read DESC
                LIMIT 20;";
            await using var cmd = new NpgsqlCommand(seqSql, conn) { CommandTimeout = 20 };
            cmd.Parameters.Add(new NpgsqlParameter("@schema", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)schema ?? DBNull.Value });
            cmd.Parameters.Add(new NpgsqlParameter("@table", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)tableName ?? DBNull.Value });
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var sch = r.GetString(0);
                var tbl = r.GetString(1);
                var seqScans = r.GetInt64(2);
                var idxScans = r.IsDBNull(3) ? 0 : r.GetInt64(3);
                var seqRows = r.GetInt64(4);
                var liveRows = r.GetInt64(5);
                var candCol = r.IsDBNull(6) ? "id" : r.GetString(6);

                if (list.Any(x => x.Schema.Equals(sch, StringComparison.OrdinalIgnoreCase) && x.TableName.Equals(tbl, StringComparison.OrdinalIgnoreCase)))
                    continue;

                var idxName = DbScriptBuilder.BuildDefaultIndexName(tbl, [candCol]);
                var ddl = DbScriptBuilder.BuildGuardedIndexScript(
                    DatabaseEngine.PostgreSql, sch, tbl, idxName, "BTREE", false, [candCol]);
                list.Add(new MissingIndexRecommendation(
                    sch, tbl, candCol, null, null, 45.0,
                    $"High sequential scan ratio ({seqScans:N0} seq scans vs {idxScans:N0} idx scans; {seqRows:N0} rows read across ~{liveRows:N0} rows). Verify WHERE/JOIN predicate columns before applying.",
                    ddl,
                    "Seq Scan Telemetry"));
            }
        }
        catch { }

        return list;
    }

    public async Task<List<TableStorageInfo>> GetTableStorageAsync(string connectionString, CancellationToken ct = default)
    {
        await using var conn = GetOrCreateDataSource(connectionString).CreateConnection();
        await conn.OpenAsync(ct);

        const string sql = @"
            SELECT
                ns.nspname AS schema_name,
                cls.relname AS table_name,
                COALESCE(st.n_live_tup, GREATEST(cls.reltuples::bigint, 0)) AS estimated_rows,
                pg_total_relation_size(cls.oid) AS total_bytes,
                pg_table_size(cls.oid) AS data_bytes,
                pg_indexes_size(cls.oid) AS index_bytes,
                GREATEST(pg_total_relation_size(cls.oid) - pg_table_size(cls.oid) - pg_indexes_size(cls.oid), 0) AS unused_bytes,
                st.n_dead_tup AS dead_tuples,
                (SELECT COUNT(*)::int FROM pg_index ix WHERE ix.indrelid = cls.oid) AS index_count
            FROM pg_class cls
            JOIN pg_namespace ns ON ns.oid = cls.relnamespace
            LEFT JOIN pg_stat_user_tables st ON st.relid = cls.oid
            WHERE cls.relkind IN ('r', 'p')
              AND ns.nspname NOT IN ('pg_catalog', 'information_schema', 'pg_toast')
            ORDER BY total_bytes DESC, ns.nspname, cls.relname;";

        var list = new List<TableStorageInfo>();
        await using var cmd = new NpgsqlCommand(sql, conn) { CommandTimeout = 30 };
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            list.Add(new TableStorageInfo(
                r.GetString(0),
                r.GetString(1),
                r.GetInt64(2),
                r.GetInt64(3),
                r.GetInt64(4),
                r.GetInt64(5),
                r.GetInt64(6),
                DeadTuples: r.IsDBNull(7) ? null : r.GetInt64(7),
                IndexCount: r.GetInt32(8)));
        }
        return list;
    }

    public async Task<string?> GetGuardedObjectScriptAsync(string connectionString, string schema, string objectName, string objectType, ScriptMode mode, string? columnName = null, CancellationToken ct = default)
    {
        await using var conn = GetOrCreateDataSource(connectionString).CreateConnection();
        await conn.OpenAsync(ct);

        if (objectType.Equals("Column", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(columnName))
        {
            const string colSql = @"
                SELECT column_name,
                       pg_catalog.format_type(a.atttypid, a.atttypmod) AS full_type,
                       is_nullable,
                       column_default,
                       is_identity
                FROM information_schema.columns c
                JOIN pg_namespace ns ON ns.nspname = c.table_schema
                JOIN pg_class cls ON cls.relnamespace = ns.oid AND cls.relname = c.table_name
                JOIN pg_attribute a ON a.attrelid = cls.oid AND a.attname = c.column_name
                WHERE c.table_schema = @schema AND c.table_name = @table AND c.column_name = @col;";
            await using var cmd = new NpgsqlCommand(colSql, conn) { CommandTimeout = 15 };
            cmd.Parameters.AddWithValue("@schema", schema);
            cmd.Parameters.AddWithValue("@table", objectName);
            cmd.Parameters.AddWithValue("@col", columnName);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct)) return null;
            var spec = new ColumnDdlSpec(
                r.GetString(0),
                r.GetString(1),
                r.GetString(2).Equals("YES", StringComparison.OrdinalIgnoreCase),
                r.IsDBNull(3) ? null : r.GetString(3),
                !r.IsDBNull(4) && r.GetString(4).Equals("YES", StringComparison.OrdinalIgnoreCase));
            return DbScriptBuilder.BuildGuardedColumnScript(DatabaseEngine.PostgreSql, schema, objectName, spec, mode);
        }

        if (objectType.Equals("Table", StringComparison.OrdinalIgnoreCase))
        {
            const string colsSql = @"
                SELECT c.column_name,
                       pg_catalog.format_type(a.atttypid, a.atttypmod) AS full_type,
                       c.is_nullable,
                       c.column_default,
                       c.is_identity
                FROM information_schema.columns c
                JOIN pg_namespace ns ON ns.nspname = c.table_schema
                JOIN pg_class cls ON cls.relnamespace = ns.oid AND cls.relname = c.table_name
                JOIN pg_attribute a ON a.attrelid = cls.oid AND a.attname = c.column_name
                WHERE c.table_schema = @schema AND c.table_name = @table
                ORDER BY c.ordinal_position;";
            var cols = new List<ColumnDdlSpec>();
            await using (var cmd = new NpgsqlCommand(colsSql, conn) { CommandTimeout = 15 })
            {
                cmd.Parameters.AddWithValue("@schema", schema);
                cmd.Parameters.AddWithValue("@table", objectName);
                await using var r = await cmd.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct))
                {
                    cols.Add(new ColumnDdlSpec(
                        r.GetString(0),
                        r.GetString(1),
                        r.GetString(2).Equals("YES", StringComparison.OrdinalIgnoreCase),
                        r.IsDBNull(3) ? null : r.GetString(3),
                        !r.IsDBNull(4) && r.GetString(4).Equals("YES", StringComparison.OrdinalIgnoreCase)));
                }
            }
            if (cols.Count == 0) return null;

            const string pkSql = @"
                SELECT kcu.column_name
                FROM information_schema.table_constraints tc
                JOIN information_schema.key_column_usage kcu
                  ON tc.constraint_name = kcu.constraint_name AND tc.table_schema = kcu.table_schema
                WHERE tc.constraint_type = 'PRIMARY KEY'
                  AND tc.table_schema = @schema AND tc.table_name = @table
                ORDER BY kcu.ordinal_position;";
            var pkCols = new List<string>();
            await using (var cmd = new NpgsqlCommand(pkSql, conn) { CommandTimeout = 15 })
            {
                cmd.Parameters.AddWithValue("@schema", schema);
                cmd.Parameters.AddWithValue("@table", objectName);
                await using var r = await cmd.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct)) pkCols.Add(r.GetString(0));
            }
            return DbScriptBuilder.BuildGuardedTableScript(DatabaseEngine.PostgreSql, schema, objectName, cols, pkCols, mode);
        }

        if (objectType.Equals("View", StringComparison.OrdinalIgnoreCase))
        {
            const string viewSql = "SELECT pg_get_viewdef(c.oid, true) FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = @schema AND c.relname = @obj;";
            await using var cmd = new NpgsqlCommand(viewSql, conn) { CommandTimeout = 15 };
            cmd.Parameters.AddWithValue("@schema", schema);
            cmd.Parameters.AddWithValue("@obj", objectName);
            var raw = await cmd.ExecuteScalarAsync(ct) as string;
            return DbScriptBuilder.BuildGuardedRoutineOrViewScript(DatabaseEngine.PostgreSql, schema, objectName, objectType, raw, mode);
        }

        if (objectType.Equals("Function", StringComparison.OrdinalIgnoreCase) ||
            objectType.Equals("Procedure", StringComparison.OrdinalIgnoreCase))
        {
            const string fnSql = @"
                SELECT pg_get_functiondef(p.oid)
                FROM pg_proc p
                JOIN pg_namespace n ON n.oid = p.pronamespace
                WHERE n.nspname = @schema AND p.proname = @obj
                LIMIT 1;";
            await using var cmd = new NpgsqlCommand(fnSql, conn) { CommandTimeout = 15 };
            cmd.Parameters.AddWithValue("@schema", schema);
            cmd.Parameters.AddWithValue("@obj", objectName);
            var raw = await cmd.ExecuteScalarAsync(ct) as string;
            return DbScriptBuilder.BuildGuardedRoutineOrViewScript(DatabaseEngine.PostgreSql, schema, objectName, objectType, raw, mode);
        }

        return null;
    }
}
