using DbAccessManager.Data;
using DbAccessManager.Security;
using DbAccessManager.Services;
using DbAccessManager.Services.Providers;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DbAccessManager.Tests;

public class DatabaseToolsTests
{
    private static readonly Actor TestActor = new("user-1", "dba@example.com", "127.0.0.1", "UnitTest");

    [Theory]
    [InlineData(DatabaseEngine.SqlServer, ScriptMode.CreateIfNotExists, "IF INDEXPROPERTY")]
    [InlineData(DatabaseEngine.SqlServer, ScriptMode.CreateOrUpdate, "DROP_EXISTING = ON")]
    [InlineData(DatabaseEngine.SqlServer, ScriptMode.DropIfExists, "DROP INDEX IF EXISTS")]
    [InlineData(DatabaseEngine.PostgreSql, ScriptMode.CreateIfNotExists, "CREATE INDEX IF NOT EXISTS")]
    [InlineData(DatabaseEngine.PostgreSql, ScriptMode.CreateOrUpdate, "DROP INDEX IF EXISTS")]
    [InlineData(DatabaseEngine.PostgreSql, ScriptMode.DropIfExists, "DROP INDEX IF EXISTS")]
    [InlineData(DatabaseEngine.MariaDb, ScriptMode.CreateIfNotExists, "CREATE INDEX IF NOT EXISTS")]
    [InlineData(DatabaseEngine.MariaDb, ScriptMode.CreateOrUpdate, "CREATE OR REPLACE INDEX")]
    [InlineData(DatabaseEngine.MariaDb, ScriptMode.DropIfExists, "DROP INDEX IF EXISTS")]
    [InlineData(DatabaseEngine.MySql, ScriptMode.CreateIfNotExists, "DROP PROCEDURE IF EXISTS")]
    [InlineData(DatabaseEngine.MySql, ScriptMode.CreateOrUpdate, "DROP PROCEDURE IF EXISTS")]
    [InlineData(DatabaseEngine.MySql, ScriptMode.DropIfExists, "DROP PROCEDURE IF EXISTS")]
    public void BuildGuardedIndexScript_GeneratesIdempotentDdlAndPassesSqlGate(
        DatabaseEngine engine,
        ScriptMode mode,
        string expectedGuard)
    {
        var schema = engine == DatabaseEngine.SqlServer ? "dbo" : "public";
        var sql = DbScriptBuilder.BuildGuardedIndexScript(
            engine, schema, "orders", "IX_orders_status", "NONCLUSTERED", false, ["status", "created_at"], ["total"], null, mode);

        Assert.Contains(expectedGuard, sql, StringComparison.OrdinalIgnoreCase);

        var gate = new SqlGate();
        var analysis = gate.Analyze(sql, engine);
        Assert.False(analysis.HasHardDenial, $"Unexpected gate denial for {engine} {mode}: {string.Join("; ", analysis.ParseErrors.Concat(analysis.HardDenials))}");
    }

    [Theory]
    [InlineData(DatabaseEngine.SqlServer, ScriptMode.CreateOrUpdate, "IF COL_LENGTH")]
    [InlineData(DatabaseEngine.SqlServer, ScriptMode.CreateIfNotExists, "IF COL_LENGTH")]
    [InlineData(DatabaseEngine.SqlServer, ScriptMode.DropIfExists, "DROP COLUMN")]
    [InlineData(DatabaseEngine.PostgreSql, ScriptMode.CreateIfNotExists, "ADD COLUMN IF NOT EXISTS")]
    [InlineData(DatabaseEngine.PostgreSql, ScriptMode.CreateOrUpdate, "information_schema.columns")]
    [InlineData(DatabaseEngine.PostgreSql, ScriptMode.DropIfExists, "DROP COLUMN IF EXISTS")]
    [InlineData(DatabaseEngine.MariaDb, ScriptMode.CreateIfNotExists, "ADD COLUMN IF NOT EXISTS")]
    [InlineData(DatabaseEngine.MariaDb, ScriptMode.CreateOrUpdate, "MODIFY COLUMN")]
    [InlineData(DatabaseEngine.MySql, ScriptMode.CreateOrUpdate, "MODIFY COLUMN")]
    public void BuildGuardedColumnScript_GeneratesIdempotentDdlAndPassesSqlGate(
        DatabaseEngine engine,
        ScriptMode mode,
        string expectedFragment)
    {
        var schema = engine == DatabaseEngine.SqlServer ? "dbo" : "public";
        var col = new ColumnDdlSpec("status", "varchar(50)", false, "'pending'");
        var sql = DbScriptBuilder.BuildGuardedColumnScript(engine, schema, "orders", col, mode);

        Assert.Contains(expectedFragment, sql, StringComparison.OrdinalIgnoreCase);

        var gate = new SqlGate();
        var analysis = gate.Analyze(sql, engine);
        Assert.False(analysis.HasHardDenial, $"Unexpected gate denial for {engine} {mode}: {string.Join("; ", analysis.ParseErrors.Concat(analysis.HardDenials))}");
    }

    [Theory]
    [InlineData(DatabaseEngine.SqlServer, "Procedure", ScriptMode.CreateOrUpdate, "CREATE OR ALTER PROCEDURE")]
    [InlineData(DatabaseEngine.SqlServer, "Function", ScriptMode.CreateOrUpdate, "CREATE OR ALTER FUNCTION")]
    [InlineData(DatabaseEngine.SqlServer, "View", ScriptMode.CreateOrUpdate, "CREATE OR ALTER VIEW")]
    [InlineData(DatabaseEngine.PostgreSql, "Function", ScriptMode.CreateOrUpdate, "CREATE OR REPLACE FUNCTION")]
    [InlineData(DatabaseEngine.PostgreSql, "View", ScriptMode.CreateOrUpdate, "CREATE OR REPLACE VIEW")]
    [InlineData(DatabaseEngine.MySql, "Procedure", ScriptMode.CreateOrUpdate, "DROP PROCEDURE IF EXISTS")]
    [InlineData(DatabaseEngine.MariaDb, "View", ScriptMode.CreateOrUpdate, "CREATE OR REPLACE VIEW")]
    public void BuildGuardedRoutineOrViewScript_GeneratesCreateOrAlterAndPassesSqlGate(
        DatabaseEngine engine,
        string objectType,
        ScriptMode mode,
        string expectedFragment)
    {
        var schema = engine == DatabaseEngine.SqlServer ? "dbo" : "public";
        var raw = objectType switch
        {
            "Procedure" when engine == DatabaseEngine.SqlServer => $"CREATE PROCEDURE [{schema}].[usp_test] AS BEGIN SELECT 1; END;",
            "Procedure" => $"CREATE PROCEDURE `{schema}`.`usp_test`() BEGIN SELECT 1; END",
            "Function" when engine == DatabaseEngine.SqlServer => $"CREATE FUNCTION [{schema}].[fn_test]() RETURNS INT AS BEGIN RETURN 1; END;",
            "Function" => $"CREATE FUNCTION \"{schema}\".\"fn_test\"() RETURNS int LANGUAGE sql AS $$ SELECT 1; $$;",
            "View" when engine == DatabaseEngine.PostgreSql => "SELECT 1 AS id;",
            _ => $"CREATE VIEW [{schema}].[vw_test] AS SELECT 1 AS id;"
        };

        var sql = DbScriptBuilder.BuildGuardedRoutineOrViewScript(engine, schema, "test_obj", objectType, raw, mode);
        Assert.Contains(expectedFragment, sql, StringComparison.OrdinalIgnoreCase);

        var gate = new SqlGate();
        var analysis = gate.Analyze(sql, engine);
        Assert.False(analysis.HasHardDenial, $"Unexpected gate denial for {engine} {objectType}: {string.Join("; ", analysis.ParseErrors.Concat(analysis.HardDenials))}");
    }

    [Fact]
    public void SqlGate_DialectUniqueIndex_ResolvesToIndexTarget()
    {
        var gate = new SqlGate();
        var analysis = gate.Analyze("CREATE UNIQUE INDEX IF NOT EXISTS ix_users_email ON public.users (email);", DatabaseEngine.PostgreSql);
        Assert.False(analysis.HasHardDenial, string.Join("; ", analysis.ParseErrors.Concat(analysis.HardDenials)));
        Assert.Contains(Perm.Create, analysis.Requirements);
    }

    [Fact]
    public async Task DatabaseToolsService_EnforcesObjectExclusionsOnScriptsAndIndexes()
    {
        await using var appConn = new SqliteConnection("Data Source=:memory:");
        await appConn.OpenAsync();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(appConn).Options;
        await using (var init = new ApplicationDbContext(options)) await init.Database.EnsureCreatedAsync();

        var factory = new TestDbContextFactory(options);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Encryption:Key"] = Convert.ToBase64String(new byte[32])
        }).Build();
        var crypto = new CryptoService(config);
        var memCache = new MemoryCache(new MemoryCacheOptions());
        var permissions = new PermissionService(factory, memCache);
        var audit = new AuditService(factory, NullLogger<AuditService>.Instance);

        var stubProvider = new StubToolsProvider();
        var providerFactory = new DatabaseProviderFactory(new Dictionary<DatabaseEngine, IDatabaseProvider>
        {
            [DatabaseEngine.SqlServer] = stubProvider
        });
        var tools = new DatabaseToolsService(factory, crypto, providerFactory, permissions, audit);

        var dbId = Guid.NewGuid();
        await using (var db = await factory.CreateDbContextAsync())
        {
            db.Users.Add(new ApplicationUser { Id = TestActor.UserId, UserName = TestActor.UserName, Email = TestActor.UserName, IsActive = true });
            db.ManagedDatabases.Add(new ManagedDatabase
            {
                Id = dbId,
                Name = "TestDb",
                Engine = DatabaseEngine.SqlServer,
                Environment = "Development",
                IsActive = true,
                IncludedObjects = "*",
                ExcludedObjects = "dbo.secrets",
                EncryptedConnectionString = crypto.Encrypt("Server=.;Database=Test;User Id=u;Password=p;")
            });
            db.PermissionGrants.Add(new PermissionGrant
            {
                DatabaseId = dbId,
                UserId = TestActor.UserId,
                PermissionCode = Perm.Select
            });
            await db.SaveChangesAsync();
        }

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            tools.GetGuardedObjectScriptAsync(TestActor, dbId, "dbo", "secrets", "Table", ScriptMode.CreateOrUpdate));

        var (_, indexes) = await tools.GetIndexesAsync(TestActor, dbId);
        Assert.Single(indexes);
        Assert.Equal("orders", indexes[0].TableName);
    }

    private sealed class TestDbContextFactory(DbContextOptions<ApplicationDbContext> options) : IDbContextFactory<ApplicationDbContext>
    {
        public ApplicationDbContext CreateDbContext() => new(options);
        public Task<ApplicationDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) => Task.FromResult(new ApplicationDbContext(options));
    }

    private sealed class StubToolsProvider : IDatabaseProvider
    {
        public DatabaseEngine Engine => DatabaseEngine.SqlServer;
        public string DisplayName => "Stub";
        public System.Data.Common.DbConnection CreateConnection(string connectionString) => new SqliteConnection("Data Source=:memory:");
        public (bool Valid, string? Error) ValidateConnectionString(string connectionString) => (true, null);
        public Task<(bool Ok, string Message)> TestAsync(string connectionString) => Task.FromResult((true, "OK"));
        public Task<TargetTelemetry> CollectTelemetryAsync(string connectionString, CancellationToken ct = default) => Task.FromResult(new TargetTelemetry());
        public Task<List<DbObjectInfo>> LoadMetadataAsync(string connectionString, CancellationToken ct = default) => Task.FromResult(new List<DbObjectInfo>());
        public Task<ExecutionPlanDto?> ExplainPlanAsync(string connectionString, string sql, int timeoutSeconds, CancellationToken ct = default) => Task.FromResult<ExecutionPlanDto?>(null);
        public (string Outcome, string ErrorMessage, int? ErrorLine) TranslateException(Exception ex, int timeoutSeconds) => ("Error", ex.Message, null);
        public void RegisterMessageListener(System.Data.Common.DbConnection connection, Action<string> onMessage) { }

        public Task<List<TableIndexInfo>> GetIndexesAsync(string connectionString, string? schema = null, string? tableName = null, CancellationToken ct = default)
            => Task.FromResult(new List<TableIndexInfo>
            {
                new("dbo", "orders", "IX_orders_status", "NONCLUSTERED", false, false, "status"),
                new("dbo", "secrets", "IX_secrets_key", "NONCLUSTERED", true, false, "api_key")
            });
    }
}
