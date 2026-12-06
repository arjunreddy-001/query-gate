using DbAccessManager.Services;
using DbAccessManager.Services.Providers;
using Xunit;

namespace DbAccessManager.Tests;

public class PostgresIdentifierNormalizerTests
{
    private static List<DbObjectInfo> CreateMixedCaseMetadata()
    {
        var appLogs = new DbObjectInfo(
            "public",
            "AppLogs",
            "Table",
            ["Id", "TenantId", "Timestamp", "Level", "Message", "Exception", "UserName"]);
        appLogs.ColumnDetails.Add(new DbColumnInfo("Id", "bigint", false, IsIdentity: true));
        appLogs.ColumnDetails.Add(new DbColumnInfo("TenantId", "uuid", false));
        appLogs.ColumnDetails.Add(new DbColumnInfo("Timestamp", "timestamp with time zone", false));
        appLogs.ColumnDetails.Add(new DbColumnInfo("Level", "text", false));
        appLogs.ColumnDetails.Add(new DbColumnInfo("Message", "text", false));
        appLogs.ColumnDetails.Add(new DbColumnInfo("Exception", "text", true));
        appLogs.ColumnDetails.Add(new DbColumnInfo("UserName", "text", true));

        var tenants = new DbObjectInfo(
            "public",
            "Tenants",
            "Table",
            ["Id", "Name", "Slug"]);

        var customSchemaTable = new DbObjectInfo(
            "Analytics",
            "EventMetrics",
            "Table",
            ["EventId", "user", "MetricValue"]);

        var lowerTable = new DbObjectInfo(
            "public",
            "customers",
            "Table",
            ["id", "name", "email"]);

        return [appLogs, tenants, customSchemaTable, lowerTable];
    }

    [Fact]
    public void Normalizes_unquoted_column_when_table_is_already_quoted()
    {
        var meta = CreateMixedCaseMetadata();
        var sql = "SELECT * FROM \"public\".\"AppLogs\" WHERE Level = 'Error' LIMIT 100;";

        var actual = PostgresSqlIdentifierNormalizer.Normalize(sql, meta);

        Assert.Equal("SELECT * FROM \"public\".\"AppLogs\" WHERE \"Level\" = 'Error' LIMIT 100;", actual);
    }

    [Fact]
    public void Normalizes_unquoted_schema_qualified_table_name()
    {
        var meta = CreateMixedCaseMetadata();
        var sql = "SELECT * FROM public.AppLogs LIMIT 100;";

        var actual = PostgresSqlIdentifierNormalizer.Normalize(sql, meta);

        Assert.Equal("SELECT * FROM public.\"AppLogs\" LIMIT 100;", actual);
    }

    [Fact]
    public void Normalizes_unqualified_table_and_multiple_columns_including_timestamp()
    {
        var meta = CreateMixedCaseMetadata();
        var sql = "SELECT Id, Level, Message, Timestamp FROM AppLogs WHERE Level = 'Error' ORDER BY Timestamp DESC LIMIT 50;";

        var actual = PostgresSqlIdentifierNormalizer.Normalize(sql, meta);

        Assert.Equal(
            "SELECT \"Id\", \"Level\", \"Message\", \"Timestamp\" FROM \"AppLogs\" WHERE \"Level\" = 'Error' ORDER BY \"Timestamp\" DESC LIMIT 50;",
            actual);
    }

    [Fact]
    public void Normalizes_lowercase_identifiers_matching_unique_mixed_case_objects()
    {
        var meta = CreateMixedCaseMetadata();
        var sql = "SELECT level, message FROM public.applogs WHERE level = 'Error';";

        var actual = PostgresSqlIdentifierNormalizer.Normalize(sql, meta);

        Assert.Equal("SELECT \"Level\", \"Message\" FROM public.\"AppLogs\" WHERE \"Level\" = 'Error';", actual);
    }

    [Fact]
    public void Normalizes_aliased_and_joined_queries()
    {
        var meta = CreateMixedCaseMetadata();
        var sql = "SELECT l.Level, t.Name FROM public.AppLogs AS l JOIN public.Tenants t ON l.TenantId = t.Id WHERE l.Level = 'Error';";

        var actual = PostgresSqlIdentifierNormalizer.Normalize(sql, meta);

        Assert.Equal(
            "SELECT l.\"Level\", t.\"Name\" FROM public.\"AppLogs\" AS l JOIN public.\"Tenants\" t ON l.\"TenantId\" = t.\"Id\" WHERE l.\"Level\" = 'Error';",
            actual);
    }

    [Fact]
    public void Normalizes_mixed_case_schema_and_reserved_column_when_qualified()
    {
        var meta = CreateMixedCaseMetadata();
        var sql = "SELECT e.user, e.MetricValue FROM Analytics.EventMetrics e;";

        var actual = PostgresSqlIdentifierNormalizer.Normalize(sql, meta);

        Assert.Equal("SELECT e.\"user\", e.\"MetricValue\" FROM \"Analytics\".\"EventMetrics\" e;", actual);
    }

    [Fact]
    public void Preserves_string_literals_comments_dollar_quotes_type_casts_aliases_and_functions()
    {
        var meta = CreateMixedCaseMetadata();
        var sql = """
            -- Comment with AppLogs and Level
            SELECT COUNT(Level) AS level_count, LOWER(Message), Level::text, 'Level' AS literal_val, $$AppLogs$$
            FROM public.AppLogs
            WHERE Timestamp >= TIMESTAMP '2026-01-01' AND TenantId = :tenantId;
            """;

        var actual = PostgresSqlIdentifierNormalizer.Normalize(sql, meta);

        var expected = """
            -- Comment with AppLogs and Level
            SELECT COUNT("Level") AS level_count, LOWER("Message"), "Level"::text, 'Level' AS literal_val, $$AppLogs$$
            FROM public."AppLogs"
            WHERE "Timestamp" >= TIMESTAMP '2026-01-01' AND "TenantId" = :tenantId;
            """;
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void Normalizes_dml_statements_and_skips_create_ddl()
    {
        var meta = CreateMixedCaseMetadata();

        var insert = PostgresSqlIdentifierNormalizer.Normalize(
            "INSERT INTO public.AppLogs (Level, Message) VALUES ('Info', 'Started');",
            meta);
        Assert.Equal("INSERT INTO public.\"AppLogs\" (\"Level\", \"Message\") VALUES ('Info', 'Started');", insert);

        var update = PostgresSqlIdentifierNormalizer.Normalize(
            "UPDATE public.AppLogs SET Level = 'Warn' WHERE Id = 1;",
            meta);
        Assert.Equal("UPDATE public.\"AppLogs\" SET \"Level\" = 'Warn' WHERE \"Id\" = 1;", update);

        var create = "CREATE TABLE public.NewLogs (Id int, Level text);";
        Assert.Equal(create, PostgresSqlIdentifierNormalizer.Normalize(create, meta));
    }

    [Fact]
    public void Leaves_all_lowercase_postgres_metadata_untouched()
    {
        var lowerOnly = new List<DbObjectInfo>
        {
            new("public", "customers", "Table", ["id", "name", "email"])
        };
        var sql = "SELECT id, name FROM public.customers WHERE email = 'a@b.com';";

        var actual = PostgresSqlIdentifierNormalizer.Normalize(sql, lowerOnly);

        Assert.Equal(sql, actual);
    }

    [Fact]
    public void Supports_subqueries_and_ctes()
    {
        var meta = CreateMixedCaseMetadata();
        var sql = "WITH recent AS (SELECT Id, Level FROM public.AppLogs WHERE Level = 'Error') SELECT * FROM recent;";

        var actual = PostgresSqlIdentifierNormalizer.Normalize(sql, meta);

        Assert.Equal("WITH recent AS (SELECT \"Id\", \"Level\" FROM public.\"AppLogs\" WHERE \"Level\" = 'Error') SELECT * FROM recent;", actual);
    }

    [Fact]
    public void Supports_three_part_schema_table_column_references()
    {
        var meta = CreateMixedCaseMetadata();
        var sql = "SELECT public.AppLogs.Level FROM public.AppLogs;";

        var actual = PostgresSqlIdentifierNormalizer.Normalize(sql, meta);

        Assert.Equal("SELECT public.\"AppLogs\".\"Level\" FROM public.\"AppLogs\";", actual);
    }
}
