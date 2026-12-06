using System.Data.Common;
using DbAccessManager.Data;
using DbAccessManager.Security;
using DbAccessManager.Services;
using DbAccessManager.Services.Providers;
using DbAccessManager.Tests.Fixtures;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace DbAccessManager.Tests;

[Collection(LiveContainersCollection.Name)]
[Trait("Category", "LiveContainer")]
public sealed class QueryWorkspaceExecutionTests(MultiEngineContainerFixture fixture)
{
    private const string AnalystUserId = "analyst-user-1";
    private const string AnalystEmail = "analyst@querygate.test";

    private static readonly Actor AnalystActor = new(
        AnalystUserId,
        AnalystEmail,
        "127.0.0.1",
        "QueryWorkspaceExecutionTests");

    public static TheoryData<DatabaseEngine> AllEngines => new()
    {
        DatabaseEngine.PostgreSql,
        DatabaseEngine.MySql,
        DatabaseEngine.MariaDb,
        DatabaseEngine.SqlServer
    };

    private async Task<(QueryWorkspaceTestHost Host, ManagedDatabase Db)?> CreateHostWithAllPermissionsAsync(
        DatabaseEngine engine,
        int maxRows = 1000,
        string environment = "Development",
        string? includedObjects = null,
        string? excludedObjects = null)
    {
        if (!fixture.IsAvailable(engine)) return null;

        var host = new QueryWorkspaceTestHost();
        await host.SeedUserAsync(AnalystUserId, AnalystEmail, Roles.Developer);
        var db = await host.RegisterDatabaseAsync(
            engine,
            fixture.GetConnectionString(engine),
            name: $"Workspace-{engine}",
            environment: environment,
            maxRows: maxRows,
            includedObjects: includedObjects,
            excludedObjects: excludedObjects);

        await host.GrantUserPermissionsAsync(
            AnalystUserId,
            db.Id,
            Perm.Select,
            Perm.Insert,
            Perm.Update,
            Perm.Delete,
            Perm.Create,
            Perm.Alter,
            Perm.Drop,
            Perm.Truncate,
            Perm.Execute,
            Perm.Export);

        return (host, db);
    }

    [Theory]
    [MemberData(nameof(AllEngines))]
    public async Task ReadQueries_JoinCteWindowAggregateAndMultiResultSet_SucceedAcrossEngines(DatabaseEngine engine)
    {
        var setup = await CreateHostWithAllPermissionsAsync(engine);
        if (setup is null) return;
        await using var host = setup.Value.Host;
        var db = setup.Value.Db;
        await host.GrantUserPermissionsAsync(AnalystUserId, db.Id, Perm.Unmask);

        // 1. JOIN + GROUP BY + HAVING + ORDER BY
        var aggSql = """
            SELECT c.full_name, COUNT(o.id) AS order_count, SUM(o.amount) AS total_spend
            FROM customers c
            JOIN orders o ON o.customer_id = c.id
            GROUP BY c.full_name
            HAVING COUNT(o.id) >= 1
            ORDER BY total_spend DESC;
            """;

        var aggResult = await host.Execution.ExecuteAsync(AnalystActor, new ExecutionOptions
        {
            DatabaseId = db.Id,
            SqlText = aggSql
        });

        Assert.True(aggResult.Ok, aggResult.Error);
        Assert.Single(aggResult.ResultSets);
        Assert.Equal(3, aggResult.RowsReturned);
        Assert.Equal("Bob Smith", aggResult.ResultSets[0].Rows[0][0]);

        // 2. CTE + Window Function + DISTINCT + LIMIT/TOP
        var cteSql = engine == DatabaseEngine.SqlServer
            ? """
              WITH ranked AS (
                  SELECT c.full_name, o.status, o.amount,
                         ROW_NUMBER() OVER (PARTITION BY o.customer_id ORDER BY o.amount DESC) AS rn
                  FROM customers c
                  JOIN orders o ON o.customer_id = c.id
              )
              SELECT TOP 2 full_name, status, amount, rn
              FROM ranked
              WHERE rn = 1
              ORDER BY amount DESC;
              """
            : """
              WITH ranked AS (
                  SELECT c.full_name, o.status, o.amount,
                         ROW_NUMBER() OVER (PARTITION BY o.customer_id ORDER BY o.amount DESC) AS rn
                  FROM customers c
                  JOIN orders o ON o.customer_id = c.id
              )
              SELECT full_name, status, amount, rn
              FROM ranked
              WHERE rn = 1
              ORDER BY amount DESC
              LIMIT 2;
              """;

        var cteResult = await host.Execution.ExecuteAsync(AnalystActor, new ExecutionOptions
        {
            DatabaseId = db.Id,
            SqlText = cteSql
        });

        Assert.True(cteResult.Ok, cteResult.Error);
        Assert.Equal(2, cteResult.RowsReturned);
        Assert.Equal(4, cteResult.ResultSets[0].Columns.Count);

        // 3. Multi-statement batch returning multiple ResultSets + binary/null normalization
        var multiBatchSql = engine == DatabaseEngine.SqlServer
            ? """
              SELECT id, status, notes, payload FROM orders WHERE id = 1
              GO
              SELECT sku, name, price FROM products ORDER BY id;
              """
            : """
              SELECT id, status, notes, payload FROM orders WHERE id = 1;
              SELECT sku, name, price FROM products ORDER BY id;
              """;

        var multiResult = await host.Execution.ExecuteAsync(AnalystActor, new ExecutionOptions
        {
            DatabaseId = db.Id,
            SqlText = multiBatchSql
        });

        Assert.True(multiResult.Ok, multiResult.Error);
        Assert.Equal(2, multiResult.ResultSets.Count);
        Assert.StartsWith("0xDEADBEEF", multiResult.ResultSets[0].Rows[0][3]?.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(3, multiResult.ResultSets[1].Rows.Count);

        // 4. Verify AuditLogs and QueryHistory recorded
        await using var appDb = await host.Factory.CreateDbContextAsync();
        var historyCount = await appDb.QueryHistory.CountAsync(h => h.UserId == AnalystUserId && h.DatabaseId == db.Id);
        var auditCount = await appDb.AuditLogs.CountAsync(a => a.UserId == AnalystUserId && a.DatabaseId == db.Id && a.Outcome == "Success");
        Assert.Equal(3, historyCount);
        Assert.Equal(3, auditCount);
    }

    [Theory]
    [MemberData(nameof(AllEngines))]
    public async Task ReadQuery_MaxRowsLimit_TruncatesResultSetAndFlagsTruncated(DatabaseEngine engine)
    {
        var setup = await CreateHostWithAllPermissionsAsync(engine, maxRows: 2);
        if (setup is null) return;
        await using var host = setup.Value.Host;
        var db = setup.Value.Db;

        var result = await host.Execution.ExecuteAsync(AnalystActor, new ExecutionOptions
        {
            DatabaseId = db.Id,
            SqlText = "SELECT id, status, amount FROM orders ORDER BY id;"
        });

        Assert.True(result.Ok, result.Error);
        Assert.Single(result.ResultSets);
        Assert.True(result.ResultSets[0].Truncated);
        Assert.Equal(2, result.ResultSets[0].Rows.Count);
        Assert.Equal(2, result.RowsReturned);
    }

    [Theory]
    [MemberData(nameof(AllEngines))]
    public async Task DryRunMode_ExecutesDmlAndRollsBackAllChanges(DatabaseEngine engine)
    {
        var setup = await CreateHostWithAllPermissionsAsync(engine);
        if (setup is null) return;
        await using var host = setup.Value.Host;
        var db = setup.Value.Db;

        var before = await host.Execution.ExecuteAsync(AnalystActor, new ExecutionOptions
        {
            DatabaseId = db.Id,
            SqlText = "SELECT counter FROM scratch_writes WHERE label = 'seed-row-1';"
        });
        Assert.True(before.Ok, before.Error);
        var originalCounter = Convert.ToInt32(before.ResultSets[0].Rows[0][0]);

        var dryRunResult = await host.Execution.ExecuteAsync(AnalystActor, new ExecutionOptions
        {
            DatabaseId = db.Id,
            DryRun = true,
            SqlText = """
                INSERT INTO scratch_writes (label, counter) VALUES ('dry-run-temp', 777);
                UPDATE scratch_writes SET counter = counter + 500 WHERE label = 'seed-row-1';
                DELETE FROM scratch_writes WHERE label = 'seed-row-2';
                """
        });

        Assert.True(dryRunResult.Ok, dryRunResult.Error);
        Assert.True(dryRunResult.RowsAffected >= 3);
        Assert.Contains(dryRunResult.Messages, m => m.Contains("rolled back", StringComparison.OrdinalIgnoreCase));

        var after = await host.Execution.ExecuteAsync(AnalystActor, new ExecutionOptions
        {
            DatabaseId = db.Id,
            SqlText = "SELECT label, counter FROM scratch_writes ORDER BY id;"
        });

        Assert.True(after.Ok, after.Error);
        Assert.Equal(2, after.ResultSets[0].Rows.Count);
        Assert.Equal(originalCounter, Convert.ToInt32(after.ResultSets[0].Rows[0][1]));
    }

    [Theory]
    [MemberData(nameof(AllEngines))]
    public async Task CommittedDml_And_UnfilteredWriteConfirmation_WorkAcrossEngines(DatabaseEngine engine)
    {
        var setup = await CreateHostWithAllPermissionsAsync(engine);
        if (setup is null) return;
        await using var host = setup.Value.Host;
        var db = setup.Value.Db;

        var tag = "tag-" + Guid.NewGuid().ToString("N")[..8];

        // 1. Insert isolated row
        var ins = await host.Execution.ExecuteAsync(AnalystActor, new ExecutionOptions
        {
            DatabaseId = db.Id,
            SqlText = $"INSERT INTO scratch_writes (label, counter) VALUES ('{tag}', 42);"
        });
        Assert.True(ins.Ok, ins.Error);
        Assert.Equal(1, ins.RowsAffected);

        // 2. Filtered update
        var upd = await host.Execution.ExecuteAsync(AnalystActor, new ExecutionOptions
        {
            DatabaseId = db.Id,
            SqlText = $"UPDATE scratch_writes SET counter = 84 WHERE label = '{tag}';"
        });
        Assert.True(upd.Ok, upd.Error);
        Assert.Equal(1, upd.RowsAffected);

        // 3. Unfiltered write without confirmation -> NeedsConfirmation
        var unconfirmed = await host.Execution.ExecuteAsync(AnalystActor, new ExecutionOptions
        {
            DatabaseId = db.Id,
            SqlText = "UPDATE scratch_writes SET counter = counter + 1;",
            ConfirmUnfilteredWrites = false
        });
        Assert.False(unconfirmed.Ok);
        Assert.Equal("NeedsConfirmation", unconfirmed.Outcome);
        Assert.NotEmpty(unconfirmed.UnfilteredWrites);

        // 4. Delete the temporary row with WHERE
        var del = await host.Execution.ExecuteAsync(AnalystActor, new ExecutionOptions
        {
            DatabaseId = db.Id,
            SqlText = $"DELETE FROM scratch_writes WHERE label = '{tag}';"
        });
        Assert.True(del.Ok, del.Error);
        Assert.Equal(1, del.RowsAffected);
    }

    [Theory]
    [MemberData(nameof(AllEngines))]
    public async Task DdlLifecycle_CreateAlterTruncateDrop_UpdatesMetadataAcrossEngines(DatabaseEngine engine)
    {
        var setup = await CreateHostWithAllPermissionsAsync(engine);
        if (setup is null) return;
        await using var host = setup.Value.Host;
        var db = setup.Value.Db;

        var tempTable = "ddl_probe_" + Guid.NewGuid().ToString("N")[..8];

        try
        {
            var createRes = await host.Execution.ExecuteAsync(AnalystActor, new ExecutionOptions
            {
                DatabaseId = db.Id,
                SqlText = $"CREATE TABLE {tempTable} (id INT PRIMARY KEY, title VARCHAR(80));"
            });
            Assert.True(createRes.Ok, createRes.Error);

            var alterRes = await host.Execution.ExecuteAsync(AnalystActor, new ExecutionOptions
            {
                DatabaseId = db.Id,
                SqlText = $"ALTER TABLE {tempTable} ADD note VARCHAR(100);"
            });
            Assert.True(alterRes.Ok, alterRes.Error);

            var metaAfterCreate = await host.Metadata.GetAsync(db.Id, refresh: true);
            var tableInfo = metaAfterCreate.FirstOrDefault(o => o.Name.Equals(tempTable, StringComparison.OrdinalIgnoreCase));
            Assert.NotNull(tableInfo);
            Assert.Contains(tableInfo.Columns, c => c.Equals("note", StringComparison.OrdinalIgnoreCase));

            var insertRes = await host.Execution.ExecuteAsync(AnalystActor, new ExecutionOptions
            {
                DatabaseId = db.Id,
                SqlText = $"INSERT INTO {tempTable} (id, title, note) VALUES (1, 'alpha', 'first');"
            });
            Assert.True(insertRes.Ok, insertRes.Error);

            var truncRes = await host.Execution.ExecuteAsync(AnalystActor, new ExecutionOptions
            {
                DatabaseId = db.Id,
                SqlText = $"TRUNCATE TABLE {tempTable};"
            });
            Assert.True(truncRes.Ok, truncRes.Error);

            var countAfterTrunc = await host.Execution.ExecuteAsync(AnalystActor, new ExecutionOptions
            {
                DatabaseId = db.Id,
                SqlText = $"SELECT COUNT(*) FROM {tempTable};"
            });
            Assert.True(countAfterTrunc.Ok, countAfterTrunc.Error);
            Assert.Equal(0, Convert.ToInt32(countAfterTrunc.ResultSets[0].Rows[0][0]));
        }
        finally
        {
            await host.Execution.ExecuteAsync(AnalystActor, new ExecutionOptions
            {
                DatabaseId = db.Id,
                SqlText = $"DROP TABLE {tempTable};"
            });
        }

        var metaAfterDrop = await host.Metadata.GetAsync(db.Id, refresh: true);
        Assert.DoesNotContain(metaAfterDrop, o => o.Name.Equals(tempTable, StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [MemberData(nameof(AllEngines))]
    public async Task ImpactAssessment_EvaluatesDmlDdlAndReadOnlyWithoutMutatingData(DatabaseEngine engine)
    {
        var setup = await CreateHostWithAllPermissionsAsync(engine);
        if (setup is null) return;
        await using var host = setup.Value.Host;
        var db = setup.Value.Db;

        // 1. Read-only SELECT -> HasImpact = false
        var readImpact = await host.Execution.AssessImpactAsync(AnalystActor, new ExecutionOptions
        {
            DatabaseId = db.Id,
            SqlText = "SELECT * FROM orders;"
        });
        Assert.False(readImpact.HasImpact);
        Assert.Null(readImpact.Error);

        // 2. Filtered UPDATE -> reports exact affected count and rolls back
        var updateImpact = await host.Execution.AssessImpactAsync(AnalystActor, new ExecutionOptions
        {
            DatabaseId = db.Id,
            SqlText = "UPDATE orders SET status = 'archived' WHERE status = 'paid';"
        });
        Assert.True(updateImpact.HasImpact, updateImpact.Error);
        Assert.Equal(2, updateImpact.TotalRowsAffected);
        Assert.Single(updateImpact.Items);

        // Confirm paid orders were not actually modified
        var verify = await host.Execution.ExecuteAsync(AnalystActor, new ExecutionOptions
        {
            DatabaseId = db.Id,
            SqlText = "SELECT COUNT(*) FROM orders WHERE status = 'paid';"
        });
        Assert.Equal(2, Convert.ToInt32(verify.ResultSets[0].Rows[0][0]));

        // 3. Unfiltered DELETE -> includes unfiltered warning and danger severity
        var unfilteredImpact = await host.Execution.AssessImpactAsync(AnalystActor, new ExecutionOptions
        {
            DatabaseId = db.Id,
            SqlText = "DELETE FROM scratch_writes;"
        });
        Assert.True(unfilteredImpact.HasImpact, unfilteredImpact.Error);
        Assert.Contains(unfilteredImpact.Warnings, w => w.Contains("WHERE", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(unfilteredImpact.Items, i => i.Severity == "danger");

        // 4. DROP TABLE -> ExistingRowCount reported
        var dropImpact = await host.Execution.AssessImpactAsync(AnalystActor, new ExecutionOptions
        {
            DatabaseId = db.Id,
            SqlText = "DROP TABLE products;"
        });
        Assert.True(dropImpact.HasImpact);
        Assert.Contains(dropImpact.Items, i => i.StatementType == "DROP" && i.ExistingRowCount == 3);
    }

    [Theory]
    [MemberData(nameof(AllEngines))]
    public async Task ExplainPlan_GeneratesExecutionPlanAndAuditLogAcrossEngines(DatabaseEngine engine)
    {
        var setup = await CreateHostWithAllPermissionsAsync(engine);
        if (setup is null) return;
        await using var host = setup.Value.Host;
        var db = setup.Value.Db;

        var planResult = await host.Execution.GetEstimatedPlanAsync(
            AnalystActor,
            db.Id,
            "SELECT c.full_name, o.amount FROM customers c JOIN orders o ON o.customer_id = c.id WHERE o.amount > 50;");

        Assert.True(planResult.Ok, planResult.Error);
        Assert.NotNull(planResult.ExecutionPlan);
        Assert.False(string.IsNullOrWhiteSpace(planResult.ExecutionPlan!.RawXml));
        Assert.True(planResult.ExecutionPlan.Operators.Count > 0 || planResult.ExecutionPlan.TotalCost > 0);

        await using var appDb = await host.Factory.CreateDbContextAsync();
        var explainAudit = await appDb.AuditLogs.FirstOrDefaultAsync(a => a.DatabaseId == db.Id && a.Action == "ExplainPlan");
        Assert.NotNull(explainAudit);
        Assert.Equal("Success", explainAudit.Outcome);
    }

    [Theory]
    [MemberData(nameof(AllEngines))]
    public async Task ParameterizedExecution_BindsParametersSafelyAndResistsSqlInjection(DatabaseEngine engine)
    {
        var setup = await CreateHostWithAllPermissionsAsync(engine);
        if (setup is null) return;
        await using var host = setup.Value.Host;
        var db = setup.Value.Db;

        // Bound parameter syntax (:status and {{minAmount}})
        var sql = "SELECT id, status, amount FROM orders WHERE status = :status AND amount >= {{minAmount}} ORDER BY id;";
        var result = await host.Execution.ExecuteAsync(AnalystActor, new ExecutionOptions
        {
            DatabaseId = db.Id,
            SqlText = sql,
            Parameters = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["status"] = "paid",
                ["minAmount"] = 200m
            }
        });

        Assert.True(result.Ok, result.Error);
        Assert.Single(result.ResultSets);
        Assert.Single(result.ResultSets[0].Rows);
        Assert.Equal("paid", result.ResultSets[0].Rows[0][1]);

        // SQL injection string passed as a parameter value must execute safely as a literal
        var sqliResult = await host.Execution.ExecuteAsync(AnalystActor, new ExecutionOptions
        {
            DatabaseId = db.Id,
            SqlText = "SELECT id, full_name FROM customers WHERE full_name = :name;",
            Parameters = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["name"] = "Alice Johnson' OR '1'='1'; DROP TABLE customers;--"
            }
        });

        Assert.True(sqliResult.Ok, sqliResult.Error);
        Assert.Empty(sqliResult.ResultSets[0].Rows);
    }

    [Theory]
    [MemberData(nameof(AllEngines))]
    public async Task DataMasking_RedactsPiiColumnsWithoutUnmask_AndRevealsWithUnmask(DatabaseEngine engine)
    {
        var setup = await CreateHostWithAllPermissionsAsync(engine);
        if (setup is null) return;
        await using var host = setup.Value.Host;
        var db = setup.Value.Db;

        await host.SetMaskingEnabledAsync(true);

        const string sql = "SELECT full_name, email, phone, ssn, credit_card FROM customers ORDER BY id;";

        // Without Perm.Unmask -> masked
        var maskedResult = await host.Execution.ExecuteAsync(AnalystActor, new ExecutionOptions
        {
            DatabaseId = db.Id,
            SqlText = sql
        });

        Assert.True(maskedResult.Ok, maskedResult.Error);
        Assert.True(maskedResult.IsMasked);
        Assert.True(maskedResult.ResultSets[0].IsMasked);
        Assert.Contains(maskedResult.MaskedColumns, c => c.Equals("email", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(maskedResult.MaskedColumns, c => c.Equals("credit_card", StringComparison.OrdinalIgnoreCase));

        var emailColIdx = maskedResult.ResultSets[0].Columns.FindIndex(c => c.Equals("email", StringComparison.OrdinalIgnoreCase));
        var cardColIdx = maskedResult.ResultSets[0].Columns.FindIndex(c => c.Equals("credit_card", StringComparison.OrdinalIgnoreCase));
        Assert.NotEqual("alice.johnson@example.com", maskedResult.ResultSets[0].Rows[0][emailColIdx]?.ToString());
        Assert.NotEqual("4111-1111-1111-4242", maskedResult.ResultSets[0].Rows[0][cardColIdx]?.ToString());

        // Grant Perm.Unmask -> plaintext revealed
        await host.GrantUserPermissionsAsync(AnalystUserId, db.Id, Perm.Unmask);

        var unmaskedResult = await host.Execution.ExecuteAsync(AnalystActor, new ExecutionOptions
        {
            DatabaseId = db.Id,
            SqlText = sql
        });

        Assert.True(unmaskedResult.Ok, unmaskedResult.Error);
        Assert.False(unmaskedResult.IsMasked);
        Assert.Equal("alice.johnson@example.com", unmaskedResult.ResultSets[0].Rows[0][emailColIdx]?.ToString());
        Assert.Equal("4111-1111-1111-4242", unmaskedResult.ResultSets[0].Rows[0][cardColIdx]?.ToString());
    }

    [Theory]
    [MemberData(nameof(AllEngines))]
    public async Task SecurityGate_ObjectScoping_And_AuditDenials_EnforcedAcrossEngines(DatabaseEngine engine)
    {
        if (!fixture.IsAvailable(engine)) return;

        await using var host = new QueryWorkspaceTestHost();
        await host.SeedUserAsync(AnalystUserId, AnalystEmail, Roles.Developer);
        var db = await host.RegisterDatabaseAsync(
            engine,
            fixture.GetConnectionString(engine),
            excludedObjects: "orders");

        await host.GrantUserPermissionsAsync(AnalystUserId, db.Id, Perm.Select);

        // 1. Hard denial (GRANT / DROP USER)
        var hardDeny = await host.Execution.ExecuteAsync(AnalystActor, new ExecutionOptions
        {
            DatabaseId = db.Id,
            SqlText = "DROP USER evil_user;"
        });
        Assert.False(hardDeny.Ok);
        Assert.Equal("Denied", hardDeny.Outcome);

        // 2. Excluded object policy
        var excludedDeny = await host.Execution.ExecuteAsync(AnalystActor, new ExecutionOptions
        {
            DatabaseId = db.Id,
            SqlText = "SELECT * FROM orders;"
        });
        Assert.False(excludedDeny.Ok);
        Assert.Equal("Denied", excludedDeny.Outcome);
        Assert.Contains("excluded", excludedDeny.Error, StringComparison.OrdinalIgnoreCase);

        // 3. Missing write permission
        var missingPerm = await host.Execution.ExecuteAsync(AnalystActor, new ExecutionOptions
        {
            DatabaseId = db.Id,
            SqlText = "DELETE FROM customers WHERE id = 1;"
        });
        Assert.False(missingPerm.Ok);
        Assert.Equal("Denied", missingPerm.Outcome);
        Assert.Contains("DELETE", missingPerm.Error, StringComparison.OrdinalIgnoreCase);

        // 4. Allowed object succeeds
        var allowed = await host.Execution.ExecuteAsync(AnalystActor, new ExecutionOptions
        {
            DatabaseId = db.Id,
            SqlText = "SELECT id, full_name FROM customers ORDER BY id;"
        });
        Assert.True(allowed.Ok, allowed.Error);
    }

    [Theory]
    [MemberData(nameof(AllEngines))]
    public async Task ErrorTranslation_And_ConstraintErrors_ReturnAccurateOutcomeAndLine(DatabaseEngine engine)
    {
        var setup = await CreateHostWithAllPermissionsAsync(engine);
        if (setup is null) return;
        await using var host = setup.Value.Host;
        var db = setup.Value.Db;

        // 1. Error on line 3 (PostgreSQL includes position line on column errors; MySQL/MariaDB include 'at line 3' on syntax errors; SQL Server sets LineNumber on statement start line)
        var badLineSql = engine switch
        {
            DatabaseEngine.MySql or DatabaseEngine.MariaDb => "SELECT id\nFROM customers\nWHERE = 1;",
            DatabaseEngine.SqlServer => "SELECT 1 AS a;\nSELECT 2 AS b;\nSELECT * FROM nonexistent_table;",
            _ => "SELECT id\nFROM customers\nWHERE nonexistent_col = 1;"
        };
        var badColRes = await host.Execution.ExecuteAsync(AnalystActor, new ExecutionOptions
        {
            DatabaseId = db.Id,
            SqlText = badLineSql
        });
        Assert.False(badColRes.Ok);
        Assert.Equal("Error", badColRes.Outcome);
        Assert.NotNull(badColRes.Error);
        Assert.Equal(3, badColRes.ErrorLine);

        // 2. Foreign key constraint violation
        var fkViolation = await host.Execution.ExecuteAsync(AnalystActor, new ExecutionOptions
        {
            DatabaseId = db.Id,
            SqlText = "INSERT INTO orders (customer_id, status, amount) VALUES (999999, 'paid', 10.00);"
        });
        Assert.False(fkViolation.Ok);
        Assert.Equal("Error", fkViolation.Outcome);
        Assert.False(string.IsNullOrWhiteSpace(fkViolation.Error));
    }

    [Theory]
    [MemberData(nameof(AllEngines))]
    public async Task CancelRunningQuery_StopsExecutionWithCancelledOutcome(DatabaseEngine engine)
    {
        var setup = await CreateHostWithAllPermissionsAsync(engine);
        if (setup is null) return;
        await using var host = setup.Value.Host;
        var db = setup.Value.Db;

        var sleepSql = engine switch
        {
            DatabaseEngine.PostgreSql => "SELECT pg_sleep(10);",
            DatabaseEngine.MySql or DatabaseEngine.MariaDb => "SELECT SLEEP(10);",
            DatabaseEngine.SqlServer => "SELECT COUNT(*) FROM sys.all_objects a CROSS JOIN sys.all_objects b CROSS JOIN sys.all_objects c;",
            _ => "SELECT 1;"
        };

        var runId = Guid.NewGuid();
        var runTask = host.Execution.ExecuteAsync(AnalystActor, new ExecutionOptions
        {
            RunId = runId,
            DatabaseId = db.Id,
            SqlText = sleepSql,
            TimeoutSeconds = 30
        });

        // Wait briefly until execution registers in-flight, then cancel
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!host.Execution.Cancel(runId, AnalystUserId) && DateTime.UtcNow < deadline && !runTask.IsCompleted)
        {
            await Task.Delay(50);
        }

        var result = await runTask;
        Assert.False(result.Ok);
        Assert.Equal("Cancelled", result.Outcome);
    }

    [Theory]
    [MemberData(nameof(AllEngines))]
    public async Task WorkspaceTools_MetadataErDiagramIndexesGuardedScriptsAndExports_WorkAcrossEngines(DatabaseEngine engine)
    {
        var setup = await CreateHostWithAllPermissionsAsync(engine);
        if (setup is null) return;
        await using var host = setup.Value.Host;
        var db = setup.Value.Db;

        // 1. Metadata + ER diagram FK edges
        var objects = await host.Metadata.GetAsync(db.Id, refresh: true);
        Assert.Contains(objects, o => o.Name.Equals("customers", StringComparison.OrdinalIgnoreCase) && o.Type == "Table");
        Assert.Contains(objects, o => o.Name.Equals("orders", StringComparison.OrdinalIgnoreCase) && o.Type == "Table");
        Assert.Contains(objects, o => o.Name.Equals("v_customer_orders", StringComparison.OrdinalIgnoreCase) && o.Type == "View");

        var erData = await host.Metadata.GetErDiagramDataAsync(db.Id, fullSchema: true);
        Assert.True(erData.Nodes.Count >= 3);
        Assert.Contains(erData.Edges, e =>
            e.FromTable.Contains("orders", StringComparison.OrdinalIgnoreCase) &&
            e.ToTable.Contains("customers", StringComparison.OrdinalIgnoreCase));

        // 2. Indexes inspection
        var (idxEngine, indexes) = await host.Tools.GetIndexesAsync(AnalystActor, db.Id);
        Assert.Equal(engine, idxEngine);
        Assert.Contains(indexes, ix => ix.IndexName.Equals("ix_orders_customer_status", StringComparison.OrdinalIgnoreCase));

        // 3. Guarded DDL script generation for table
        var ordersObj = objects.First(o => o.Name.Equals("orders", StringComparison.OrdinalIgnoreCase));
        var guardedCreate = await host.Tools.GetGuardedObjectScriptAsync(
            AnalystActor, db.Id, ordersObj.Schema, ordersObj.Name, "Table", ScriptMode.CreateIfNotExists);
        Assert.False(string.IsNullOrWhiteSpace(guardedCreate));
        Assert.Contains("orders", guardedCreate, StringComparison.OrdinalIgnoreCase);

        // 4. Execute query and export in all supported formats
        var queryRes = await host.Execution.ExecuteAsync(AnalystActor, new ExecutionOptions
        {
            DatabaseId = db.Id,
            SqlText = "SELECT id, sku, name, price FROM products ORDER BY id;"
        });
        Assert.True(queryRes.Ok, queryRes.Error);
        var rs = queryRes.ResultSets[0];

        var auth = await host.Execution.AuthorizeExportAsync(AnalystActor, db.Id, rs.Rows.Count, "SELECT * FROM products", "Csv", db.Name);
        Assert.True(auth.Ok, auth.Error);

        var csv = ExportFormatters.ToCsv(rs.Columns, rs.Rows);
        var json = ExportFormatters.ToJson(rs.Columns, rs.Rows);
        var md = ExportFormatters.ToMarkdown(rs.Columns, rs.Rows);
        var xlsx = ExportFormatters.ToXlsx(rs.Columns, rs.Rows, "Products");
        var xlsb = ExportFormatters.ToXlsb(rs.Columns, rs.Rows, "Products");
        var insertSql = ExportFormatters.ToSqlInsert(rs.Columns, rs.Rows, "products", new HashSet<string>(), ["id"]);

        Assert.Contains("SKU-100", csv);
        Assert.Contains("SKU-100", json);
        Assert.Contains("| SKU-100 |", md);
        Assert.NotEmpty(xlsx);
        Assert.NotEmpty(xlsb);
        Assert.Contains("INSERT INTO", insertSql);
    }

    [Fact]
    public async Task EngineSpecific_ServerMessages_Routines_And_PostgresMixedCaseNormalization()
    {
        // PostgreSQL: mixed-case identifier normalization + RAISE NOTICE + function
        if (fixture.IsAvailable(DatabaseEngine.PostgreSql))
        {
            var setup = await CreateHostWithAllPermissionsAsync(DatabaseEngine.PostgreSql);
            if (setup is not null)
            {
                await using var host = setup.Value.Host;
                var db = setup.Value.Db;
                await host.GrantUserPermissionsAsync(AnalystUserId, db.Id, Perm.SysProcPrefix + "sp_get_customer_summary");

                // Ensure metadata is warm for PostgresSqlIdentifierNormalizer
                await host.Metadata.GetAsync(db.Id, refresh: true);

                var mixedRes = await host.Execution.ExecuteAsync(AnalystActor, new ExecutionOptions
                {
                    DatabaseId = db.Id,
                    SqlText = "SELECT * FROM public.AppLogs WHERE Level = 'Error';"
                });
                Assert.True(mixedRes.Ok, mixedRes.Error);
                Assert.Single(mixedRes.ResultSets[0].Rows);

                var fnRes = await host.Execution.ExecuteAsync(AnalystActor, new ExecutionOptions
                {
                    DatabaseId = db.Id,
                    SqlText = "SELECT fn_order_count(1) AS order_total;"
                });
                Assert.True(fnRes.Ok, fnRes.Error);
                Assert.Equal(2, Convert.ToInt32(fnRes.ResultSets[0].Rows[0][0]));
                Assert.Contains(fnRes.Messages, m => m.Contains("fn_order_count evaluated", StringComparison.OrdinalIgnoreCase));
            }
        }

        // SQL Server: EXEC stored procedure + PRINT InfoMessage listener
        if (fixture.IsAvailable(DatabaseEngine.SqlServer))
        {
            var setup = await CreateHostWithAllPermissionsAsync(DatabaseEngine.SqlServer);
            if (setup is not null)
            {
                await using var host = setup.Value.Host;
                var db = setup.Value.Db;
                await host.GrantUserPermissionsAsync(AnalystUserId, db.Id, Perm.SysProcPrefix + "sp_get_customer_summary");

                var procRes = await host.Execution.ExecuteAsync(AnalystActor, new ExecutionOptions
                {
                    DatabaseId = db.Id,
                    SqlText = "EXEC dbo.sp_get_customer_summary @p_customer_id = 1;"
                });
                Assert.True(procRes.Ok, procRes.Error);
                Assert.Single(procRes.ResultSets);
                Assert.Equal(2, Convert.ToInt32(procRes.ResultSets[0].Rows[0][2]));
                Assert.Contains(procRes.Messages, m => m.Contains("Summary notice for customer 1", StringComparison.OrdinalIgnoreCase));
            }
        }

        // MySQL & MariaDB: CALL stored procedure
        foreach (var myEngine in new[] { DatabaseEngine.MySql, DatabaseEngine.MariaDb })
        {
            if (!fixture.IsAvailable(myEngine)) continue;
            var setup = await CreateHostWithAllPermissionsAsync(myEngine);
            if (setup is null) continue;
            await using var host = setup.Value.Host;
            var db = setup.Value.Db;

            var callRes = await host.Execution.ExecuteAsync(AnalystActor, new ExecutionOptions
            {
                DatabaseId = db.Id,
                SqlText = "CALL sp_get_customer_summary(1);"
            });
            Assert.True(callRes.Ok, callRes.Error);
            Assert.Single(callRes.ResultSets);
            Assert.Equal(2, Convert.ToInt32(callRes.ResultSets[0].Rows[0][2]));
        }
    }
}
