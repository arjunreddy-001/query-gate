using System.Text;

namespace DbAccessManager.Services.Providers;

/// <summary>
/// Rewrites unquoted PostgreSQL identifiers (schemas, tables, views, columns) to quoted
/// identifiers when they match mixed-case or reserved-word objects in database metadata.
/// </summary>
public static class PostgresSqlIdentifierNormalizer
{
    private enum TokenKind
    {
        Whitespace,
        Comment,
        StringLiteral,
        QuotedIdentifier,
        Word,
        Parameter,
        Number,
        DoubleColon,
        Dot,
        Semicolon,
        OpenParen,
        CloseParen,
        Comma,
        Symbol
    }

    private sealed record Token(TokenKind Kind, string RawText, string Value, int Start, int End);

    private sealed class ScopeNode(ScopeNode? parent)
    {
        public ScopeNode? Parent { get; } = parent;
        public List<DbObjectInfo> Tables { get; } = [];
        public Dictionary<string, DbObjectInfo> Aliases { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Ctes { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private sealed class MetadataCatalog
    {
        private readonly Dictionary<string, List<DbObjectInfo>> _byFullKey = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, List<DbObjectInfo>> _byName = new(StringComparer.OrdinalIgnoreCase);
        public bool HasAnyQuotableIdentifier { get; }

        public MetadataCatalog(IReadOnlyList<DbObjectInfo> metadata)
        {
            foreach (var obj in metadata)
            {
                if (string.IsNullOrWhiteSpace(obj.Name)) continue;

                if (NeedsPostgresQuoting(obj.Schema) ||
                    NeedsPostgresQuoting(obj.Name) ||
                    obj.Columns.Any(NeedsPostgresQuoting) ||
                    obj.ColumnDetails.Any(c => NeedsPostgresQuoting(c.Name)))
                {
                    HasAnyQuotableIdentifier = true;
                }

                var fullKey = string.IsNullOrWhiteSpace(obj.Schema) ? obj.Name : $"{obj.Schema}.{obj.Name}";
                if (!_byFullKey.TryGetValue(fullKey, out var fullList))
                {
                    fullList = [];
                    _byFullKey[fullKey] = fullList;
                }
                fullList.Add(obj);

                if (!_byName.TryGetValue(obj.Name, out var nameList))
                {
                    nameList = [];
                    _byName[obj.Name] = nameList;
                }
                nameList.Add(obj);
            }
        }

        public DbObjectInfo? ResolveObject(string? schema, string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;

            if (!string.IsNullOrWhiteSpace(schema))
            {
                if (!_byFullKey.TryGetValue($"{schema}.{name}", out var hits) || hits.Count == 0)
                    return null;
                if (hits.Count == 1) return hits[0];

                var exact = hits.Where(h =>
                    string.Equals(h.Schema, schema, StringComparison.Ordinal) &&
                    string.Equals(h.Name, name, StringComparison.Ordinal)).ToList();
                if (exact.Count == 1) return exact[0];

                var exactName = hits.Where(h => string.Equals(h.Name, name, StringComparison.Ordinal)).ToList();
                return exactName.Count == 1 ? exactName[0] : null;
            }

            if (!_byName.TryGetValue(name, out var nameHits) || nameHits.Count == 0)
                return null;
            if (nameHits.Count == 1) return nameHits[0];

            var publicHits = nameHits.Where(h => string.Equals(h.Schema, "public", StringComparison.OrdinalIgnoreCase)).ToList();
            if (publicHits.Count == 1) return publicHits[0];

            var exactHits = (publicHits.Count > 0 ? publicHits : nameHits)
                .Where(h => string.Equals(h.Name, name, StringComparison.Ordinal))
                .ToList();
            return exactHits.Count == 1 ? exactHits[0] : null;
        }
    }

    // PostgreSQL reserved keywords that always require double-quoting when used as identifiers.
    private static readonly HashSet<string> PostgresReservedKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "ALL", "ANALYSE", "ANALYZE", "AND", "ANY", "ARRAY", "AS", "ASC", "ASYMMETRIC",
        "BOTH", "CASE", "CAST", "CHECK", "COLLATE", "COLUMN", "CONSTRAINT", "CREATE",
        "CURRENT_CATALOG", "CURRENT_DATE", "CURRENT_ROLE", "CURRENT_TIME", "CURRENT_TIMESTAMP", "CURRENT_USER",
        "DEFAULT", "DEFERRABLE", "DESC", "DISTINCT", "DO", "ELSE", "END", "EXCEPT",
        "FALSE", "FETCH", "FOR", "FOREIGN", "FROM", "GRANT", "GROUP", "HAVING",
        "IN", "INITIALLY", "INTERSECT", "INTO", "LATERAL", "LEADING", "LIMIT", "LOCALTIME", "LOCALTIMESTAMP",
        "NOT", "NULL", "OFFSET", "ON", "ONLY", "OR", "ORDER", "PLACING", "PRIMARY",
        "REFERENCES", "RETURNING", "SELECT", "SESSION_USER", "SOME", "SYMMETRIC",
        "TABLE", "THEN", "TO", "TRAILING", "TRUE", "UNION", "UNIQUE", "USER", "USING",
        "VARIADIC", "WHEN", "WHERE", "WINDOW", "WITH"
    };

    // Structural SQL keywords that must never be rewritten as unqualified column/table names.
    private static readonly HashSet<string> StructuralKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "SELECT", "FROM", "WHERE", "JOIN", "INNER", "LEFT", "RIGHT", "FULL", "OUTER", "CROSS", "NATURAL",
        "ON", "USING", "AS", "AND", "OR", "NOT", "IN", "IS", "NULL", "TRUE", "FALSE",
        "LIKE", "ILIKE", "SIMILAR", "BETWEEN", "EXISTS", "CASE", "WHEN", "THEN", "ELSE", "END",
        "GROUP", "BY", "ORDER", "ASC", "DESC", "NULLS", "FIRST", "LAST", "HAVING",
        "LIMIT", "OFFSET", "FETCH", "NEXT", "ROWS", "ROW", "ONLY",
        "UNION", "INTERSECT", "EXCEPT", "ALL", "DISTINCT", "WITH", "RECURSIVE",
        "INTO", "VALUES", "SET", "UPDATE", "DELETE", "INSERT", "RETURNING", "DEFAULT",
        "OVER", "PARTITION", "WINDOW", "FILTER", "LATERAL", "FOR", "OF", "NOWAIT", "SKIP", "LOCKED",
        "CURRENT_TIMESTAMP", "CURRENT_DATE", "CURRENT_TIME", "CURRENT_USER", "SESSION_USER", "CURRENT_CATALOG", "CURRENT_ROLE",
        "LOCALTIME", "LOCALTIMESTAMP", "USER",
        "TABLE", "VIEW", "INDEX", "TRIGGER", "FUNCTION", "PROCEDURE", "SCHEMA", "DATABASE",
        "EXPLAIN", "ANALYZE", "ANALYSE", "VERBOSE", "COSTS", "BUFFERS", "TIMING", "SUMMARY", "FORMAT",
        "BEGIN", "COMMIT", "ROLLBACK", "SAVEPOINT", "TRUNCATE", "DROP", "ALTER", "CREATE", "REPLACE", "IF",
        "CAST", "EXTRACT", "COALESCE", "NULLIF", "GREATEST", "LEAST", "ANY", "SOME", "ARRAY",
        "PRIMARY", "KEY", "FOREIGN", "REFERENCES", "CONSTRAINT", "UNIQUE", "CHECK", "COLLATE",
        "ADD", "COLUMN", "RENAME", "TO", "CASCADE", "RESTRICT", "CONFLICT", "NOTHING", "EXCLUDED"
    };

    // Clause keywords that terminate a FROM/JOIN table item and cannot be an implicit table alias.
    private static readonly HashSet<string> ClauseBoundaryKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "WHERE", "JOIN", "INNER", "LEFT", "RIGHT", "FULL", "OUTER", "CROSS", "NATURAL",
        "ON", "USING", "GROUP", "ORDER", "HAVING", "LIMIT", "OFFSET", "FETCH",
        "UNION", "INTERSECT", "EXCEPT", "WINDOW", "FOR", "SET", "VALUES", "RETURNING",
        "INTO", "FROM", "AS", "AND", "OR", "WHEN", "THEN", "ELSE", "END"
    };

    private static readonly HashSet<string> TypeValueKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "TIMESTAMP", "TIMESTAMPTZ", "DATE", "TIME", "TIMETZ", "INTERVAL"
    };

    private static readonly HashSet<string> FunctionFromKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "EXTRACT", "SUBSTRING", "TRIM", "POSITION", "OVERLAY"
    };

    public static bool NeedsPostgresQuoting(string? identifier)
    {
        if (string.IsNullOrEmpty(identifier)) return false;
        if (PostgresReservedKeywords.Contains(identifier)) return true;

        var first = identifier[0];
        if (!((first >= 'a' && first <= 'z') || first == '_'))
        {
            return true;
        }

        for (var i = 1; i < identifier.Length; i++)
        {
            var c = identifier[i];
            if (!((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_' || c == '$'))
            {
                return true;
            }
        }

        return false;
    }

    public static string QuoteIdentifier(string identifier) =>
        "\"" + identifier.Replace("\"", "\"\"") + "\"";

    public static string Normalize(string sql, IReadOnlyList<DbObjectInfo> metadata)
    {
        if (string.IsNullOrWhiteSpace(sql) || metadata.Count == 0) return sql;

        var catalog = new MetadataCatalog(metadata);
        if (!catalog.HasAnyQuotableIdentifier) return sql;

        var tokens = Tokenize(sql);
        if (tokens.Count == 0) return sql;

        var sb = new StringBuilder(sql.Length + 16);
        var stmtStart = 0;

        for (var i = 0; i <= tokens.Count; i++)
        {
            if (i == tokens.Count || tokens[i].Kind == TokenKind.Semicolon)
            {
                var stmtEnd = i < tokens.Count ? i + 1 : i;
                AppendNormalizedStatement(sb, tokens, stmtStart, stmtEnd, catalog);
                stmtStart = stmtEnd;
            }
        }

        return sb.ToString();
    }

    private static void AppendNormalizedStatement(
        StringBuilder sb,
        List<Token> allTokens,
        int startIdx,
        int endIdx,
        MetadataCatalog catalog)
    {
        var nonTriviaIndices = new List<int>();
        for (var i = startIdx; i < endIdx; i++)
        {
            if (allTokens[i].Kind is not (TokenKind.Whitespace or TokenKind.Comment))
            {
                nonTriviaIndices.Add(i);
            }
        }

        if (nonTriviaIndices.Count == 0 || ShouldSkipStatementRewrite(allTokens, nonTriviaIndices))
        {
            for (var i = startIdx; i < endIdx; i++) sb.Append(allTokens[i].RawText);
            return;
        }

        // Pass 1: Build scope tree, CTEs, table references, aliases, and alias-definition positions.
        var rootScope = new ScopeNode(null);
        var scopeByNonTriviaPos = new ScopeNode[nonTriviaIndices.Count];
        var aliasDefPositions = new HashSet<int>();
        CollectScopesAndSources(allTokens, nonTriviaIndices, catalog, rootScope, scopeByNonTriviaPos, aliasDefPositions);

        // Pass 2: Determine replacements for unquoted identifiers.
        var replacements = new Dictionary<int, string>();
        var inTableRef = false;
        var inFromList = false;
        var expectDdlTarget = false;

        for (var pos = 0; pos < nonTriviaIndices.Count; pos++)
        {
            var tokIdx = nonTriviaIndices[pos];
            var tok = allTokens[tokIdx];
            var prev = pos > 0 ? allTokens[nonTriviaIndices[pos - 1]] : null;
            var next = pos + 1 < nonTriviaIndices.Count ? allTokens[nonTriviaIndices[pos + 1]] : null;
            var scope = scopeByNonTriviaPos[pos];

            if (tok.Kind == TokenKind.Semicolon)
            {
                inTableRef = false;
                inFromList = false;
                expectDdlTarget = false;
                continue;
            }

            // Handle 3-part qualified reference: schema . table . column
            if (pos + 4 < nonTriviaIndices.Count &&
                allTokens[nonTriviaIndices[pos + 1]].Kind == TokenKind.Dot &&
                allTokens[nonTriviaIndices[pos + 3]].Kind == TokenKind.Dot &&
                tok.Kind is TokenKind.Word or TokenKind.QuotedIdentifier &&
                allTokens[nonTriviaIndices[pos + 2]].Kind is TokenKind.Word or TokenKind.QuotedIdentifier &&
                allTokens[nonTriviaIndices[pos + 4]].Kind is TokenKind.Word or TokenKind.QuotedIdentifier &&
                prev?.Kind != TokenKind.Dot && prev?.Kind != TokenKind.DoubleColon)
            {
                var midIdx = nonTriviaIndices[pos + 2];
                var colIdx = nonTriviaIndices[pos + 4];
                var midTok = allTokens[midIdx];
                var colTok = allTokens[colIdx];
                var schemaObj3 = catalog.ResolveObject(tok.Value, midTok.Value);
                if (schemaObj3 is not null)
                {
                    if (tok.Kind == TokenKind.Word && NeedsPostgresQuoting(schemaObj3.Schema))
                    {
                        replacements[tokIdx] = QuoteIdentifier(schemaObj3.Schema);
                    }
                    if (midTok.Kind == TokenKind.Word && NeedsPostgresQuoting(schemaObj3.Name))
                    {
                        replacements[midIdx] = QuoteIdentifier(schemaObj3.Name);
                    }
                    var col3 = ResolveColumn([schemaObj3], colTok.Value);
                    if (col3 is not null && colTok.Kind == TokenKind.Word && NeedsPostgresQuoting(col3))
                    {
                        replacements[colIdx] = QuoteIdentifier(col3);
                    }
                    inTableRef = false;
                    pos += 4;
                    continue;
                }
            }

            // Handle qualified pair: left . right
            if (pos + 2 < nonTriviaIndices.Count &&
                allTokens[nonTriviaIndices[pos + 1]].Kind == TokenKind.Dot &&
                tok.Kind is TokenKind.Word or TokenKind.QuotedIdentifier &&
                allTokens[nonTriviaIndices[pos + 2]].Kind is TokenKind.Word or TokenKind.QuotedIdentifier)
            {
                var leftIdx = tokIdx;
                var rightIdx = nonTriviaIndices[pos + 2];
                var right = allTokens[rightIdx];

                if (prev?.Kind != TokenKind.Dot && prev?.Kind != TokenKind.DoubleColon)
                {
                    var isAliasQualified = !inTableRef && ResolveAliasTarget(scope, tok.Value) is not null;
                    var schemaObj = !isAliasQualified ? catalog.ResolveObject(tok.Value, right.Value) : null;

                    if (schemaObj is not null && (inTableRef || !IsTableSourceAliasConflict(scope, tok.Value)))
                    {
                        if (tok.Kind == TokenKind.Word && NeedsPostgresQuoting(schemaObj.Schema))
                        {
                            replacements[leftIdx] = QuoteIdentifier(schemaObj.Schema);
                        }
                        if (right.Kind == TokenKind.Word && NeedsPostgresQuoting(schemaObj.Name))
                        {
                            replacements[rightIdx] = QuoteIdentifier(schemaObj.Name);
                        }
                    }
                    else
                    {
                        var targetTable = ResolveAliasOrTable(scope, tok.Value);
                        if (targetTable is not null)
                        {
                            var isExplicitAlias = scope.Aliases.TryGetValue(tok.Value, out var aliased) &&
                                                  !string.Equals(tok.Value, aliased.Name, StringComparison.OrdinalIgnoreCase);

                            if (!isExplicitAlias && tok.Kind == TokenKind.Word && NeedsPostgresQuoting(targetTable.Name))
                            {
                                replacements[leftIdx] = QuoteIdentifier(targetTable.Name);
                            }

                            var canonicalCol = ResolveColumn([targetTable], right.Value);
                            if (canonicalCol is not null && right.Kind == TokenKind.Word && NeedsPostgresQuoting(canonicalCol))
                            {
                                replacements[rightIdx] = QuoteIdentifier(canonicalCol);
                            }
                        }
                    }
                }

                inTableRef = false;
                pos += 2;
                continue;
            }

            // Track table-reference contexts
            if (tok.Kind == TokenKind.Word)
            {
                if (IsTableIntroducingKeyword(allTokens, nonTriviaIndices, pos))
                {
                    inTableRef = true;
                    if (tok.Value.Equals("FROM", StringComparison.OrdinalIgnoreCase))
                    {
                        inFromList = true;
                    }
                    expectDdlTarget = tok.Value.Equals("TRUNCATE", StringComparison.OrdinalIgnoreCase) ||
                                      tok.Value.Equals("ALTER", StringComparison.OrdinalIgnoreCase) ||
                                      tok.Value.Equals("DROP", StringComparison.OrdinalIgnoreCase);
                    continue;
                }

                if (expectDdlTarget && tok.Value.Equals("TABLE", StringComparison.OrdinalIgnoreCase) ||
                    expectDdlTarget && tok.Value.Equals("VIEW", StringComparison.OrdinalIgnoreCase))
                {
                    inTableRef = true;
                    expectDdlTarget = false;
                    continue;
                }

                if (expectDdlTarget && (tok.Value.Equals("IF", StringComparison.OrdinalIgnoreCase) ||
                                        tok.Value.Equals("EXISTS", StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                if (ClauseBoundaryKeywords.Contains(tok.Value) &&
                    !tok.Value.Equals("FROM", StringComparison.OrdinalIgnoreCase) &&
                    !tok.Value.Equals("JOIN", StringComparison.OrdinalIgnoreCase) &&
                    !tok.Value.Equals("INTO", StringComparison.OrdinalIgnoreCase))
                {
                    inTableRef = false;
                    if (!tok.Value.Equals("AS", StringComparison.OrdinalIgnoreCase))
                    {
                        inFromList = false;
                    }
                }
            }
            else if (tok.Kind == TokenKind.Comma)
            {
                if (inFromList) inTableRef = true;
                continue;
            }
            else if (tok.Kind == TokenKind.CloseParen)
            {
                inTableRef = false;
                inFromList = false;
                continue;
            }
            else if (tok.Kind != TokenKind.QuotedIdentifier)
            {
                inTableRef = false;
                continue;
            }

            if (tok.Kind == TokenKind.QuotedIdentifier)
            {
                inTableRef = false;
                continue;
            }

            // Standalone unquoted Word token
            var wasInTableRef = inTableRef;
            inTableRef = false;

            if (aliasDefPositions.Contains(pos)) continue;
            if (prev?.Kind is TokenKind.DoubleColon or TokenKind.Dot) continue;
            if (prev is { Kind: TokenKind.Word } && prev.Value.Equals("AS", StringComparison.OrdinalIgnoreCase)) continue;
            if (IsContextualKeyword(tok.Value, prev, next)) continue;

            if (wasInTableRef)
            {
                if (IsCteInScope(scope, tok.Value)) continue;
                var obj = catalog.ResolveObject(null, tok.Value);
                if (obj is not null && NeedsPostgresQuoting(obj.Name))
                {
                    replacements[tokIdx] = QuoteIdentifier(obj.Name);
                }
            }
            else
            {
                if (next?.Kind == TokenKind.OpenParen) continue;
                var canonicalCol = ResolveColumnInScopeChain(scope, tok.Value);
                if (canonicalCol is not null && NeedsPostgresQuoting(canonicalCol))
                {
                    replacements[tokIdx] = QuoteIdentifier(canonicalCol);
                }
            }
        }

        for (var i = startIdx; i < endIdx; i++)
        {
            sb.Append(replacements.TryGetValue(i, out var replacement) ? replacement : allTokens[i].RawText);
        }
    }

    private static bool ShouldSkipStatementRewrite(List<Token> allTokens, List<int> nonTriviaIndices)
    {
        var idx = 0;
        var first = allTokens[nonTriviaIndices[idx]];
        if (first.Kind != TokenKind.Word) return false;

        if (first.Value.Equals("CREATE", StringComparison.OrdinalIgnoreCase) ||
            first.Value.Equals("DO", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (first.Value.Equals("EXPLAIN", StringComparison.OrdinalIgnoreCase))
        {
            idx++;
            if (idx < nonTriviaIndices.Count && allTokens[nonTriviaIndices[idx]].Kind == TokenKind.OpenParen)
            {
                var depth = 1;
                idx++;
                while (idx < nonTriviaIndices.Count && depth > 0)
                {
                    var k = allTokens[nonTriviaIndices[idx]].Kind;
                    if (k == TokenKind.OpenParen) depth++;
                    else if (k == TokenKind.CloseParen) depth--;
                    idx++;
                }
            }
            while (idx < nonTriviaIndices.Count &&
                   allTokens[nonTriviaIndices[idx]].Kind == TokenKind.Word &&
                   allTokens[nonTriviaIndices[idx]].Value.ToUpperInvariant() is
                       "ANALYZE" or "ANALYSE" or "VERBOSE" or "COSTS" or "SETTINGS" or "GENERIC_PLAN" or "BUFFERS" or "WAL" or "TIMING" or "SUMMARY")
            {
                idx++;
            }

            if (idx < nonTriviaIndices.Count && allTokens[nonTriviaIndices[idx]].Kind == TokenKind.Word)
            {
                var innerFirst = allTokens[nonTriviaIndices[idx]].Value;
                if (innerFirst.Equals("CREATE", StringComparison.OrdinalIgnoreCase) ||
                    innerFirst.Equals("DO", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static void CollectScopesAndSources(
        List<Token> allTokens,
        List<int> nonTriviaIndices,
        MetadataCatalog catalog,
        ScopeNode rootScope,
        ScopeNode[] scopeByPos,
        HashSet<int> aliasDefPositions)
    {
        var current = rootScope;
        var inTableRef = false;
        var inFromList = false;
        var expectDdlTarget = false;
        var expectingWithCteName = false;

        for (var pos = 0; pos < nonTriviaIndices.Count; pos++)
        {
            var tok = allTokens[nonTriviaIndices[pos]];
            scopeByPos[pos] = current;

            if (tok.Kind == TokenKind.OpenParen)
            {
                inTableRef = false;
                inFromList = false;
                expectDdlTarget = false;
                current = new ScopeNode(current);
                continue;
            }

            if (tok.Kind == TokenKind.CloseParen)
            {
                inTableRef = false;
                inFromList = false;
                expectDdlTarget = false;
                if (current.Parent is not null) current = current.Parent;
                continue;
            }

            if (pos == 0 && tok.Kind == TokenKind.Word && tok.Value.Equals("WITH", StringComparison.OrdinalIgnoreCase))
            {
                expectingWithCteName = true;
                continue;
            }

            if (expectingWithCteName)
            {
                if (tok.Kind == TokenKind.Word && tok.Value.Equals("RECURSIVE", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (tok.Kind is TokenKind.Word or TokenKind.QuotedIdentifier &&
                    pos + 1 < nonTriviaIndices.Count)
                {
                    var lookPos = pos + 1;
                    // Optional CTE column list: WITH cte(a, b) AS (...)
                    if (allTokens[nonTriviaIndices[lookPos]].Kind == TokenKind.OpenParen)
                    {
                        var depth = 1;
                        lookPos++;
                        while (lookPos < nonTriviaIndices.Count && depth > 0)
                        {
                            var k = allTokens[nonTriviaIndices[lookPos]].Kind;
                            if (k == TokenKind.OpenParen) depth++;
                            else if (k == TokenKind.CloseParen) depth--;
                            lookPos++;
                        }
                    }

                    if (lookPos < nonTriviaIndices.Count &&
                        allTokens[nonTriviaIndices[lookPos]].Kind == TokenKind.Word &&
                        allTokens[nonTriviaIndices[lookPos]].Value.Equals("AS", StringComparison.OrdinalIgnoreCase))
                    {
                        current.Ctes.Add(tok.Value);
                        expectingWithCteName = false;
                        continue;
                    }
                }

                expectingWithCteName = false;
            }

            // Detect additional CTEs after `), cte2 AS (` at root scope
            if (current == rootScope && tok.Kind == TokenKind.Comma &&
                pos > 0 && allTokens[nonTriviaIndices[pos - 1]].Kind == TokenKind.CloseParen &&
                pos + 2 < nonTriviaIndices.Count &&
                allTokens[nonTriviaIndices[pos + 1]].Kind is TokenKind.Word or TokenKind.QuotedIdentifier &&
                allTokens[nonTriviaIndices[pos + 2]].Kind == TokenKind.Word &&
                allTokens[nonTriviaIndices[pos + 2]].Value.Equals("AS", StringComparison.OrdinalIgnoreCase))
            {
                current.Ctes.Add(allTokens[nonTriviaIndices[pos + 1]].Value);
                continue;
            }

            if (inTableRef && tok.Kind is TokenKind.Word or TokenKind.QuotedIdentifier)
            {
                if (expectDdlTarget && (tok.Value.Equals("TABLE", StringComparison.OrdinalIgnoreCase) ||
                                        tok.Value.Equals("VIEW", StringComparison.OrdinalIgnoreCase) ||
                                        tok.Value.Equals("IF", StringComparison.OrdinalIgnoreCase) ||
                                        tok.Value.Equals("EXISTS", StringComparison.OrdinalIgnoreCase)))
                {
                    if (tok.Value.Equals("TABLE", StringComparison.OrdinalIgnoreCase) ||
                        tok.Value.Equals("VIEW", StringComparison.OrdinalIgnoreCase))
                    {
                        expectDdlTarget = false;
                    }
                    continue;
                }

                expectDdlTarget = false;
                DbObjectInfo? matched = null;
                var endPos = pos;

                if (pos + 2 < nonTriviaIndices.Count &&
                    allTokens[nonTriviaIndices[pos + 1]].Kind == TokenKind.Dot &&
                    allTokens[nonTriviaIndices[pos + 2]].Kind is TokenKind.Word or TokenKind.QuotedIdentifier)
                {
                    var rightTok = allTokens[nonTriviaIndices[pos + 2]];
                    matched = catalog.ResolveObject(tok.Value, rightTok.Value);
                    endPos = pos + 2;
                    scopeByPos[pos + 1] = current;
                    scopeByPos[pos + 2] = current;
                }
                else if (!IsCteInScope(current, tok.Value) && !StructuralKeywords.Contains(tok.Value))
                {
                    matched = catalog.ResolveObject(null, tok.Value);
                }

                inTableRef = false;

                if (matched is not null)
                {
                    if (!current.Tables.Contains(matched))
                    {
                        current.Tables.Add(matched);
                    }
                    current.Aliases.TryAdd(matched.Name, matched);

                    // Check optional alias: [AS] aliasName
                    var aliasPos = endPos + 1;
                    if (aliasPos < nonTriviaIndices.Count &&
                        allTokens[nonTriviaIndices[aliasPos]].Kind == TokenKind.Word &&
                        allTokens[nonTriviaIndices[aliasPos]].Value.Equals("AS", StringComparison.OrdinalIgnoreCase))
                    {
                        aliasPos++;
                    }

                    if (aliasPos < nonTriviaIndices.Count)
                    {
                        var candidate = allTokens[nonTriviaIndices[aliasPos]];
                        if (candidate.Kind is TokenKind.Word or TokenKind.QuotedIdentifier &&
                            !(candidate.Kind == TokenKind.Word && ClauseBoundaryKeywords.Contains(candidate.Value)))
                        {
                            current.Aliases[candidate.Value] = matched;
                            aliasDefPositions.Add(aliasPos);
                        }
                    }
                }

                pos = endPos;
                continue;
            }

            if (tok.Kind == TokenKind.Word)
            {
                if (IsTableIntroducingKeyword(allTokens, nonTriviaIndices, pos))
                {
                    inTableRef = true;
                    if (tok.Value.Equals("FROM", StringComparison.OrdinalIgnoreCase))
                    {
                        inFromList = true;
                    }
                    expectDdlTarget = tok.Value.Equals("TRUNCATE", StringComparison.OrdinalIgnoreCase) ||
                                      tok.Value.Equals("ALTER", StringComparison.OrdinalIgnoreCase) ||
                                      tok.Value.Equals("DROP", StringComparison.OrdinalIgnoreCase);
                    continue;
                }

                if (ClauseBoundaryKeywords.Contains(tok.Value) &&
                    !tok.Value.Equals("AS", StringComparison.OrdinalIgnoreCase))
                {
                    inTableRef = false;
                    inFromList = false;
                }
            }
            else if (tok.Kind == TokenKind.Comma)
            {
                if (inFromList) inTableRef = true;
            }
        }
    }

    private static bool IsTableIntroducingKeyword(List<Token> allTokens, List<int> nonTriviaIndices, int pos)
    {
        var tok = allTokens[nonTriviaIndices[pos]];
        if (tok.Kind != TokenKind.Word) return false;

        var upper = tok.Value.ToUpperInvariant();
        var prev = pos > 0 ? allTokens[nonTriviaIndices[pos - 1]] : null;

        switch (upper)
        {
            case "FROM":
                // Skip FROM inside EXTRACT(YEAR FROM col), TRIM(... FROM col), SUBSTRING(... FROM ...)
                if (pos >= 2)
                {
                    for (var back = pos - 1; back >= 0; back--)
                    {
                        var k = allTokens[nonTriviaIndices[back]].Kind;
                        if (k == TokenKind.CloseParen) break;
                        if (k == TokenKind.OpenParen)
                        {
                            if (back > 0 && allTokens[nonTriviaIndices[back - 1]].Kind == TokenKind.Word &&
                                FunctionFromKeywords.Contains(allTokens[nonTriviaIndices[back - 1]].Value))
                            {
                                return false;
                            }
                            break;
                        }
                    }
                }
                return true;
            case "JOIN" or "INTO":
                return true;
            case "UPDATE":
                return !(prev is { Kind: TokenKind.Word } && prev.Value.Equals("FOR", StringComparison.OrdinalIgnoreCase));
            case "TRUNCATE" or "ALTER" or "DROP":
                return true;
            default:
                return false;
        }
    }

    private static bool IsContextualKeyword(string word, Token? prev, Token? next)
    {
        if (StructuralKeywords.Contains(word)) return true;

        if (word.Equals("LEVEL", StringComparison.OrdinalIgnoreCase) &&
            prev is { Kind: TokenKind.Word } &&
            prev.Value.Equals("ISOLATION", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (TypeValueKeywords.Contains(word))
        {
            if (next?.Kind == TokenKind.StringLiteral) return true;
            if (next is { Kind: TokenKind.Word } &&
                (next.Value.Equals("WITH", StringComparison.OrdinalIgnoreCase) ||
                 next.Value.Equals("WITHOUT", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsCteInScope(ScopeNode? scope, string name)
    {
        for (var s = scope; s is not null; s = s.Parent)
        {
            if (s.Ctes.Contains(name)) return true;
        }
        return false;
    }

    private static bool IsTableSourceAliasConflict(ScopeNode scope, string name)
    {
        return scope.Aliases.TryGetValue(name, out var aliased) &&
               !string.Equals(aliased.Schema, name, StringComparison.OrdinalIgnoreCase);
    }

    private static DbObjectInfo? ResolveAliasTarget(ScopeNode? scope, string alias)
    {
        for (var s = scope; s is not null; s = s.Parent)
        {
            if (s.Aliases.TryGetValue(alias, out var obj))
                return obj;
        }
        return null;
    }

    private static DbObjectInfo? ResolveAliasOrTable(ScopeNode? scope, string identifier)
    {
        for (var s = scope; s is not null; s = s.Parent)
        {
            if (s.Aliases.TryGetValue(identifier, out var obj))
                return obj;

            var tableMatch = s.Tables.FirstOrDefault(t => string.Equals(t.Name, identifier, StringComparison.OrdinalIgnoreCase));
            if (tableMatch is not null)
                return tableMatch;
        }
        return null;
    }

    private static string? ResolveColumnInScopeChain(ScopeNode? scope, string colName)
    {
        for (var s = scope; s is not null; s = s.Parent)
        {
            if (s.Tables.Count == 0) continue;
            var resolved = ResolveColumn(s.Tables, colName);
            if (resolved is not null) return resolved;
        }
        return null;
    }

    private static string? ResolveColumn(IEnumerable<DbObjectInfo> tables, string colName)
    {
        var exactMatches = new HashSet<string>(StringComparer.Ordinal);
        var caseInsensitiveMatches = new HashSet<string>(StringComparer.Ordinal);

        foreach (var table in tables)
        {
            IEnumerable<string> cols = table.ColumnDetails.Count > 0
                ? table.ColumnDetails.Select(c => c.Name)
                : table.Columns;

            foreach (var col in cols)
            {
                if (string.Equals(col, colName, StringComparison.Ordinal))
                {
                    exactMatches.Add(col);
                }
                else if (string.Equals(col, colName, StringComparison.OrdinalIgnoreCase))
                {
                    caseInsensitiveMatches.Add(col);
                }
            }
        }

        if (exactMatches.Count == 1) return exactMatches.First();
        if (exactMatches.Count > 1) return null;
        return caseInsensitiveMatches.Count == 1 ? caseInsensitiveMatches.First() : null;
    }

    private static List<Token> Tokenize(string sql)
    {
        var tokens = new List<Token>();
        var i = 0;

        while (i < sql.Length)
        {
            var start = i;
            var c = sql[i];
            var next = i + 1 < sql.Length ? sql[i + 1] : '\0';

            if (char.IsWhiteSpace(c))
            {
                i++;
                while (i < sql.Length && char.IsWhiteSpace(sql[i])) i++;
                tokens.Add(new Token(TokenKind.Whitespace, sql[start..i], sql[start..i], start, i));
                continue;
            }

            // Line comment: -- ...
            if (c == '-' && next == '-')
            {
                i += 2;
                while (i < sql.Length && sql[i] != '\n') i++;
                tokens.Add(new Token(TokenKind.Comment, sql[start..i], sql[start..i], start, i));
                continue;
            }

            // Block comment: /* ... */ (supports PostgreSQL nested block comments)
            if (c == '/' && next == '*')
            {
                i += 2;
                var depth = 1;
                while (i < sql.Length && depth > 0)
                {
                    if (sql[i] == '/' && i + 1 < sql.Length && sql[i + 1] == '*')
                    {
                        depth++;
                        i += 2;
                    }
                    else if (sql[i] == '*' && i + 1 < sql.Length && sql[i + 1] == '/')
                    {
                        depth--;
                        i += 2;
                    }
                    else
                    {
                        i++;
                    }
                }
                tokens.Add(new Token(TokenKind.Comment, sql[start..i], sql[start..i], start, i));
                continue;
            }

            // PostgreSQL escape string literal: E'...'
            if ((c == 'e' || c == 'E') && next == '\'')
            {
                i += 2;
                while (i < sql.Length)
                {
                    if (sql[i] == '\\' && i + 1 < sql.Length)
                    {
                        i += 2;
                        continue;
                    }
                    if (sql[i] == '\'')
                    {
                        if (i + 1 < sql.Length && sql[i + 1] == '\'')
                        {
                            i += 2;
                            continue;
                        }
                        i++;
                        break;
                    }
                    i++;
                }
                tokens.Add(new Token(TokenKind.StringLiteral, sql[start..i], sql[start..i], start, i));
                continue;
            }

            // Dollar-quoted string literal: $$...$$ or $tag$...$tag$
            if (c == '$' && TryMatchDollarTag(sql, i, out var dollarTag))
            {
                var bodyStart = i + dollarTag.Length;
                var closeIdx = sql.IndexOf(dollarTag, bodyStart, StringComparison.Ordinal);
                i = closeIdx >= 0 ? closeIdx + dollarTag.Length : sql.Length;
                tokens.Add(new Token(TokenKind.StringLiteral, sql[start..i], sql[start..i], start, i));
                continue;
            }

            // Standard string literal: '...'
            if (c == '\'')
            {
                i++;
                while (i < sql.Length)
                {
                    if (sql[i] == '\'')
                    {
                        if (i + 1 < sql.Length && sql[i + 1] == '\'')
                        {
                            i += 2;
                            continue;
                        }
                        i++;
                        break;
                    }
                    i++;
                }
                tokens.Add(new Token(TokenKind.StringLiteral, sql[start..i], sql[start..i], start, i));
                continue;
            }

            // Double-quoted identifier: "..."
            if (c == '"')
            {
                i++;
                var valueSb = new StringBuilder();
                while (i < sql.Length)
                {
                    if (sql[i] == '"')
                    {
                        if (i + 1 < sql.Length && sql[i + 1] == '"')
                        {
                            valueSb.Append('"');
                            i += 2;
                            continue;
                        }
                        i++;
                        break;
                    }
                    valueSb.Append(sql[i++]);
                }
                tokens.Add(new Token(TokenKind.QuotedIdentifier, sql[start..i], valueSb.ToString(), start, i));
                continue;
            }

            // Template parameter: {{param}}
            if (c == '{' && next == '{')
            {
                var closeIdx = sql.IndexOf("}}", i + 2, StringComparison.Ordinal);
                if (closeIdx >= 0)
                {
                    i = closeIdx + 2;
                    tokens.Add(new Token(TokenKind.Parameter, sql[start..i], sql[start..i], start, i));
                    continue;
                }
            }

            // Type cast ::
            if (c == ':' && next == ':')
            {
                i += 2;
                tokens.Add(new Token(TokenKind.DoubleColon, "::", "::", start, i));
                continue;
            }

            // Named parameter :param or @param
            if ((c == ':' || c == '@') && i + 1 < sql.Length && (char.IsLetter(next) || next == '_'))
            {
                i += 2;
                while (i < sql.Length && (char.IsLetterOrDigit(sql[i]) || sql[i] == '_')) i++;
                tokens.Add(new Token(TokenKind.Parameter, sql[start..i], sql[start..i], start, i));
                continue;
            }

            // Unquoted word / identifier
            if (char.IsLetter(c) || c == '_')
            {
                i++;
                while (i < sql.Length && (char.IsLetterOrDigit(sql[i]) || sql[i] == '_' || sql[i] == '$')) i++;
                var word = sql[start..i];
                tokens.Add(new Token(TokenKind.Word, word, word, start, i));
                continue;
            }

            // Numeric literal
            if (char.IsDigit(c))
            {
                i++;
                while (i < sql.Length && (char.IsLetterOrDigit(sql[i]) || sql[i] == '.')) i++;
                tokens.Add(new Token(TokenKind.Number, sql[start..i], sql[start..i], start, i));
                continue;
            }

            i++;
            var kind = c switch
            {
                '.' => TokenKind.Dot,
                ';' => TokenKind.Semicolon,
                '(' => TokenKind.OpenParen,
                ')' => TokenKind.CloseParen,
                ',' => TokenKind.Comma,
                _ => TokenKind.Symbol
            };
            tokens.Add(new Token(kind, sql[start..i], sql[start..i], start, i));
        }

        return tokens;
    }

    private static bool TryMatchDollarTag(string sql, int index, out string tag)
    {
        tag = "";
        if (index >= sql.Length || sql[index] != '$') return false;
        var end = index + 1;
        if (end < sql.Length && sql[end] == '$')
        {
            tag = "$$";
            return true;
        }
        if (end < sql.Length && (char.IsLetter(sql[end]) || sql[end] == '_'))
        {
            end++;
            while (end < sql.Length && (char.IsLetterOrDigit(sql[end]) || sql[end] == '_')) end++;
            if (end < sql.Length && sql[end] == '$')
            {
                tag = sql.Substring(index, end - index + 1);
                return true;
            }
        }
        return false;
    }
}
