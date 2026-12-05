using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;
using DbAccessManager.Data;
using DbAccessManager.Services;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace DbAccessManager.Security;

public sealed record GatedStatement(
    string Type,
    string? Permission,
    string Preview,
    bool IsNestedDefinition = false,
    string? TargetObject = null);

public sealed record ObjectRequirement(
    string Permission,
    string? Schema,
    string ObjectName,
    bool IsNestedDefinition = false)
{
    public string TargetDisplay => ObjectScope.Format(Schema, ObjectName);
    public override string ToString() => $"{Permission} on {TargetDisplay}";
}

public sealed class GateAnalysis
{
    public bool Parsed { get; init; }
    public List<string> Batches { get; } = [];
    public List<int> BatchOffsets { get; } = [];
    public List<GatedStatement> Statements { get; } = [];
    public HashSet<string> Requirements { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<ObjectRequirement> ObjectRequirements { get; } = [];
    public List<string> HardDenials { get; } = [];
    public List<string> ParseErrors { get; } = [];
    public List<string> UnfilteredWrites { get; } = [];
    public List<string> TopLevelUnfilteredWrites { get; } = [];

    public bool HasHardDenial => HardDenials.Count > 0 || ParseErrors.Count > 0;
    public IEnumerable<string> StatementTypes => Statements.Select(s => s.Type).Distinct();
    public bool IsReadOnly => !Requirements.Any(Perm.Writes.Contains);
    public bool HasMutatingStatements =>
        Requirements.Any(r => string.Equals(r, Perm.Insert, StringComparison.OrdinalIgnoreCase) ||
                              string.Equals(r, Perm.Update, StringComparison.OrdinalIgnoreCase) ||
                              string.Equals(r, Perm.Delete, StringComparison.OrdinalIgnoreCase) ||
                              string.Equals(r, Perm.Drop, StringComparison.OrdinalIgnoreCase) ||
                              string.Equals(r, Perm.Truncate, StringComparison.OrdinalIgnoreCase)) ||
        Statements.Any(s => s.Type is "INSERT" or "UPDATE" or "DELETE" or "DROP" or "TRUNCATE" or "REPLACE" ||
                            s.Type.StartsWith("Drop", StringComparison.OrdinalIgnoreCase));

    public void AddObjectRequirement(string permission, string? schema, string objectName, bool isNestedDefinition = false)
    {
        if (string.IsNullOrWhiteSpace(objectName)) return;
        var (s, obj) = ObjectScope.Parse(string.IsNullOrEmpty(schema) ? objectName : $"{schema}.{objectName}");
        if (string.IsNullOrEmpty(obj)) return;
        if (obj.StartsWith('#') || obj.StartsWith('@')) return;

        var existingIndex = ObjectRequirements.FindIndex(o =>
            string.Equals(o.Permission, permission, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(o.Schema, s, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(o.ObjectName, obj, StringComparison.OrdinalIgnoreCase));

        if (existingIndex < 0)
        {
            ObjectRequirements.Add(new ObjectRequirement(permission, s, obj, isNestedDefinition));
        }
        else if (!isNestedDefinition && ObjectRequirements[existingIndex].IsNestedDefinition)
        {
            ObjectRequirements[existingIndex] = new ObjectRequirement(permission, s, obj, false);
        }
    }

    public GateAnalysis Clone()
    {
        var clone = new GateAnalysis { Parsed = Parsed };
        clone.Batches.AddRange(Batches);
        clone.BatchOffsets.AddRange(BatchOffsets);
        clone.Statements.AddRange(Statements);
        foreach (var req in Requirements) clone.Requirements.Add(req);
        clone.ObjectRequirements.AddRange(ObjectRequirements);
        clone.HardDenials.AddRange(HardDenials);
        clone.ParseErrors.AddRange(ParseErrors);
        clone.UnfilteredWrites.AddRange(UnfilteredWrites);
        clone.TopLevelUnfilteredWrites.AddRange(TopLevelUnfilteredWrites);
        return clone;
    }
}

public sealed partial class SqlGate(IMemoryCache? cache = null)
{
    private readonly ConcurrentDictionary<string, GateAnalysis> _localCache = new();

    private static readonly HashSet<string> HarmlessTypes = new(StringComparer.Ordinal)
    {
        nameof(DeclareVariableStatement), nameof(SetVariableStatement), nameof(PrintStatement),
        nameof(IfStatement), nameof(WhileStatement), nameof(BeginEndBlockStatement), nameof(ReturnStatement),
        nameof(TryCatchStatement), nameof(BreakStatement), nameof(ContinueStatement),
        nameof(BeginTransactionStatement), nameof(CommitTransactionStatement), nameof(RollbackTransactionStatement),
        nameof(SaveTransactionStatement), nameof(SetTransactionIsolationLevelStatement), nameof(PredicateSetStatement),
        nameof(SetRowCountStatement), nameof(RaiseErrorStatement), nameof(ThrowStatement), nameof(LabelStatement),
        nameof(GoToStatement), nameof(BeginEndAtomicBlockStatement), nameof(DeclareCursorStatement),
        nameof(OpenCursorStatement), nameof(FetchCursorStatement), nameof(CloseCursorStatement),
        nameof(DeallocateCursorStatement), nameof(DeclareTableVariableStatement), nameof(SetTextSizeStatement)
    };

    private static readonly string[] ForbiddenSecurityMarkers =
        ["Login", "User", "Role", "Server", "Credential", "Certificate", "AsymmetricKey", "SymmetricKey", "MasterKey",
         "Endpoint", "Audit", "Database", "Application", "Availability", "Resource", "Event", "Trigger", "Linked", "Assembly"];

    public static string NormalizeParameterTokens(string sql)
    {
        if (string.IsNullOrWhiteSpace(sql)) return sql;
        var result = Regex.Replace(sql, @"\{\{\s*([a-zA-Z0-9_]+)\s*\}\}", "@$1");
        result = Regex.Replace(result, @"(?<!:):([a-zA-Z0-9_]+)\b", "@$1");
        return result;
    }

    public GateAnalysis Analyze(string sql) => Analyze(sql, DatabaseEngine.SqlServer);

    public GateAnalysis Analyze(string sql, DatabaseEngine engine)
    {
        if (string.IsNullOrWhiteSpace(sql))
        {
            var empty = new GateAnalysis { Parsed = true };
            empty.ParseErrors.Add("The script is empty.");
            return empty;
        }

        if (sql.Contains("{{") || sql.Contains(':'))
        {
            sql = NormalizeParameterTokens(sql);
        }

        var cacheKey = $"sqlgate:{engine}:{CryptoService.Sha256(sql)}";
        if (cache != null && cache.TryGetValue(cacheKey, out GateAnalysis? cached) && cached != null)
        {
            return cached.Clone();
        }
        if (cache == null && _localCache.TryGetValue(cacheKey, out var localCached))
        {
            return localCached.Clone();
        }

        var analysis = new GateAnalysis { Parsed = true };
        GateAnalysis result;
        if (engine == DatabaseEngine.SqlServer)
        {
            result = AnalyzeSqlServer(sql, analysis);
        }
        else
        {
            result = AnalyzeStandardSql(sql, engine, analysis);
        }

        if (cache != null)
        {
            cache.Set(cacheKey, result, TimeSpan.FromMinutes(30));
        }
        else if (_localCache.Count < 5000)
        {
            _localCache[cacheKey] = result;
        }

        return result.Clone();
    }

    public void ClearCache()
    {
        _localCache.Clear();
    }

    private GateAnalysis AnalyzeSqlServer(string sql, GateAnalysis analysis)
    {
        foreach (var batch in SplitBatches(sql, DatabaseEngine.SqlServer))
        {
            analysis.Batches.Add(batch.Text);
            analysis.BatchOffsets.Add(batch.LineOffset);
            var parser = new TSql160Parser(initialQuotedIdentifiers: true);
            using var reader = new StringReader(batch.Text);
            var fragment = parser.Parse(reader, out var errors);
            if (errors.Count > 0)
            {
                foreach (var error in errors)
                {
                    analysis.ParseErrors.Add($"Line {error.Line + batch.LineOffset}, column {error.Column}: {error.Message}");
                }
                continue;
            }

            var visitor = new GateVisitor(analysis);
            fragment.Accept(visitor);
        }

        if (analysis.Statements.Count == 0 && !analysis.HasHardDenial)
        {
            analysis.ParseErrors.Add("No executable statements were found.");
        }

        return analysis;
    }

    private GateAnalysis AnalyzeStandardSql(string sql, DatabaseEngine engine, GateAnalysis analysis)
    {
        var statements = SplitStatements(sql, engine);
        if (statements.Count == 0)
        {
            analysis.ParseErrors.Add("The script is empty.");
            return analysis;
        }

        foreach (var (stmtText, lineOffset) in statements)
        {
            var trimmed = stmtText.Trim();
            if (string.IsNullOrWhiteSpace(trimmed)) continue;

            analysis.Batches.Add(trimmed);
            analysis.BatchOffsets.Add(lineOffset);

            AnalyzeSingleDialectStatement(trimmed, engine, analysis);
        }

        if (analysis.Statements.Count == 0 && !analysis.HasHardDenial)
        {
            analysis.ParseErrors.Add("No executable statements were found.");
        }

        return analysis;
    }

    private static void AnalyzeSingleDialectStatement(string sql, DatabaseEngine engine, GateAnalysis analysis)
    {
        var preview = sql.Length > 120 ? sql[..120] + "…" : sql;
        var stripped = StripCommentsAndStrings(sql, out var hasStrings);
        var tokens = TokenizeKeywords(stripped);

        if (tokens.Count == 0) return;

        var first = tokens[0].ToUpperInvariant();
        var second = tokens.Count > 1 ? tokens[1].ToUpperInvariant() : "";

        // Check Hard Denials
        if (first is "GRANT" or "REVOKE" or "DENY")
        {
            analysis.HardDenials.Add($"Permission statements are not allowed: {preview}");
            analysis.Statements.Add(new GatedStatement(first, null, preview));
            return;
        }

        if (first is "USE")
        {
            analysis.HardDenials.Add("USE is not allowed; each tab is bound to one database.");
            analysis.Statements.Add(new GatedStatement("USE", null, preview));
            return;
        }

        // Security objects creation/modification
        if (first is "CREATE" or "ALTER" or "DROP" or "RENAME")
        {
            var target = ResolveDdlTargetType(tokens);
            if (ForbiddenSecurityMarkers.Any(m => target.Contains(m, StringComparison.OrdinalIgnoreCase)) ||
                target is "USER" or "ROLE" or "LOGIN" or "SERVER" or "DATABASE" or "SCHEMA" or "EVENT" or "TRIGGER")
            {
                analysis.HardDenials.Add($"Statement type {first} {target} is not allowed.");
                analysis.Statements.Add(new GatedStatement($"{first}_{target}", null, preview));
                return;
            }

            var perm = first switch
            {
                "CREATE" => Perm.Create,
                "ALTER" => Perm.Alter,
                "DROP" => Perm.Drop,
                _ => Perm.Alter
            };
            analysis.Requirements.Add(perm);

            var cleanSqlForDdl = StripCommentsAndLiteralsKeepIdentifiers(sql);
            var targetObj = ExtractDdlTargetObject(cleanSqlForDdl, target);
            var stmtType = target is "PROCEDURE" or "FUNCTION" or "VIEW"
                ? $"{first}{target}"
                : first;
            analysis.Statements.Add(new GatedStatement(stmtType, perm, preview, IsNestedDefinition: false, TargetObject: targetObj));

            if (first is "CREATE" or "ALTER" && target is "PROCEDURE" or "FUNCTION" or "VIEW")
            {
                ScanNestedDefinitionKeywords(sql, engine, tokens, preview, analysis);
            }
            else
            {
                ExtractStandardSqlObjects(cleanSqlForDdl, first, analysis);
            }
            return;
        }

        switch (first)
        {
            case "SELECT" or "WITH":
                analysis.Requirements.Add(Perm.Select);
                if (tokens.Any(t => t.Equals("INTO", StringComparison.OrdinalIgnoreCase)))
                {
                    analysis.Requirements.Add(Perm.Create);
                }
                analysis.Statements.Add(new GatedStatement("SELECT", Perm.Select, preview));
                break;

            case "INSERT" or "REPLACE":
                analysis.Requirements.Add(Perm.Insert);
                analysis.Statements.Add(new GatedStatement(first, Perm.Insert, preview));
                break;

            case "UPDATE":
                analysis.Requirements.Add(Perm.Update);
                if (!HasWhereClause(tokens))
                {
                    var msg = $"UPDATE without WHERE: {preview}";
                    analysis.UnfilteredWrites.Add(msg);
                    analysis.TopLevelUnfilteredWrites.Add(msg);
                }
                analysis.Statements.Add(new GatedStatement("UPDATE", Perm.Update, preview));
                break;

            case "DELETE":
                analysis.Requirements.Add(Perm.Delete);
                if (!HasWhereClause(tokens))
                {
                    var msg = $"DELETE without WHERE: {preview}";
                    analysis.UnfilteredWrites.Add(msg);
                    analysis.TopLevelUnfilteredWrites.Add(msg);
                }
                analysis.Statements.Add(new GatedStatement("DELETE", Perm.Delete, preview));
                break;

            case "TRUNCATE":
                analysis.Requirements.Add(Perm.Truncate);
                analysis.Statements.Add(new GatedStatement("TRUNCATE", Perm.Truncate, preview));
                break;

            case "CALL" or "EXEC" or "EXECUTE" or "DO" or "PERFORM":
                analysis.Requirements.Add(Perm.Execute);
                analysis.Statements.Add(new GatedStatement("EXECUTE", Perm.Execute, preview));
                break;

            case "SHOW" or "DESCRIBE" or "DESC" or "EXPLAIN":
                analysis.Requirements.Add(Perm.Select);
                analysis.Statements.Add(new GatedStatement(first, Perm.Select, preview));
                break;

            case "SET" or "BEGIN" or "COMMIT" or "ROLLBACK" or "START" or "SAVEPOINT":
                // Harmless session/transaction control
                analysis.Statements.Add(new GatedStatement(first, null, preview));
                break;

            default:
                analysis.HardDenials.Add($"Statement type {first} is not allowed.");
                analysis.Statements.Add(new GatedStatement(first, null, preview));
                break;
        }

        var cleanSqlForObjects = StripCommentsAndLiteralsKeepIdentifiers(sql);
        ExtractStandardSqlObjects(cleanSqlForObjects, first, analysis);
    }

    private static void ExtractStandardSqlObjects(string sql, string first, GateAnalysis analysis)
    {
        switch (first)
        {
            case "INSERT" or "REPLACE":
            {
                var match = Regex.Match(sql, @"\b(?:INSERT\s+INTO|REPLACE(?:\s+INTO)?)\s+([a-zA-Z0-9_`""\[\]]+(?:\.[a-zA-Z0-9_`""\[\]]+)?)", RegexOptions.IgnoreCase);
                if (match.Success)
                {
                    var (schema, obj) = ObjectScope.Parse(match.Groups[1].Value);
                    if (obj != null) analysis.AddObjectRequirement(Perm.Insert, schema, obj);
                }
                break;
            }
            case "UPDATE":
            {
                var match = Regex.Match(sql, @"\bUPDATE\s+([a-zA-Z0-9_`""\[\]]+(?:\.[a-zA-Z0-9_`""\[\]]+)?)", RegexOptions.IgnoreCase);
                if (match.Success)
                {
                    var (schema, obj) = ObjectScope.Parse(match.Groups[1].Value);
                    if (obj != null) analysis.AddObjectRequirement(Perm.Update, schema, obj);
                }
                break;
            }
            case "DELETE":
            {
                var match = Regex.Match(sql, @"\bDELETE(?:\s+FROM)?\s+([a-zA-Z0-9_`""\[\]]+(?:\.[a-zA-Z0-9_`""\[\]]+)?)", RegexOptions.IgnoreCase);
                if (match.Success)
                {
                    var (schema, obj) = ObjectScope.Parse(match.Groups[1].Value);
                    if (obj != null) analysis.AddObjectRequirement(Perm.Delete, schema, obj);
                }
                break;
            }
            case "TRUNCATE":
            {
                var match = Regex.Match(sql, @"\bTRUNCATE(?:\s+TABLE)?\s+([a-zA-Z0-9_`""\[\]]+(?:\.[a-zA-Z0-9_`""\[\]]+)?)", RegexOptions.IgnoreCase);
                if (match.Success)
                {
                    var (schema, obj) = ObjectScope.Parse(match.Groups[1].Value);
                    if (obj != null) analysis.AddObjectRequirement(Perm.Truncate, schema, obj);
                }
                break;
            }
            case "CALL" or "EXEC" or "EXECUTE":
            {
                var match = Regex.Match(sql, @"\b(?:CALL|EXEC|EXECUTE)\s+([a-zA-Z0-9_`""\[\]]+(?:\.[a-zA-Z0-9_`""\[\]]+)?)", RegexOptions.IgnoreCase);
                if (match.Success)
                {
                    var (schema, obj) = ObjectScope.Parse(match.Groups[1].Value);
                    if (obj != null) analysis.AddObjectRequirement(Perm.Execute, schema, obj);
                }
                break;
            }
            case "CREATE" or "ALTER" or "DROP":
            {
                var match = Regex.Match(sql, @"\b(?:CREATE|ALTER|DROP)\s+TABLE(?:\s+IF(?:\s+NOT)?\s+EXISTS)?\s+([a-zA-Z0-9_`""\[\]]+(?:\.[a-zA-Z0-9_`""\[\]]+)?)", RegexOptions.IgnoreCase);
                if (match.Success)
                {
                    var perm = first == "CREATE" ? Perm.Create : first == "ALTER" ? Perm.Alter : Perm.Drop;
                    var (schema, obj) = ObjectScope.Parse(match.Groups[1].Value);
                    if (obj != null) analysis.AddObjectRequirement(perm, schema, obj);
                }
                break;
            }
        }

        // Extract SELECT sources from FROM / JOIN
        var matches = Regex.Matches(sql, @"\b(?:FROM|JOIN)\s+([a-zA-Z0-9_`""\[\]]+(?:\.[a-zA-Z0-9_`""\[\]]+)?)", RegexOptions.IgnoreCase);
        foreach (Match m in matches)
        {
            var raw = m.Groups[1].Value;
            var (schema, obj) = ObjectScope.Parse(raw);
            if (obj != null && !obj.Equals("SELECT", StringComparison.OrdinalIgnoreCase))
            {
                analysis.AddObjectRequirement(Perm.Select, schema, obj);
            }
        }
    }

    private static string ResolveDdlTargetType(List<string> tokens)
    {
        for (var i = 1; i < tokens.Count; i++)
        {
            var t = tokens[i].ToUpperInvariant();
            if (t is "OR" or "REPLACE" or "TEMPORARY" or "TEMP" or "DEFINER" or "ALGORITHM" or "SQL" or "SECURITY" or "INVOKER"
                or "UNIQUE" or "CONCURRENTLY" or "FULLTEXT" or "SPATIAL" or "CLUSTERED" or "NONCLUSTERED" or "ONLINE")
            {
                continue;
            }
            if (t == "PROC") return "PROCEDURE";
            return t;
        }
        return tokens.Count > 1 ? tokens[1].ToUpperInvariant() : "";
    }

    private static string? ExtractDdlTargetObject(string cleanSql, string targetType)
    {
        if (string.IsNullOrWhiteSpace(targetType)) return null;
        var pattern = $@"\b(?:CREATE(?:\s+OR\s+REPLACE)?(?:\s+(?:UNIQUE|CONCURRENTLY|FULLTEXT|SPATIAL|CLUSTERED|NONCLUSTERED|TEMPORARY|TEMP))?|ALTER|DROP|RENAME)\s+{Regex.Escape(targetType)}\s+(?:IF(?:\s+NOT)?\s+EXISTS\s+)?(?:CONCURRENTLY\s+)?([a-zA-Z0-9_`""\[\]]+(?:\.[a-zA-Z0-9_`""\[\]]+)?)";
        var match = Regex.Match(cleanSql, pattern, RegexOptions.IgnoreCase);
        if (!match.Success) return null;
        var (schema, obj) = ObjectScope.Parse(match.Groups[1].Value);
        return string.IsNullOrWhiteSpace(obj) ? null : ObjectScope.Format(schema, obj);
    }

    private static void ScanNestedDefinitionKeywords(string rawSql, DatabaseEngine engine, List<string> headerTokens, string preview, GateAnalysis analysis)
    {
        var allTokens = new List<string>(headerTokens);
        if (engine == DatabaseEngine.PostgreSql)
        {
            foreach (var body in ExtractDollarQuotedBodies(rawSql))
            {
                var strippedBody = StripCommentsAndStrings(body, out _);
                allTokens.AddRange(TokenizeKeywords(strippedBody));
            }
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 2; i < allTokens.Count; i++)
        {
            var kw = allTokens[i].ToUpperInvariant();
            var prev = allTokens[i - 1].ToUpperInvariant();
            switch (kw)
            {
                case "SELECT":
                    analysis.Requirements.Add(Perm.Select);
                    if (seen.Add("SELECT")) analysis.Statements.Add(new GatedStatement("SELECT", Perm.Select, preview, IsNestedDefinition: true));
                    break;
                case "INSERT" when prev != "THEN":
                    analysis.Requirements.Add(Perm.Insert);
                    if (seen.Add("INSERT")) analysis.Statements.Add(new GatedStatement("INSERT", Perm.Insert, preview, IsNestedDefinition: true));
                    break;
                case "UPDATE" when prev is not ("FOR" or "ON" or "THEN"):
                    analysis.Requirements.Add(Perm.Update);
                    if (seen.Add("UPDATE")) analysis.Statements.Add(new GatedStatement("UPDATE", Perm.Update, preview, IsNestedDefinition: true));
                    break;
                case "DELETE" when prev is not ("ON" or "THEN"):
                    analysis.Requirements.Add(Perm.Delete);
                    if (seen.Add("DELETE")) analysis.Statements.Add(new GatedStatement("DELETE", Perm.Delete, preview, IsNestedDefinition: true));
                    break;
                case "TRUNCATE":
                    analysis.Requirements.Add(Perm.Truncate);
                    if (seen.Add("TRUNCATE")) analysis.Statements.Add(new GatedStatement("TRUNCATE", Perm.Truncate, preview, IsNestedDefinition: true));
                    break;
                case "DROP":
                    analysis.Requirements.Add(Perm.Drop);
                    if (seen.Add("DROP")) analysis.Statements.Add(new GatedStatement("DROP", Perm.Drop, preview, IsNestedDefinition: true));
                    break;
            }
        }
    }

    private static IEnumerable<string> ExtractDollarQuotedBodies(string sql)
    {
        for (var i = 0; i < sql.Length; i++)
        {
            if (sql[i] == '$' && TryMatchDollarTag(sql, i, out var tag))
            {
                var bodyStart = i + tag.Length;
                var closeIdx = sql.IndexOf(tag, bodyStart, StringComparison.Ordinal);
                if (closeIdx > bodyStart)
                {
                    yield return sql[bodyStart..closeIdx];
                    i = closeIdx + tag.Length - 1;
                }
            }
        }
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

    private static bool HasWhereClause(List<string> tokens) =>
        tokens.Any(t => t.Equals("WHERE", StringComparison.OrdinalIgnoreCase));

    private static List<string> TokenizeKeywords(string text)
    {
        var tokens = new List<string>();
        var matches = Regex.Matches(text, @"\b[a-zA-Z_][a-zA-Z0-9_]*\b");
        foreach (Match m in matches)
        {
            tokens.Add(m.Value);
        }
        return tokens;
    }

    private static string StripCommentsAndLiteralsKeepIdentifiers(string sql)
    {
        var sb = new StringBuilder(sql.Length);
        var inString = false;
        var inBlockComment = false;
        var inLineComment = false;
        string? dollarTag = null;
        var inBacktick = false;
        var inDoubleQuote = false;
        var inBracket = false;

        for (var i = 0; i < sql.Length; i++)
        {
            var c = sql[i];
            var next = i + 1 < sql.Length ? sql[i + 1] : '\0';

            if (inLineComment)
            {
                if (c == '\n') { inLineComment = false; sb.Append('\n'); }
                continue;
            }

            if (inBlockComment)
            {
                if (c == '*' && next == '/') { inBlockComment = false; i++; sb.Append(' '); }
                continue;
            }

            if (dollarTag is not null)
            {
                if (sql.AsSpan(i).StartsWith(dollarTag, StringComparison.Ordinal))
                {
                    i += dollarTag.Length - 1;
                    dollarTag = null;
                    sb.Append(' ');
                }
                continue;
            }

            if (inString)
            {
                if (c == '\'')
                {
                    if (next == '\'') { i++; }
                    else { inString = false; sb.Append(' '); }
                }
                continue;
            }

            if (inBacktick)
            {
                sb.Append(c);
                if (c == '`') inBacktick = false;
                continue;
            }

            if (inDoubleQuote)
            {
                sb.Append(c);
                if (c == '"') inDoubleQuote = false;
                continue;
            }

            if (inBracket)
            {
                sb.Append(c);
                if (c == ']') inBracket = false;
                continue;
            }

            // Start of comment
            if (c == '-' && next == '-')
            {
                inLineComment = true;
                i++;
                sb.Append(' ');
                continue;
            }
            if (c == '#')
            {
                inLineComment = true;
                sb.Append(' ');
                continue;
            }
            if (c == '/' && next == '*')
            {
                inBlockComment = true;
                i++;
                sb.Append(' ');
                continue;
            }

            // Start of string literal
            if (c == '\'')
            {
                inString = true;
                sb.Append(' ');
                continue;
            }
            if (c == '$' && TryMatchDollarTag(sql, i, out var matchedDollarTag))
            {
                dollarTag = matchedDollarTag;
                i += matchedDollarTag.Length - 1;
                sb.Append(' ');
                continue;
            }

            // Start of quoted identifier
            if (c == '`')
            {
                inBacktick = true;
                sb.Append(c);
                continue;
            }
            if (c == '"')
            {
                inDoubleQuote = true;
                sb.Append(c);
                continue;
            }
            if (c == '[')
            {
                inBracket = true;
                sb.Append(c);
                continue;
            }

            sb.Append(c);
        }

        return sb.ToString();
    }

    private static string StripCommentsAndStrings(string sql, out bool hasStrings)
    {
        hasStrings = false;
        var sb = new StringBuilder(sql.Length);
        var inString = false;
        var inIdentifier = false;
        var inBlockComment = false;
        var inLineComment = false;
        string? dollarTag = null;

        for (var i = 0; i < sql.Length; i++)
        {
            var c = sql[i];
            var next = i + 1 < sql.Length ? sql[i + 1] : '\0';

            if (inLineComment)
            {
                if (c == '\n') { inLineComment = false; sb.Append(' '); }
                continue;
            }

            if (inBlockComment)
            {
                if (c == '*' && next == '/') { inBlockComment = false; i++; sb.Append(' '); }
                continue;
            }

            if (dollarTag is not null)
            {
                if (sql.AsSpan(i).StartsWith(dollarTag, StringComparison.Ordinal))
                {
                    i += dollarTag.Length - 1;
                    dollarTag = null;
                    sb.Append(' ');
                }
                continue;
            }

            if (inString)
            {
                if (c == '\'')
                {
                    if (next == '\'') { i++; }
                    else { inString = false; sb.Append(' '); }
                }
                continue;
            }

            if (inIdentifier)
            {
                if (c is '"' or '`' or ']')
                {
                    inIdentifier = false;
                    sb.Append(' ');
                }
                continue;
            }

            // Start of comment
            if (c == '-' && next == '-')
            {
                inLineComment = true;
                i++;
                continue;
            }
            if (c == '#')
            {
                inLineComment = true;
                continue;
            }
            if (c == '/' && next == '*')
            {
                inBlockComment = true;
                i++;
                continue;
            }

            // Start of string
            if (c == '\'')
            {
                inString = true;
                hasStrings = true;
                continue;
            }

            // Start of dollar quote in PostgreSQL ($tag$ or $$)
            if (c == '$' && TryMatchDollarTag(sql, i, out var matchedDollarTag))
            {
                dollarTag = matchedDollarTag;
                hasStrings = true;
                i += matchedDollarTag.Length - 1;
                continue;
            }

            // Start of quoted identifier
            if (c is '"' or '`' or '[')
            {
                inIdentifier = true;
                continue;
            }

            sb.Append(c);
        }

        return sb.ToString();
    }

    public static IReadOnlyList<(string Text, int LineOffset)> SplitBatches(string sql) =>
        SplitBatches(sql, DatabaseEngine.SqlServer);

    public static IReadOnlyList<(string Text, int LineOffset)> SplitBatches(string sql, DatabaseEngine engine)
    {
        if (engine == DatabaseEngine.SqlServer)
        {
            return SplitSqlServerBatches(sql);
        }

        return SplitStatements(sql, engine);
    }

    private static IReadOnlyList<(string Text, int LineOffset)> SplitSqlServerBatches(string sql)
    {
        var batches = new List<(string, int)>();
        var current = new StringBuilder();
        var startLine = 0;
        var lineNumber = 0;
        var inBlockComment = false;
        var inString = false;

        foreach (var rawLine in sql.Replace("\r\n", "\n").Split('\n'))
        {
            var line = rawLine;
            var isSeparator = !inBlockComment && !inString &&
                Regex.IsMatch(line, @"^\s*GO(\s+\d+)?\s*(--.*)?$", RegexOptions.IgnoreCase);

            if (isSeparator)
            {
                Flush();
                startLine = lineNumber + 1;
            }
            else
            {
                current.AppendLine(line);
                UpdateLexState(line, ref inBlockComment, ref inString);
            }

            lineNumber++;
        }

        Flush();
        return batches;

        void Flush()
        {
            if (!string.IsNullOrWhiteSpace(current.ToString()))
            {
                batches.Add((current.ToString(), startLine));
            }
            current.Clear();
        }
    }

    private static IReadOnlyList<(string Text, int LineOffset)> SplitStatements(string sql, DatabaseEngine engine)
    {
        var statements = new List<(string, int)>();
        var current = new StringBuilder();
        var inString = false;
        var inBlockComment = false;
        var inLineComment = false;
        string? dollarTag = null;
        var inBacktick = false;
        var inDoubleQuote = false;
        var beginCaseDepth = 0;

        var startLine = 0;
        var currentLine = 0;

        for (var i = 0; i < sql.Length; i++)
        {
            var c = sql[i];
            var next = i + 1 < sql.Length ? sql[i + 1] : '\0';

            if (c == '\n') currentLine++;

            if (inLineComment)
            {
                current.Append(c);
                if (c == '\n') inLineComment = false;
                continue;
            }

            if (inBlockComment)
            {
                current.Append(c);
                if (c == '*' && next == '/') { current.Append(next); inBlockComment = false; i++; }
                continue;
            }

            if (dollarTag is not null)
            {
                if (sql.AsSpan(i).StartsWith(dollarTag, StringComparison.Ordinal))
                {
                    current.Append(dollarTag);
                    i += dollarTag.Length - 1;
                    dollarTag = null;
                }
                else
                {
                    current.Append(c);
                }
                continue;
            }

            if (inString)
            {
                current.Append(c);
                if (c == '\'')
                {
                    if (next == '\'') { current.Append(next); i++; }
                    else inString = false;
                }
                continue;
            }

            if (inBacktick)
            {
                current.Append(c);
                if (c == '`')
                {
                    if (next == '`') { current.Append(next); i++; }
                    else inBacktick = false;
                }
                continue;
            }

            if (inDoubleQuote)
            {
                current.Append(c);
                if (c == '"')
                {
                    if (next == '"') { current.Append(next); i++; }
                    else inDoubleQuote = false;
                }
                continue;
            }

            // Not inside any literal or comment:
            if (c == '-' && next == '-')
            {
                inLineComment = true;
                current.Append(c).Append(next);
                i++;
                continue;
            }
            if (c == '#' && (engine == DatabaseEngine.MySql || engine == DatabaseEngine.MariaDb))
            {
                inLineComment = true;
                current.Append(c);
                continue;
            }
            if (c == '/' && next == '*')
            {
                inBlockComment = true;
                current.Append(c).Append(next);
                i++;
                continue;
            }
            if (c == '$' && engine == DatabaseEngine.PostgreSql && TryMatchDollarTag(sql, i, out var matchedDollarTag))
            {
                dollarTag = matchedDollarTag;
                current.Append(matchedDollarTag);
                i += matchedDollarTag.Length - 1;
                continue;
            }
            if (c == '\'')
            {
                inString = true;
                current.Append(c);
                continue;
            }
            if (c == '`' && (engine == DatabaseEngine.MySql || engine == DatabaseEngine.MariaDb))
            {
                inBacktick = true;
                current.Append(c);
                continue;
            }
            if (c == '"')
            {
                inDoubleQuote = true;
                current.Append(c);
                continue;
            }

            if (engine is DatabaseEngine.MySql or DatabaseEngine.MariaDb && (char.IsLetter(c) || c == '_'))
            {
                var prevOk = i == 0 || (!char.IsLetterOrDigit(sql[i - 1]) && sql[i - 1] != '_');
                if (prevOk)
                {
                    var wEnd = i;
                    while (wEnd < sql.Length && (char.IsLetterOrDigit(sql[wEnd]) || sql[wEnd] == '_')) wEnd++;
                    var word = sql[i..wEnd];
                    if (word.Equals("BEGIN", StringComparison.OrdinalIgnoreCase))
                    {
                        if (Regex.IsMatch(current.ToString(), @"^\s*(?:CREATE|ALTER)\b.*\b(?:PROCEDURE|FUNCTION)\b", RegexOptions.IgnoreCase | RegexOptions.Singleline))
                        {
                            beginCaseDepth++;
                        }
                    }
                    else if (beginCaseDepth > 0 && word.Equals("CASE", StringComparison.OrdinalIgnoreCase))
                    {
                        var beforeTrim = current.ToString().TrimEnd();
                        if (!beforeTrim.EndsWith("END", StringComparison.OrdinalIgnoreCase))
                        {
                            beginCaseDepth++;
                        }
                    }
                    else if (beginCaseDepth > 0 && word.Equals("END", StringComparison.OrdinalIgnoreCase))
                    {
                        var after = sql[wEnd..].TrimStart();
                        if (!Regex.IsMatch(after, @"^(?:IF|WHILE|LOOP|REPEAT)\b", RegexOptions.IgnoreCase))
                        {
                            beginCaseDepth--;
                        }
                    }
                    current.Append(word);
                    i = wEnd - 1;
                    continue;
                }
            }

            // Semicolon separator (skip splitting inside MySQL/MariaDB routine compound blocks)
            if (c == ';' && beginCaseDepth <= 0)
            {
                current.Append(c);
                var stmt = current.ToString();
                if (!string.IsNullOrWhiteSpace(stmt))
                {
                    statements.Add((stmt, startLine));
                }
                current.Clear();
                startLine = currentLine;
                continue;
            }

            current.Append(c);
        }

        var remaining = current.ToString();
        if (!string.IsNullOrWhiteSpace(remaining))
        {
            statements.Add((remaining, startLine));
        }

        return statements;
    }

    private static void UpdateLexState(string line, ref bool inBlockComment, ref bool inString)
    {
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            var next = i + 1 < line.Length ? line[i + 1] : '\0';
            if (inBlockComment)
            {
                if (c == '*' && next == '/') { inBlockComment = false; i++; }
            }
            else if (inString)
            {
                if (c == '\'') { if (next == '\'') i++; else inString = false; }
            }
            else if (c == '-' && next == '-')
            {
                return;
            }
            else if (c == '/' && next == '*') { inBlockComment = true; i++; }
            else if (c == '\'') inString = true;
        }
    }

    public string Format(string sql, bool upperKeywords = true, int indentSize = 4) =>
        Format(sql, DatabaseEngine.SqlServer, upperKeywords, indentSize);

    public string Format(string sql, DatabaseEngine engine, bool upperKeywords = true, int indentSize = 4)
    {
        if (engine == DatabaseEngine.SqlServer)
        {
            var parser = new TSql160Parser(true);
            using var reader = new StringReader(sql);
            var fragment = parser.Parse(reader, out var errors);
            if (errors.Count > 0)
            {
                throw new InvalidOperationException($"Cannot format: {errors[0].Message} (line {errors[0].Line}).");
            }

            var generator = new Sql160ScriptGenerator(new SqlScriptGeneratorOptions
            {
                KeywordCasing = upperKeywords ? KeywordCasing.Uppercase : KeywordCasing.Lowercase,
                IndentationSize = Math.Clamp(indentSize, 1, 8),
                AlignClauseBodies = false,
                IncludeSemicolons = false,
                NewLineBeforeFromClause = true,
                NewLineBeforeWhereClause = true,
                NewLineBeforeOrderByClause = true,
                NewLineBeforeGroupByClause = true,
                NewLineBeforeJoinClause = true
            });
            generator.GenerateScript(fragment, out var script);
            return script;
        }

        // Standard SQL keyword formatting for Postgres / MySQL / MariaDB
        return FormatGenericSql(sql, upperKeywords);
    }

    private static string FormatGenericSql(string sql, bool upperKeywords)
    {
        if (string.IsNullOrWhiteSpace(sql)) return sql;
        var keywords = new[]
        {
            "SELECT", "FROM", "WHERE", "GROUP BY", "ORDER BY", "HAVING", "LIMIT", "OFFSET",
            "INSERT INTO", "VALUES", "UPDATE", "SET", "DELETE FROM", "JOIN", "LEFT JOIN",
            "RIGHT JOIN", "INNER JOIN", "FULL JOIN", "CROSS JOIN", "ON", "AND", "OR",
            "CREATE TABLE", "ALTER TABLE", "DROP TABLE", "TRUNCATE TABLE", "EXPLAIN", "SHOW"
        };

        var result = sql;
        foreach (var kw in keywords)
        {
            var pattern = @"\b" + Regex.Escape(kw).Replace(@"\ ", @"\s+") + @"\b";
            result = Regex.Replace(result, pattern, upperKeywords ? kw : kw.ToLowerInvariant(), RegexOptions.IgnoreCase);
        }

        return result;
    }

    private sealed class GateVisitor(GateAnalysis analysis) : TSqlFragmentVisitor
    {
        private readonly HashSet<NamedTableReference> _writeTargets = [];
        private readonly HashSet<string> _cteNames = new(StringComparer.OrdinalIgnoreCase);
        private int _definitionDepth;

        public override void ExplicitVisit(CreateProcedureStatement node) => VisitDefinitionBody(node);
        public override void ExplicitVisit(AlterProcedureStatement node) => VisitDefinitionBody(node);
        public override void ExplicitVisit(CreateOrAlterProcedureStatement node) => VisitDefinitionBody(node);
        public override void ExplicitVisit(CreateFunctionStatement node) => VisitDefinitionBody(node);
        public override void ExplicitVisit(AlterFunctionStatement node) => VisitDefinitionBody(node);
        public override void ExplicitVisit(CreateOrAlterFunctionStatement node) => VisitDefinitionBody(node);
        public override void ExplicitVisit(CreateViewStatement node) => VisitDefinitionBody(node);
        public override void ExplicitVisit(AlterViewStatement node) => VisitDefinitionBody(node);
        public override void ExplicitVisit(CreateOrAlterViewStatement node) => VisitDefinitionBody(node);

        private void VisitDefinitionBody(TSqlStatement node)
        {
            Visit((TSqlStatement)node);
            _definitionDepth++;
            try
            {
                node.AcceptChildren(this);
            }
            finally
            {
                _definitionDepth--;
            }
        }

        public override void Visit(CommonTableExpression node)
        {
            if (node.ExpressionName?.Value is string cteName)
            {
                _cteNames.Add(cteName);
            }
        }

        public override void Visit(TSqlStatement node)
        {
            if (node is StatementWithCtesAndXmlNamespaces stmtWithCtes && stmtWithCtes.WithCtesAndXmlNamespaces?.CommonTableExpressions != null)
            {
                foreach (var cte in stmtWithCtes.WithCtesAndXmlNamespaces.CommonTableExpressions)
                {
                    if (cte.ExpressionName?.Value is string name) _cteNames.Add(name);
                }
            }

            var type = node.GetType().Name;
            var preview = Preview(node);
            var isNested = _definitionDepth > 0;
            string? permission = null;

            switch (node)
            {
                case SelectStatement select:
                    permission = Perm.Select;
                    Require(Perm.Select);
                    if (select.Into is not null)
                    {
                        Require(Perm.Create);
                        RequireObject(Perm.Create, select.Into);
                    }
                    break;
                case InsertStatement insert:
                    permission = Perm.Insert;
                    Require(Perm.Insert);
                    if (insert.InsertSpecification?.Target is NamedTableReference insTarget)
                    {
                        _writeTargets.Add(insTarget);
                        RequireObject(Perm.Insert, insTarget.SchemaObject);
                    }
                    break;
                case UpdateStatement update:
                    permission = Perm.Update;
                    Require(Perm.Update);
                    if (update.UpdateSpecification.WhereClause is null)
                    {
                        var msg = $"UPDATE without WHERE: {preview}";
                        analysis.UnfilteredWrites.Add(msg);
                        if (!isNested) analysis.TopLevelUnfilteredWrites.Add(msg);
                    }
                    if (update.UpdateSpecification?.Target is NamedTableReference updTarget)
                    {
                        _writeTargets.Add(updTarget);
                        RequireObject(Perm.Update, updTarget.SchemaObject);
                    }
                    break;
                case DeleteStatement delete:
                    permission = Perm.Delete;
                    Require(Perm.Delete);
                    if (delete.DeleteSpecification.WhereClause is null)
                    {
                        var msg = $"DELETE without WHERE: {preview}";
                        analysis.UnfilteredWrites.Add(msg);
                        if (!isNested) analysis.TopLevelUnfilteredWrites.Add(msg);
                    }
                    if (delete.DeleteSpecification?.Target is NamedTableReference delTarget)
                    {
                        _writeTargets.Add(delTarget);
                        RequireObject(Perm.Delete, delTarget.SchemaObject);
                    }
                    break;
                case MergeStatement merge:
                    permission = "MERGE";
                    Require(Perm.Insert);
                    Require(Perm.Update);
                    Require(Perm.Delete);
                    if (merge.MergeSpecification?.Target is NamedTableReference mrgTarget)
                    {
                        _writeTargets.Add(mrgTarget);
                        RequireObject(Perm.Insert, mrgTarget.SchemaObject);
                        RequireObject(Perm.Update, mrgTarget.SchemaObject);
                        RequireObject(Perm.Delete, mrgTarget.SchemaObject);
                    }
                    break;
                case TruncateTableStatement truncate:
                    permission = Perm.Truncate;
                    Require(Perm.Truncate);
                    RequireObject(Perm.Truncate, truncate.TableName);
                    break;
                case ExecuteStatement:
                    permission = Perm.Execute;
                    break;
                case GrantStatement or DenyStatement or RevokeStatement:
                    analysis.HardDenials.Add($"Permission statements are not allowed: {preview}");
                    break;
                case UseStatement:
                    analysis.HardDenials.Add("USE is not allowed; each tab is bound to one database.");
                    break;
                default:
                    ClassifyOther(node, type, preview, ref permission);
                    break;
            }

            analysis.Statements.Add(new GatedStatement(
                Friendly(type),
                permission,
                preview,
                IsNestedDefinition: isNested,
                TargetObject: ExtractTargetObject(node)));
        }

        private static string? ExtractTargetObject(TSqlStatement node)
        {
            SchemaObjectName? name = node switch
            {
                ProcedureStatementBody proc => proc.ProcedureReference?.Name,
                FunctionStatementBody fn => fn.Name,
                ViewStatementBody view => view.SchemaObjectName,
                CreateTableStatement ct => ct.SchemaObjectName,
                AlterTableStatement at => at.SchemaObjectName,
                DropObjectsStatement drop => drop.Objects?.FirstOrDefault(),
                _ => null
            };
            var baseName = name?.BaseIdentifier?.Value;
            if (string.IsNullOrWhiteSpace(baseName)) return null;
            return ObjectScope.Format(name?.SchemaIdentifier?.Value, baseName);
        }

        public override void Visit(NamedTableReference node)
        {
            if (!_writeTargets.Contains(node))
            {
                RequireObject(Perm.Select, node.SchemaObject);
            }
        }

        public override void Visit(AlterTableStatement node)
        {
            RequireObject(Perm.Alter, node.SchemaObjectName);
        }

        public override void Visit(DropTableStatement node)
        {
            if (node.Objects != null)
            {
                foreach (var obj in node.Objects)
                {
                    RequireObject(Perm.Drop, obj);
                }
            }
        }

        private void ClassifyOther(TSqlStatement node, string type, string preview, ref string? permission)
        {
            if (HarmlessTypes.Contains(type)) return;

            var isCreate = type.StartsWith("Create", StringComparison.Ordinal);
            var isAlter = type.StartsWith("Alter", StringComparison.Ordinal);
            var isDrop = type.StartsWith("Drop", StringComparison.Ordinal);
            if (isCreate || isAlter || isDrop)
            {
                var objectName = type[(isCreate || isDrop ? (isCreate ? 6 : 4) : 5)..];
                if (ForbiddenSecurityMarkers.Any(marker => objectName.Contains(marker, StringComparison.Ordinal)))
                {
                    analysis.HardDenials.Add($"Statement type {Friendly(type)} is not allowed.");
                    return;
                }

                permission = isCreate ? Perm.Create : isAlter ? Perm.Alter : Perm.Drop;
                Require(permission);
                return;
            }

            analysis.HardDenials.Add($"Statement type {Friendly(type)} is not allowed.");
        }

        public override void Visit(ExecuteSpecification node)
        {
            Require(Perm.Execute);

            if (node.ExecutableEntity is ExecutableStringList)
            {
                Require(Perm.DynamicSql);
                return;
            }

            if (node.ExecutableEntity is not ExecutableProcedureReference procedure)
            {
                analysis.HardDenials.Add("Unsupported EXEC form.");
                return;
            }

            var reference = procedure.ProcedureReference;
            if (reference?.ProcedureVariable is not null)
            {
                Require(Perm.DynamicSql);
                return;
            }

            var name = reference?.ProcedureReference?.Name;
            if (name is null)
            {
                analysis.HardDenials.Add("Unsupported EXEC form.");
                return;
            }

            var procName = name.BaseIdentifier.Value;
            var schema = name.SchemaIdentifier?.Value;
            var isSystem = (schema is null || schema.Equals("sys", StringComparison.OrdinalIgnoreCase) || schema.Equals("dbo", StringComparison.OrdinalIgnoreCase))
                && (procName.StartsWith("sp_", StringComparison.OrdinalIgnoreCase) || procName.StartsWith("xp_", StringComparison.OrdinalIgnoreCase));

            if (!isSystem)
            {
                RequireObject(Perm.Execute, name);
                return;
            }

            switch (procName.ToLowerInvariant())
            {
                case "sp_helptext": Require(Perm.SpHelpText); break;
                case "sp_help": Require(Perm.SpHelp); break;
                case "sp_executesql": Require(Perm.DynamicSql); break;
                case "xp_cmdshell": Require(Perm.XpCmdShell); break;
                default: Require(Perm.SysProcPrefix + procName.ToLowerInvariant()); break;
            }
        }

        private void RequireObject(string permission, SchemaObjectName? name)
        {
            if (name is null) return;
            var baseName = name.BaseIdentifier?.Value;
            if (string.IsNullOrWhiteSpace(baseName)) return;
            if (baseName.StartsWith('#') || baseName.StartsWith('@')) return;
            if (_cteNames.Contains(baseName)) return;

            var schema = name.SchemaIdentifier?.Value;
            analysis.AddObjectRequirement(permission, schema, baseName, isNestedDefinition: _definitionDepth > 0);
        }

        public override void Visit(SchemaObjectName node)
        {
            if (node.ServerIdentifier is not null) Require(Perm.LinkedServer);
            if (node.DatabaseIdentifier is not null)
            {
                analysis.HardDenials.Add($"Cross-database reference '{node.DatabaseIdentifier.Value}.' is not allowed; each tab is bound to one database.");
            }
        }

        public override void Visit(OpenRowsetTableReference node) => Require(Perm.LinkedServer);
        public override void Visit(OpenQueryTableReference node) => Require(Perm.LinkedServer);
        public override void Visit(AdHocTableReference node) => Require(Perm.LinkedServer);
        public override void Visit(BulkOpenRowset node) => Require(Perm.LinkedServer);
        public override void Visit(InternalOpenRowset node) => Require(Perm.LinkedServer);

        public override void Visit(FunctionCall node)
        {
            var name = node.FunctionName?.Value;
            if (name is not null && (name.Equals("OPENROWSET", StringComparison.OrdinalIgnoreCase) ||
                                     name.Equals("OPENQUERY", StringComparison.OrdinalIgnoreCase) ||
                                     name.Equals("OPENDATASOURCE", StringComparison.OrdinalIgnoreCase)))
            {
                Require(Perm.LinkedServer);
            }
        }

        private void Require(string permission) => analysis.Requirements.Add(permission);

        private static string Friendly(string type) =>
            type.EndsWith("Statement", StringComparison.Ordinal) ? type[..^"Statement".Length].ToUpperInvariant() : type.ToUpperInvariant();

        private static string Preview(TSqlFragment node)
        {
            var tokens = node.ScriptTokenStream;
            if (tokens is null || node.FirstTokenIndex < 0) return node.GetType().Name;
            var text = string.Concat(Enumerable.Range(node.FirstTokenIndex, Math.Min(node.LastTokenIndex - node.FirstTokenIndex + 1, 40))
                .Select(i => tokens[i].Text));
            return text.Length > 120 ? text[..120] + "…" : text;
        }
    }
}
