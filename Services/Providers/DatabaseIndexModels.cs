using System.Text;
using System.Text.RegularExpressions;
using DbAccessManager.Data;

namespace DbAccessManager.Services.Providers;

public enum ScriptMode
{
    CreateIfNotExists,
    CreateOrUpdate,
    DropIfExists
}

public sealed record TableIndexInfo(
    string Schema,
    string TableName,
    string IndexName,
    string IndexType,
    bool IsUnique,
    bool IsPrimaryKey,
    string KeyColumns,
    string? IncludedColumns = null,
    string? FilterDefinition = null,
    long SizeBytes = 0,
    long? UserSeeks = null,
    long? UserScans = null,
    long? UserUpdates = null,
    bool IsDisabled = false);

public sealed record MissingIndexRecommendation(
    string Schema,
    string TableName,
    string EqualityColumns,
    string? InequalityColumns,
    string? IncludedColumns,
    double EstimatedImpactScore,
    string Reason,
    string GuardedCreateScript,
    string Source);

public sealed record TableStorageInfo(
    string Schema,
    string TableName,
    long EstimatedRows,
    long TotalBytes,
    long DataBytes,
    long IndexBytes,
    long UnusedOrFreeBytes,
    long? DeadTuples = null,
    int IndexCount = 0);

public sealed record ColumnDdlSpec(
    string Name,
    string FullDataType,
    bool IsNullable,
    string? DefaultDefinition = null,
    bool IsIdentity = false);

public static class DbScriptBuilder
{
    public static string Quote(DatabaseEngine engine, string identifier)
    {
        var clean = identifier.Trim('[', ']', '`', '"');
        return engine switch
        {
            DatabaseEngine.SqlServer => $"[{clean.Replace("]", "]]")}]",
            DatabaseEngine.PostgreSql => $"\"{clean.Replace("\"", "\"\"")}\"",
            DatabaseEngine.MySql or DatabaseEngine.MariaDb => $"`{clean.Replace("`", "``")}`",
            _ => clean
        };
    }

    public static string QuoteQualified(DatabaseEngine engine, string? schema, string name)
    {
        var qName = Quote(engine, name);
        if (string.IsNullOrWhiteSpace(schema)) return qName;
        return $"{Quote(engine, schema)}.{qName}";
    }

    public static string SanitizeIdentifierPart(string raw)
    {
        var cleaned = Regex.Replace(raw.Trim('[', ']', '`', '"', ' '), @"[^a-zA-Z0-9_]+", "_").Trim('_');
        return string.IsNullOrWhiteSpace(cleaned) ? "obj" : cleaned;
    }

    public static string BuildDefaultIndexName(string tableName, IReadOnlyList<string> keyColumns)
    {
        var tbl = SanitizeIdentifierPart(tableName);
        var cols = keyColumns.Take(3).Select(SanitizeIdentifierPart);
        var suffix = string.Join("_", cols);
        var name = string.IsNullOrWhiteSpace(suffix) ? $"IX_{tbl}" : $"IX_{tbl}_{suffix}";
        return name.Length > 60 ? name[..60] : name;
    }

    public static string BuildGuardedIndexScript(
        DatabaseEngine engine,
        string schema,
        string tableName,
        string indexName,
        string indexType,
        bool isUnique,
        IReadOnlyList<string> keyColumns,
        IReadOnlyList<string>? includedColumns = null,
        string? filterDefinition = null,
        ScriptMode mode = ScriptMode.CreateIfNotExists)
    {
        var qualifiedTable = QuoteQualified(engine, schema, tableName);
        var quotedIndex = Quote(engine, indexName);
        var keyList = string.Join(", ", keyColumns.Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => Quote(engine, c)));
        if (string.IsNullOrWhiteSpace(keyList)) keyList = Quote(engine, "id");

        var incList = includedColumns?
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Select(c => Quote(engine, c))
            .ToList() ?? [];

        var uniqueKw = isUnique ? "UNIQUE " : "";
        var cleanFilter = string.IsNullOrWhiteSpace(filterDefinition) ? null : filterDefinition.Trim();

        switch (engine)
        {
            case DatabaseEngine.SqlServer:
            {
                var clusteredKw = indexType.Contains("CLUSTERED", StringComparison.OrdinalIgnoreCase) &&
                                  !indexType.Contains("NONCLUSTERED", StringComparison.OrdinalIgnoreCase)
                    ? "CLUSTERED "
                    : "NONCLUSTERED ";
                var createCore = new StringBuilder();
                createCore.Append($"CREATE {uniqueKw}{clusteredKw}INDEX {quotedIndex} ON {qualifiedTable} ({keyList})");
                if (incList.Count > 0)
                {
                    createCore.Append($" INCLUDE ({string.Join(", ", incList)})");
                }
                if (cleanFilter is not null)
                {
                    createCore.Append($" WHERE {cleanFilter}");
                }

                var escapedTableLit = EscapeSqlString($"{schema}.{tableName}");
                var escapedIdxLit = EscapeSqlString(indexName.Trim('[', ']'));

                if (mode == ScriptMode.DropIfExists)
                {
                    return $"DROP INDEX IF EXISTS {quotedIndex} ON {qualifiedTable};";
                }

                if (mode == ScriptMode.CreateOrUpdate)
                {
                    return $"""
                        IF INDEXPROPERTY(OBJECT_ID(N'{escapedTableLit}'), N'{escapedIdxLit}', 'IndexID') IS NULL
                        BEGIN
                            {createCore};
                        END
                        ELSE
                        BEGIN
                            {createCore} WITH (DROP_EXISTING = ON);
                        END;
                        """;
                }

                return $"""
                    IF INDEXPROPERTY(OBJECT_ID(N'{escapedTableLit}'), N'{escapedIdxLit}', 'IndexID') IS NULL
                    BEGIN
                        {createCore};
                    END;
                    """;
            }

            case DatabaseEngine.PostgreSql:
            {
                var qualifiedIdx = QuoteQualified(engine, schema, indexName);
                if (mode == ScriptMode.DropIfExists)
                {
                    return $"DROP INDEX IF EXISTS {qualifiedIdx};";
                }

                var method = !string.IsNullOrWhiteSpace(indexType) &&
                             !indexType.Equals("BTREE", StringComparison.OrdinalIgnoreCase) &&
                             !indexType.Contains("NONCLUSTERED", StringComparison.OrdinalIgnoreCase)
                    ? $" USING {indexType.ToLowerInvariant()}"
                    : "";
                var incClause = incList.Count > 0 ? $" INCLUDE ({string.Join(", ", incList)})" : "";
                var whereClause = cleanFilter is not null ? $" WHERE {cleanFilter}" : "";

                if (mode == ScriptMode.CreateOrUpdate)
                {
                    return $"""
                        DROP INDEX IF EXISTS {qualifiedIdx};
                        CREATE {uniqueKw}INDEX {quotedIndex} ON {qualifiedTable}{method} ({keyList}){incClause}{whereClause};
                        """;
                }

                return $"CREATE {uniqueKw}INDEX IF NOT EXISTS {quotedIndex} ON {qualifiedTable}{method} ({keyList}){incClause}{whereClause};";
            }

            case DatabaseEngine.MariaDb:
            {
                if (mode == ScriptMode.DropIfExists)
                {
                    return $"DROP INDEX IF EXISTS {quotedIndex} ON {qualifiedTable};";
                }

                var createClause = mode == ScriptMode.CreateOrUpdate
                    ? $"CREATE OR REPLACE {uniqueKw}INDEX {quotedIndex} ON {qualifiedTable} ({keyList});"
                    : $"CREATE {uniqueKw}INDEX IF NOT EXISTS {quotedIndex} ON {qualifiedTable} ({keyList});";
                return createClause;
            }

            case DatabaseEngine.MySql:
            {
                var procName = SanitizeIdentifierPart($"__qg_idx_{tableName}_{indexName}");
                if (procName.Length > 58) procName = procName[..58];
                var qProc = QuoteQualified(engine, schema, procName);
                var escSchema = EscapeSqlString(schema);
                var escTable = EscapeSqlString(tableName);
                var escIdx = EscapeSqlString(indexName);

                if (mode == ScriptMode.DropIfExists)
                {
                    return $"""
                        DROP PROCEDURE IF EXISTS {qProc};
                        CREATE PROCEDURE {qProc}()
                        BEGIN
                            IF EXISTS (
                                SELECT 1 FROM information_schema.STATISTICS
                                WHERE TABLE_SCHEMA = '{escSchema}' AND TABLE_NAME = '{escTable}' AND INDEX_NAME = '{escIdx}'
                            ) THEN
                                DROP INDEX {quotedIndex} ON {qualifiedTable};
                            END IF;
                        END;
                        CALL {qProc}();
                        DROP PROCEDURE IF EXISTS {qProc};
                        """;
                }

                if (mode == ScriptMode.CreateOrUpdate)
                {
                    return $"""
                        DROP PROCEDURE IF EXISTS {qProc};
                        CREATE PROCEDURE {qProc}()
                        BEGIN
                            IF EXISTS (
                                SELECT 1 FROM information_schema.STATISTICS
                                WHERE TABLE_SCHEMA = '{escSchema}' AND TABLE_NAME = '{escTable}' AND INDEX_NAME = '{escIdx}'
                            ) THEN
                                DROP INDEX {quotedIndex} ON {qualifiedTable};
                            END IF;
                            CREATE {uniqueKw}INDEX {quotedIndex} ON {qualifiedTable} ({keyList});
                        END;
                        CALL {qProc}();
                        DROP PROCEDURE IF EXISTS {qProc};
                        """;
                }

                return $"""
                    DROP PROCEDURE IF EXISTS {qProc};
                    CREATE PROCEDURE {qProc}()
                    BEGIN
                        IF NOT EXISTS (
                            SELECT 1 FROM information_schema.STATISTICS
                            WHERE TABLE_SCHEMA = '{escSchema}' AND TABLE_NAME = '{escTable}' AND INDEX_NAME = '{escIdx}'
                        ) THEN
                            CREATE {uniqueKw}INDEX {quotedIndex} ON {qualifiedTable} ({keyList});
                        END IF;
                    END;
                    CALL {qProc}();
                    DROP PROCEDURE IF EXISTS {qProc};
                    """;
            }

            default:
                return $"CREATE {uniqueKw}INDEX {quotedIndex} ON {qualifiedTable} ({keyList});";
        }
    }

    public static string BuildGuardedColumnScript(
        DatabaseEngine engine,
        string schema,
        string tableName,
        ColumnDdlSpec column,
        ScriptMode mode)
    {
        var qualifiedTable = QuoteQualified(engine, schema, tableName);
        var quotedCol = Quote(engine, column.Name);
        var nullSpec = column.IsNullable ? "NULL" : "NOT NULL";

        switch (engine)
        {
            case DatabaseEngine.SqlServer:
            {
                var escTable = EscapeSqlString($"{schema}.{tableName}");
                var escCol = EscapeSqlString(column.Name);
                if (mode == ScriptMode.DropIfExists)
                {
                    return $"""
                        IF COL_LENGTH(N'{escTable}', N'{escCol}') IS NOT NULL
                        BEGIN
                            ALTER TABLE {qualifiedTable} DROP COLUMN {quotedCol};
                        END;
                        """;
                }

                var defaultClause = !string.IsNullOrWhiteSpace(column.DefaultDefinition)
                    ? $" DEFAULT {column.DefaultDefinition}"
                    : "";

                if (mode == ScriptMode.CreateOrUpdate)
                {
                    return $"""
                        IF COL_LENGTH(N'{escTable}', N'{escCol}') IS NULL
                        BEGIN
                            ALTER TABLE {qualifiedTable} ADD {quotedCol} {column.FullDataType} {nullSpec}{defaultClause};
                        END
                        ELSE
                        BEGIN
                            ALTER TABLE {qualifiedTable} ALTER COLUMN {quotedCol} {column.FullDataType} {nullSpec};
                        END;
                        """;
                }

                return $"""
                    IF COL_LENGTH(N'{escTable}', N'{escCol}') IS NULL
                    BEGIN
                        ALTER TABLE {qualifiedTable} ADD {quotedCol} {column.FullDataType} {nullSpec}{defaultClause};
                    END;
                    """;
            }

            case DatabaseEngine.PostgreSql:
            {
                if (mode == ScriptMode.DropIfExists)
                {
                    return $"ALTER TABLE {qualifiedTable} DROP COLUMN IF EXISTS {quotedCol};";
                }

                var defaultClause = !string.IsNullOrWhiteSpace(column.DefaultDefinition)
                    ? $" DEFAULT {column.DefaultDefinition}"
                    : "";

                if (mode == ScriptMode.CreateOrUpdate)
                {
                    var escSchema = EscapeSqlString(schema);
                    var escTable = EscapeSqlString(tableName);
                    var escCol = EscapeSqlString(column.Name);
                    var nullAlter = column.IsNullable ? "DROP NOT NULL" : "SET NOT NULL";
                    return $"""
                        DO $$
                        BEGIN
                            IF NOT EXISTS (
                                SELECT 1 FROM information_schema.columns
                                WHERE table_schema = '{escSchema}' AND table_name = '{escTable}' AND column_name = '{escCol}'
                            ) THEN
                                ALTER TABLE {qualifiedTable} ADD COLUMN {quotedCol} {column.FullDataType} {nullSpec}{defaultClause};
                            ELSE
                                ALTER TABLE {qualifiedTable} ALTER COLUMN {quotedCol} TYPE {column.FullDataType};
                                ALTER TABLE {qualifiedTable} ALTER COLUMN {quotedCol} {nullAlter};
                            END IF;
                        END $$;
                        """;
                }

                return $"ALTER TABLE {qualifiedTable} ADD COLUMN IF NOT EXISTS {quotedCol} {column.FullDataType} {nullSpec}{defaultClause};";
            }

            case DatabaseEngine.MariaDb:
            case DatabaseEngine.MySql:
            {
                var defaultClause = !string.IsNullOrWhiteSpace(column.DefaultDefinition)
                    ? $" DEFAULT {column.DefaultDefinition}"
                    : "";

                if (engine == DatabaseEngine.MariaDb && mode == ScriptMode.CreateIfNotExists)
                {
                    return $"ALTER TABLE {qualifiedTable} ADD COLUMN IF NOT EXISTS {quotedCol} {column.FullDataType} {nullSpec}{defaultClause};";
                }
                if (engine == DatabaseEngine.MariaDb && mode == ScriptMode.DropIfExists)
                {
                    return $"ALTER TABLE {qualifiedTable} DROP COLUMN IF EXISTS {quotedCol};";
                }

                var procName = SanitizeIdentifierPart($"__qg_col_{tableName}_{column.Name}");
                if (procName.Length > 58) procName = procName[..58];
                var qProc = QuoteQualified(engine, schema, procName);
                var escSchema = EscapeSqlString(schema);
                var escTable = EscapeSqlString(tableName);
                var escCol = EscapeSqlString(column.Name);

                if (mode == ScriptMode.DropIfExists)
                {
                    return $"""
                        DROP PROCEDURE IF EXISTS {qProc};
                        CREATE PROCEDURE {qProc}()
                        BEGIN
                            IF EXISTS (
                                SELECT 1 FROM information_schema.COLUMNS
                                WHERE TABLE_SCHEMA = '{escSchema}' AND TABLE_NAME = '{escTable}' AND COLUMN_NAME = '{escCol}'
                            ) THEN
                                ALTER TABLE {qualifiedTable} DROP COLUMN {quotedCol};
                            END IF;
                        END;
                        CALL {qProc}();
                        DROP PROCEDURE IF EXISTS {qProc};
                        """;
                }

                if (mode == ScriptMode.CreateOrUpdate)
                {
                    return $"""
                        DROP PROCEDURE IF EXISTS {qProc};
                        CREATE PROCEDURE {qProc}()
                        BEGIN
                            IF NOT EXISTS (
                                SELECT 1 FROM information_schema.COLUMNS
                                WHERE TABLE_SCHEMA = '{escSchema}' AND TABLE_NAME = '{escTable}' AND COLUMN_NAME = '{escCol}'
                            ) THEN
                                ALTER TABLE {qualifiedTable} ADD COLUMN {quotedCol} {column.FullDataType} {nullSpec}{defaultClause};
                            ELSE
                                ALTER TABLE {qualifiedTable} MODIFY COLUMN {quotedCol} {column.FullDataType} {nullSpec}{defaultClause};
                            END IF;
                        END;
                        CALL {qProc}();
                        DROP PROCEDURE IF EXISTS {qProc};
                        """;
                }

                return $"""
                    DROP PROCEDURE IF EXISTS {qProc};
                    CREATE PROCEDURE {qProc}()
                    BEGIN
                        IF NOT EXISTS (
                            SELECT 1 FROM information_schema.COLUMNS
                            WHERE TABLE_SCHEMA = '{escSchema}' AND TABLE_NAME = '{escTable}' AND COLUMN_NAME = '{escCol}'
                        ) THEN
                            ALTER TABLE {qualifiedTable} ADD COLUMN {quotedCol} {column.FullDataType} {nullSpec}{defaultClause};
                        END IF;
                    END;
                    CALL {qProc}();
                    DROP PROCEDURE IF EXISTS {qProc};
                    """;
            }

            default:
                return $"ALTER TABLE {qualifiedTable} ADD COLUMN {quotedCol} {column.FullDataType} {nullSpec};";
        }
    }

    public static string BuildGuardedTableScript(
        DatabaseEngine engine,
        string schema,
        string tableName,
        IReadOnlyList<ColumnDdlSpec> columns,
        IReadOnlyList<string> pkColumns,
        ScriptMode mode)
    {
        var qualifiedTable = QuoteQualified(engine, schema, tableName);
        if (mode == ScriptMode.DropIfExists)
        {
            return $"DROP TABLE IF EXISTS {qualifiedTable};";
        }

        var colLines = new List<string>();
        foreach (var col in columns)
        {
            var sb = new StringBuilder();
            sb.Append($"    {Quote(engine, col.Name)} {col.FullDataType}");
            if (col.IsIdentity)
            {
                sb.Append(engine switch
                {
                    DatabaseEngine.SqlServer => " IDENTITY(1,1)",
                    DatabaseEngine.MySql or DatabaseEngine.MariaDb => " AUTO_INCREMENT",
                    _ => ""
                });
            }
            sb.Append(col.IsNullable ? " NULL" : " NOT NULL");
            if (!string.IsNullOrWhiteSpace(col.DefaultDefinition) && !col.IsIdentity)
            {
                sb.Append($" DEFAULT {col.DefaultDefinition}");
            }
            colLines.Add(sb.ToString());
        }

        if (pkColumns.Count > 0)
        {
            var pkColsQuoted = string.Join(", ", pkColumns.Select(c => Quote(engine, c)));
            var pkName = Quote(engine, SanitizeIdentifierPart($"PK_{tableName}"));
            colLines.Add($"    CONSTRAINT {pkName} PRIMARY KEY ({pkColsQuoted})");
        }

        var createStmt = new StringBuilder();
        var createHeader = engine == DatabaseEngine.SqlServer
            ? $"CREATE TABLE {qualifiedTable}"
            : $"CREATE TABLE IF NOT EXISTS {qualifiedTable}";
        createStmt.AppendLine($"{createHeader} (");
        createStmt.AppendLine(string.Join(",\n", colLines));
        createStmt.Append(");");

        var output = new StringBuilder();
        if (engine == DatabaseEngine.SqlServer)
        {
            var escTable = EscapeSqlString($"{schema}.{tableName}");
            output.AppendLine($"IF OBJECT_ID(N'{escTable}', N'U') IS NULL");
            output.AppendLine("BEGIN");
            foreach (var line in createStmt.ToString().Split('\n'))
            {
                output.AppendLine($"    {line.TrimEnd('\r')}");
            }
            output.AppendLine("END;");
        }
        else
        {
            output.AppendLine(createStmt.ToString());
        }

        if (mode == ScriptMode.CreateOrUpdate && columns.Count > 0)
        {
            output.AppendLine();
            output.AppendLine("-- Ensure columns exist and match target definitions if table already existed");
            foreach (var col in columns)
            {
                if (col.IsIdentity) continue;
                output.AppendLine(BuildGuardedColumnScript(engine, schema, tableName, col, ScriptMode.CreateOrUpdate));
            }
        }

        return output.ToString().TrimEnd();
    }

    public static string BuildGuardedRoutineOrViewScript(
        DatabaseEngine engine,
        string schema,
        string objectName,
        string objectType,
        string? rawDefinition,
        ScriptMode mode)
    {
        var qualified = QuoteQualified(engine, schema, objectName);
        var kind = objectType.ToUpperInvariant() switch
        {
            "PROCEDURE" => "PROCEDURE",
            "FUNCTION" => "FUNCTION",
            _ => "VIEW"
        };

        if (mode == ScriptMode.DropIfExists)
        {
            return $"DROP {kind} IF EXISTS {qualified};";
        }

        var def = (rawDefinition ?? "").Trim();
        if (string.IsNullOrWhiteSpace(def))
        {
            def = kind switch
            {
                "PROCEDURE" => $"CREATE PROCEDURE {qualified}\nAS\nBEGIN\n    SELECT 1;\nEND;",
                "FUNCTION" => $"CREATE FUNCTION {qualified}()\nRETURNS INT\nAS\nBEGIN\n    RETURN 1;\nEND;",
                _ => $"CREATE VIEW {qualified} AS\nSELECT 1 AS sample_col;"
            };
        }

        switch (engine)
        {
            case DatabaseEngine.SqlServer:
            {
                var updated = Regex.Replace(
                    def,
                    $@"^\s*(?:CREATE(?:\s+OR\s+ALTER)?|ALTER)\s+{kind}\b",
                    $"CREATE OR ALTER {kind}",
                    RegexOptions.IgnoreCase | RegexOptions.Multiline);
                if (mode == ScriptMode.CreateIfNotExists)
                {
                    var typeCode = kind switch
                    {
                        "PROCEDURE" => "P",
                        "VIEW" => "V",
                        _ => "FN"
                    };
                    var escObj = EscapeSqlString($"{schema}.{objectName}");
                    return $"""
                        -- Guarded drop-and-create (use Create or Update for CREATE OR ALTER)
                        IF OBJECT_ID(N'{escObj}', N'{typeCode}') IS NOT NULL
                            DROP {kind} {qualified};
                        GO
                        {Regex.Replace(updated, @"^\s*CREATE\s+OR\s+ALTER\b", "CREATE", RegexOptions.IgnoreCase | RegexOptions.Multiline)}
                        """;
                }
                return updated;
            }

            case DatabaseEngine.PostgreSql:
            {
                if (kind == "VIEW")
                {
                    // pg_get_viewdef returns only the SELECT query body
                    if (!Regex.IsMatch(def, @"^\s*CREATE\b", RegexOptions.IgnoreCase))
                    {
                        def = $"CREATE OR REPLACE VIEW {qualified} AS\n{def.TrimEnd(';')};";
                    }
                    else
                    {
                        def = Regex.Replace(def, @"^\s*CREATE(?:\s+OR\s+REPLACE)?\s+VIEW\b", "CREATE OR REPLACE VIEW", RegexOptions.IgnoreCase);
                    }
                    return mode == ScriptMode.CreateIfNotExists
                        ? $"DROP VIEW IF EXISTS {qualified};\n{def}"
                        : def;
                }

                // pg_get_functiondef returns full CREATE OR REPLACE FUNCTION/PROCEDURE ...
                var normalized = Regex.Replace(
                    def,
                    $@"^\s*CREATE(?:\s+OR\s+REPLACE)?\s+{kind}\b",
                    $"CREATE OR REPLACE {kind}",
                    RegexOptions.IgnoreCase);
                if (!normalized.TrimEnd().EndsWith(';')) normalized += ";";
                return mode == ScriptMode.CreateIfNotExists
                    ? $"DROP {kind} IF EXISTS {qualified};\n{normalized}"
                    : normalized;
            }

            case DatabaseEngine.MySql:
            case DatabaseEngine.MariaDb:
            {
                // Strip DEFINER=`...`@`...` and SQL SECURITY clauses for portable guarded scripts
                var cleaned = Regex.Replace(def, @"\s+DEFINER\s*=\s*`[^`]+`@`[^`]+`", "", RegexOptions.IgnoreCase);
                cleaned = Regex.Replace(cleaned, @"\s+ALGORITHM\s*=\s*\w+", "", RegexOptions.IgnoreCase);
                if (!cleaned.TrimEnd().EndsWith(';')) cleaned += ";";

                if (kind == "VIEW")
                {
                    var viewCreate = Regex.Replace(cleaned, @"^\s*CREATE(?:\s+OR\s+REPLACE)?\s+VIEW\b", "CREATE OR REPLACE VIEW", RegexOptions.IgnoreCase);
                    return mode == ScriptMode.CreateIfNotExists
                        ? Regex.Replace(viewCreate, @"^\s*CREATE\s+OR\s+REPLACE\s+VIEW\b", "CREATE VIEW IF NOT EXISTS", RegexOptions.IgnoreCase)
                        : viewCreate;
                }

                return $"DROP {kind} IF EXISTS {qualified};\n{cleaned}";
            }

            default:
                return def;
        }
    }

    private static string EscapeSqlString(string value) => value.Replace("'", "''");
}
