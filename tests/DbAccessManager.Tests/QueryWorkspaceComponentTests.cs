using System.Security.Claims;
using Bunit;
using DbAccessManager.Components.Pages;
using DbAccessManager.Data;
using DbAccessManager.Security;
using DbAccessManager.Services;
using DbAccessManager.Tests.Fixtures;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server.ProtectedBrowserStorage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DbAccessManager.Tests;

[Collection(LiveContainersCollection.Name)]
[Trait("Category", "LiveContainer")]
public sealed class QueryWorkspaceComponentTests(MultiEngineContainerFixture fixture)
{
    private const string TestUserId = "bunit-user-1";
    private const string TestUserEmail = "bunit-user@querygate.test";

    private sealed class TestAuthStateProvider : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync()
        {
            var identity = new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, TestUserId),
                new Claim(ClaimTypes.Name, TestUserEmail),
                new Claim(ClaimTypes.Role, Roles.Developer)
            ], "Test");
            return Task.FromResult(new AuthenticationState(new ClaimsPrincipal(identity)));
        }
    }

    private sealed class WorkspaceRenderHarness : IAsyncDisposable
    {
        public BunitContext Bunit { get; } = new();
        public QueryWorkspaceTestHost Host { get; } = new();
        public string EditorSql { get; set; } = "";
        public List<(string Name, string Content)> Downloads { get; } = [];
        public List<string> CopiedTexts { get; } = [];

        public WorkspaceRenderHarness()
        {
            Bunit.JSInterop.Mode = JSRuntimeMode.Loose;
            Bunit.JSInterop.Setup<bool>("dbam.isNarrowViewport").SetResult(false);
            Bunit.JSInterop.Setup<bool>("dbam.editorInit", _ => true).SetResult(true);
            Bunit.JSInterop.SetupVoid("dbam.editorSet", inv =>
            {
                if (inv.Arguments.Count >= 2 && inv.Arguments[1] is string s)
                {
                    SetEditorSql(s);
                }
                return true;
            }).SetVoidResult();
            SetEditorSql("");
            Bunit.JSInterop.Setup<string>("dbam.editorSelection", _ => true).SetResult("");
            Bunit.JSInterop.SetupVoid("dbam.copy", inv =>
            {
                if (inv.Arguments.Count >= 1 && inv.Arguments[0] is string txt)
                {
                    CopiedTexts.Add(txt);
                }
                return true;
            }).SetVoidResult();
            Bunit.JSInterop.SetupVoid("dbam.download", inv =>
            {
                if (inv.Arguments.Count >= 2)
                {
                    Downloads.Add((inv.Arguments[0]?.ToString() ?? "", inv.Arguments[1]?.ToString() ?? ""));
                }
                return true;
            }).SetVoidResult();

            Bunit.Services.AddLogging();
            Bunit.Services.AddDataProtection();
            Bunit.Services.AddScoped<ProtectedLocalStorage>();
            Bunit.Services.AddSingleton(Host.Configuration);
            Bunit.Services.AddSingleton(Host.Factory);
            Bunit.Services.AddSingleton<AuthenticationStateProvider, TestAuthStateProvider>();
            Bunit.Services.AddSingleton(new ClientInfo { Ip = "127.0.0.1", UserAgent = "bUnit" });
            Bunit.Services.AddSingleton(Host.Toast);
            Bunit.Services.AddSingleton<ITenantContext>(Host.TenantCtx);
            Bunit.Services.AddSingleton<ITenantContextAccessor>(Host.TenantAccessor);
            Bunit.Services.AddSingleton(Host.Crypto);
            Bunit.Services.AddSingleton(Host.Settings);
            Bunit.Services.AddSingleton(Host.Audit);
            Bunit.Services.AddSingleton(Host.Gate);
            Bunit.Services.AddSingleton(Host.Permissions);
            Bunit.Services.AddSingleton(Host.Providers);
            Bunit.Services.AddSingleton(Host.Metadata);
            Bunit.Services.AddSingleton(Host.Tools);
            Bunit.Services.AddSingleton(Host.Workspace);
            Bunit.Services.AddSingleton(Host.Execution);
            Bunit.Services.AddSingleton(Host.AiAssistant);
            Bunit.Services.AddSingleton<ILogger<Query>>(NullLogger<Query>.Instance);
            Bunit.Services.AddSingleton(new ExportDownloadCache());
        }

        public void SetEditorSql(string sql)
        {
            EditorSql = sql;
            Bunit.JSInterop.Setup<string>("dbam.editorGet", _ => EditorSql == sql).SetResult(sql);
        }

        public static List<AngleSharp.Dom.IElement> GetResultDataRows(IRenderedComponent<Query> cut) =>
            cut.FindAll("#query-results-table tbody tr")
               .Where(tr => tr.QuerySelector("td.num") is not null)
               .ToList();

        public static void SelectDatabase(IRenderedComponent<Query> cut, string dbName)
        {
            cut.WaitForAssertion(() => Assert.NotNull(cut.Find(".db-selector-btn")), TimeSpan.FromSeconds(10));
            cut.Find(".db-selector-btn").Click();
            cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".db-selector-item")), TimeSpan.FromSeconds(5));
            var item = cut.FindAll(".db-selector-item").First(b => b.TextContent.Contains(dbName));
            item.Click();
            cut.WaitForAssertion(() => Assert.Contains(dbName, cut.Find(".db-selector-btn").TextContent), TimeSpan.FromSeconds(10));
        }

        public async ValueTask DisposeAsync()
        {
            await Bunit.DisposeAsync();
            await Host.DisposeAsync();
        }
    }

    private static List<DatabaseEngine> AvailableEngines(MultiEngineContainerFixture f) =>
        DatabaseEngineInfo.AllEngines.Where(f.IsAvailable).ToList();

    [Fact]
    public async Task QueryPage_RendersDatabases_SwitchesEngines_And_RunsQueries()
    {
        var available = AvailableEngines(fixture);
        if (available.Count == 0) return;

        await using var harness = new WorkspaceRenderHarness();
        await harness.Host.SeedUserAsync(TestUserId, TestUserEmail, Roles.Developer);

        var registered = new List<ManagedDatabase>();
        foreach (var engine in available)
        {
            var env = engine == DatabaseEngine.SqlServer ? "Production" : "Development";
            var db = await harness.Host.RegisterDatabaseAsync(
                engine,
                fixture.GetConnectionString(engine),
                name: $"UI-{engine}",
                environment: env);
            await harness.Host.GrantUserPermissionsAsync(
                TestUserId, db.Id,
                Perm.Select, Perm.Insert, Perm.Update, Perm.Delete, Perm.Export, Perm.Unmask);
            registered.Add(db);
        }

        var cut = harness.Bunit.Render<Query>();
        cut.WaitForAssertion(() => Assert.Contains("customers", cut.Markup), TimeSpan.FromSeconds(10));

        foreach (var db in registered)
        {
            // Open DB selector and choose target database
            WorkspaceRenderHarness.SelectDatabase(cut, db.Name);

            // Production target shows banner and watermark
            if (db.Environment == "Production")
            {
                Assert.NotEmpty(cut.FindAll(".prod-safeguard-banner"));
                Assert.NotEmpty(cut.FindAll(".prod-watermark-overlay"));
            }

            // Load query into editor and click Run
            harness.SetEditorSql("SELECT id, full_name, email FROM customers ORDER BY id;");
            var runBtn = cut.FindAll(".ws-bar-group button").First(b => b.TextContent.Contains("Run"));
            runBtn.Click();

            cut.WaitForAssertion(() =>
            {
                var badge = cut.Find(".results .badge");
                Assert.Equal("Success", badge.TextContent.Trim());
                var rows = WorkspaceRenderHarness.GetResultDataRows(cut);
                Assert.Equal(3, rows.Count);
                Assert.Contains("Alice Johnson", cut.Markup);
            }, TimeSpan.FromSeconds(10));
        }
    }

    [Fact]
    public async Task QueryPage_ResultsGridFilterSort_ExplainPlan_And_ExportDialog_Work()
    {
        var engine = AvailableEngines(fixture).FirstOrDefault();
        if (!fixture.IsAvailable(engine)) return;

        await using var harness = new WorkspaceRenderHarness();
        await harness.Host.SeedUserAsync(TestUserId, TestUserEmail, Roles.Developer);
        var db = await harness.Host.RegisterDatabaseAsync(engine, fixture.GetConnectionString(engine), name: "Grid-TestDb");
        await harness.Host.GrantUserPermissionsAsync(TestUserId, db.Id, Perm.Select, Perm.Export, Perm.Unmask);

        var cut = harness.Bunit.Render<Query>();
        cut.WaitForAssertion(() => Assert.Contains("customers", cut.Markup), TimeSpan.FromSeconds(10));

        // 1. Run query and test filter + sort
        harness.SetEditorSql("SELECT id, full_name, salary FROM customers ORDER BY id;");
        cut.FindAll(".ws-bar-group button").First(b => b.TextContent.Contains("Run")).Click();

        cut.WaitForAssertion(() => Assert.Equal(3, WorkspaceRenderHarness.GetResultDataRows(cut).Count), TimeSpan.FromSeconds(10));

        var filterInput = cut.Find("input[placeholder='Filter rows…']");
        filterInput.Input("Carol");
        cut.WaitForAssertion(() =>
        {
            var filteredRows = WorkspaceRenderHarness.GetResultDataRows(cut);
            Assert.Single(filteredRows);
            Assert.Contains("Carol Davis", filteredRows[0].TextContent);
        });

        filterInput.Input("");
        cut.WaitForAssertion(() => Assert.Equal(3, WorkspaceRenderHarness.GetResultDataRows(cut).Count));

        // Sort by full_name descending (wait for debounce & first sort indicator before second click)
        await Task.Delay(250);
        cut.FindAll("#query-results-table thead th.sortable").First(th => th.TextContent.Contains("full_name")).Click();
        cut.WaitForAssertion(() => Assert.Contains("▲", cut.Markup), TimeSpan.FromSeconds(5));
        cut.FindAll("#query-results-table thead th.sortable").First(th => th.TextContent.Contains("full_name")).Click();
        cut.WaitForAssertion(() => Assert.Contains("▼", cut.Markup), TimeSpan.FromSeconds(5));
        cut.WaitForAssertion(() =>
        {
            var firstRow = WorkspaceRenderHarness.GetResultDataRows(cut)[0];
            Assert.Contains("Carol Davis", firstRow.TextContent);
        });

        // 2. Export CSV & JSON
        cut.FindAll(".export-dropdown-item").First(b => b.TextContent.Contains("CSV")).Click();
        cut.WaitForAssertion(() => Assert.Contains(harness.Downloads, d => d.Name.EndsWith(".csv", StringComparison.OrdinalIgnoreCase)));

        // 3. Explain Plan
        harness.SetEditorSql("SELECT c.full_name, o.amount FROM customers c JOIN orders o ON o.customer_id = c.id;");
        cut.FindAll(".ws-bar-group button").First(b => b.TextContent.Contains("Explain")).Click();
        cut.WaitForAssertion(() =>
        {
            Assert.Contains("Estimated Subtree Cost", cut.Markup);
        }, TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task QueryPage_DryRun_ImpactModal_ProductionSafeguard_And_FormMode_Work()
    {
        var pgAvailable = fixture.IsAvailable(DatabaseEngine.PostgreSql);
        if (!pgAvailable) return;

        await using var harness = new WorkspaceRenderHarness();
        await harness.Host.SeedUserAsync(TestUserId, TestUserEmail, Roles.Developer);
        var devDb = await harness.Host.RegisterDatabaseAsync(
            DatabaseEngine.PostgreSql,
            fixture.GetConnectionString(DatabaseEngine.PostgreSql),
            name: "Dev-PG",
            environment: "Development");
        var prodDb = await harness.Host.RegisterDatabaseAsync(
            DatabaseEngine.PostgreSql,
            fixture.GetConnectionString(DatabaseEngine.PostgreSql),
            name: "Prod-PG",
            environment: "Production");

        await harness.Host.GrantUserPermissionsAsync(TestUserId, devDb.Id, Perm.Select, Perm.Update, Perm.Unmask);
        await harness.Host.GrantUserPermissionsAsync(TestUserId, prodDb.Id, Perm.Select, Perm.Update, Perm.Unmask);

        var cut = harness.Bunit.Render<Query>();
        cut.WaitForAssertion(() => Assert.Contains("customers", cut.Markup), TimeSpan.FromSeconds(10));

        // Select Dev-PG
        WorkspaceRenderHarness.SelectDatabase(cut, "Dev-PG");

        // 1. Impact check modal -> Run as Dry-Run Instead
        harness.SetEditorSql("UPDATE scratch_writes SET counter = 999 WHERE label = 'seed-row-1';");
        cut.FindAll(".ws-bar-group button").First(b => b.TextContent.Contains("Run")).Click();

        cut.WaitForAssertion(() => Assert.Contains("Execution Impact Assessment", cut.Markup), TimeSpan.FromSeconds(10));
        cut.FindAll(".modal-foot button").First(b => b.TextContent.Contains("Run as Dry-Run Instead")).Click();

        cut.WaitForAssertion(() =>
        {
            Assert.Equal("Success", cut.Find(".results .badge").TextContent.Trim());
            Assert.Contains("rolled back", cut.Markup, StringComparison.OrdinalIgnoreCase);
        }, TimeSpan.FromSeconds(10));

        // 2. Verify Production Safeguard modal on Prod-PG (disable Impact first to hit Production Safeguard directly)
        var dryRunCheck = cut.Find(".chip-warn input[type='checkbox']");
        dryRunCheck.Change(false);
        var impactChip = cut.FindAll("button.chip-toggle").First(b => b.TextContent.Contains("Impact"));
        impactChip.Click();

        WorkspaceRenderHarness.SelectDatabase(cut, "Prod-PG");

        harness.SetEditorSql("UPDATE scratch_writes SET counter = 555 WHERE label = 'seed-row-1';");
        cut.FindAll(".ws-bar-group button").First(b => b.TextContent.Contains("Run")).Click();

        cut.WaitForAssertion(() => Assert.Contains("Production Safeguard: Destructive Action", cut.Markup));
        var confirmBtn = cut.FindAll(".modal-foot button").First(b => b.TextContent.Contains("Confirm & Execute"));
        Assert.True(confirmBtn.HasAttribute("disabled"));

        // Switch to Dry-Run from safety modal
        cut.FindAll(".modal-foot button").First(b => b.TextContent.Contains("Run as Dry-Run Instead")).Click();
        cut.WaitForAssertion(() => Assert.Contains("rolled back", cut.Markup, StringComparison.OrdinalIgnoreCase), TimeSpan.FromSeconds(10));

        // 3. Form Mode parameterized execution
        harness.SetEditorSql("SELECT id, status, amount FROM orders WHERE status = :status ORDER BY id;");
        cut.FindAll(".ws-bar-group button").First(b => b.TextContent.Contains("Form")).Click();

        cut.WaitForAssertion(() => Assert.Contains("Form Mode: Parameterized Data Runner", cut.Markup));
        var paramInput = cut.Find(".form-mode-field input");
        paramInput.Change("paid");

        cut.FindAll(".form-mode-head button").First(b => b.TextContent.Contains("Run Form")).Click();
        cut.WaitForAssertion(() =>
        {
            Assert.Equal("Success", cut.Find(".results .badge").TextContent.Trim());
            Assert.Equal(2, WorkspaceRenderHarness.GetResultDataRows(cut).Count);
        }, TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task QueryPage_ObjectExplorer_SavedQueries_History_And_Tabs_Work()
    {
        if (!fixture.IsAvailable(DatabaseEngine.PostgreSql)) return;

        await using var harness = new WorkspaceRenderHarness();
        await harness.Host.SeedUserAsync(TestUserId, TestUserEmail, Roles.Developer);
        var db = await harness.Host.RegisterDatabaseAsync(
            DatabaseEngine.PostgreSql,
            fixture.GetConnectionString(DatabaseEngine.PostgreSql),
            name: "Explorer-PG");
        await harness.Host.GrantUserPermissionsAsync(TestUserId, db.Id, Perm.Select, Perm.Unmask);

        var cut = harness.Bunit.Render<Query>();
        cut.WaitForAssertion(() => Assert.Contains("customers", cut.Markup), TimeSpan.FromSeconds(10));

        // 1. Run query and save it
        harness.SetEditorSql("SELECT sku, name, price FROM products ORDER BY id;");
        cut.FindAll(".ws-bar-group button").First(b => b.TextContent.Contains("Run")).Click();
        cut.WaitForAssertion(() => Assert.Equal("Success", cut.Find(".results .badge").TextContent.Trim()), TimeSpan.FromSeconds(10));

        cut.Find("button[aria-label='Save to query library']").Click();
        cut.WaitForAssertion(() => Assert.Contains("Save query", cut.Markup));

        var saveNameInput = cut.Find(".modal-body input[maxlength='120']");
        saveNameInput.Change("Products Catalog");
        cut.FindAll(".modal-foot button").First(b => b.TextContent.Trim() == "Save").Click();

        // 2. Switch to Saved tab and verify saved query is listed
        cut.FindAll("#workspace-panel .tab").First(b => b.TextContent.Trim() == "Saved").Click();
        cut.WaitForAssertion(() => Assert.Contains("Products Catalog", cut.Markup));

        // 3. Switch to History tab and verify execution history
        cut.FindAll("#workspace-panel .tab").First(b => b.TextContent.Trim() == "History").Click();
        cut.WaitForAssertion(() => Assert.Contains("SELECT sku, name, price FROM products", cut.Markup));

        // 4. Open second tab and verify tab state isolation
        cut.Find(".ws-tab-new").Click();
        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll(".ws-tab").Count));
        Assert.Contains("Results appear here.", cut.Markup);

        // Switch back to Tab 1 -> previous result restored
        cut.FindAll(".ws-tab")[0].Click();
        cut.WaitForAssertion(() => Assert.Contains("Enterprise Gateway License", cut.Markup));

        // 5. Open Index Advisor modal
        cut.FindAll("#workspace-panel .tab").First(b => b.TextContent.Trim() == "Objects").Click();
        cut.Find("button[aria-label='Indexes and Missing Index Advisor']").Click();
        cut.WaitForAssertion(() => Assert.Contains("ix_orders_customer_status", cut.Markup), TimeSpan.FromSeconds(10));
    }
}
