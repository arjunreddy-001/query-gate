using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using DbAccessManager.Data;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Microsoft.Data.SqlClient;
using Testcontainers.MariaDb;
using Testcontainers.MsSql;
using Testcontainers.MySql;
using Testcontainers.PostgreSql;
using Xunit;

namespace DbAccessManager.Tests.Fixtures;

public sealed class MultiEngineContainerFixture : IAsyncLifetime
{
    public const string TestLabelKey = "query-gate-test";
    public const string TestLabelValue = "true";
    private const string StrongPassword = "Test_Password_123!";

    private readonly ConcurrentDictionary<DatabaseEngine, string> _connectionStrings = new();
    private readonly ConcurrentDictionary<DatabaseEngine, IContainer> _containers = new();
    private readonly ConcurrentDictionary<DatabaseEngine, string> _errors = new();

    public bool IsAvailable(DatabaseEngine engine) => _connectionStrings.ContainsKey(engine);

    public string GetConnectionString(DatabaseEngine engine) =>
        _connectionStrings.TryGetValue(engine, out var cs)
            ? cs
            : throw new InvalidOperationException($"Container for {engine} is not available. {_errors.GetValueOrDefault(engine)}");

    public string? GetUnavailableReason(DatabaseEngine engine) => _errors.GetValueOrDefault(engine);

    public static string ResolveMsSqlImage()
    {
        var configured = Environment.GetEnvironmentVariable("TEST_MSSQL_IMAGE");
        if (!string.IsNullOrWhiteSpace(configured)) return configured.Trim();

        return RuntimeInformation.ProcessArchitecture == Architecture.Arm64
            ? "mcr.microsoft.com/azure-sql-edge:latest"
            : "mcr.microsoft.com/mssql/server:2022-latest";
    }

    public async Task InitializeAsync()
    {
        var tasks = new[]
        {
            StartPostgreSqlAsync(),
            StartMySqlAsync(),
            StartMariaDbAsync(),
            StartSqlServerAsync()
        };

        await Task.WhenAll(tasks);
    }

    private async Task StartPostgreSqlAsync()
    {
        try
        {
            var container = new PostgreSqlBuilder("postgres:16-alpine")
                .WithDatabase("test_db")
                .WithUsername("test_user")
                .WithPassword(StrongPassword)
                .WithLabel(TestLabelKey, TestLabelValue)
                .Build();

            await container.StartAsync();
            _containers[DatabaseEngine.PostgreSql] = container;
            var connStr = container.GetConnectionString();
            await EngineSchemaSeeder.SeedAsync(DatabaseEngine.PostgreSql, connStr);
            _connectionStrings[DatabaseEngine.PostgreSql] = connStr;
        }
        catch (Exception ex)
        {
            _errors[DatabaseEngine.PostgreSql] = ex.Message;
        }
    }

    private async Task StartMySqlAsync()
    {
        try
        {
            var container = new MySqlBuilder("mysql:8.4")
                .WithDatabase("test_db")
                .WithUsername("root")
                .WithPassword(StrongPassword)
                .WithLabel(TestLabelKey, TestLabelValue)
                .Build();

            await container.StartAsync();
            _containers[DatabaseEngine.MySql] = container;
            var connStr = container.GetConnectionString();
            await EngineSchemaSeeder.SeedAsync(DatabaseEngine.MySql, connStr);
            _connectionStrings[DatabaseEngine.MySql] = connStr;
        }
        catch (Exception ex)
        {
            _errors[DatabaseEngine.MySql] = ex.Message;
        }
    }

    private async Task StartMariaDbAsync()
    {
        try
        {
            var container = new MariaDbBuilder("mariadb:11")
                .WithDatabase("test_db")
                .WithUsername("root")
                .WithPassword(StrongPassword)
                .WithLabel(TestLabelKey, TestLabelValue)
                .Build();

            await container.StartAsync();
            _containers[DatabaseEngine.MariaDb] = container;
            var connStr = container.GetConnectionString();
            await EngineSchemaSeeder.SeedAsync(DatabaseEngine.MariaDb, connStr);
            _connectionStrings[DatabaseEngine.MariaDb] = connStr;
        }
        catch (Exception ex)
        {
            _errors[DatabaseEngine.MariaDb] = ex.Message;
        }
    }

    private async Task StartSqlServerAsync()
    {
        try
        {
            var image = ResolveMsSqlImage();
            var builder = new MsSqlBuilder(image)
                .WithPassword(StrongPassword)
                .WithLabel(TestLabelKey, TestLabelValue);

            if (image.Contains("azure-sql-edge", StringComparison.OrdinalIgnoreCase))
            {
                // azure-sql-edge does not ship /opt/mssql-tools/bin/sqlcmd, so wait on TCP 1433 and probe via SqlConnection.
                builder = builder.WithWaitStrategy(Wait.ForUnixContainer().UntilInternalTcpPortIsAvailable(1433));
            }

            var container = builder.Build();
            await container.StartAsync();
            _containers[DatabaseEngine.SqlServer] = container;

            var connBuilder = new SqlConnectionStringBuilder(container.GetConnectionString())
            {
                InitialCatalog = "test_db",
                TrustServerCertificate = true,
                ConnectTimeout = 5
            };
            var connStr = connBuilder.ConnectionString;

            var deadline = DateTime.UtcNow.AddSeconds(45);
            Exception? lastEx = null;
            while (DateTime.UtcNow < deadline)
            {
                try
                {
                    await EngineSchemaSeeder.SeedAsync(DatabaseEngine.SqlServer, connStr);
                    _connectionStrings[DatabaseEngine.SqlServer] = connStr;
                    return;
                }
                catch (Exception ex)
                {
                    lastEx = ex;
                    await Task.Delay(1000);
                }
            }

            throw lastEx ?? new TimeoutException("SQL Server container did not become ready for seeding.");
        }
        catch (Exception ex)
        {
            _errors[DatabaseEngine.SqlServer] = ex.Message;
        }
    }

    public async Task DisposeAsync()
    {
        var disposeTasks = _containers.Values.Select(async container =>
        {
            try
            {
                await container.DisposeAsync();
            }
            catch
            {
                // Best effort so one container disposal error does not leak others.
            }
        });
        await Task.WhenAll(disposeTasks);
        _containers.Clear();
        _connectionStrings.Clear();
    }
}
