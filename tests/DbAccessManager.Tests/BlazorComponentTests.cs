using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Bunit;
using DbAccessManager.Components.Account.Pages;
using DbAccessManager.Components.Account.Shared;
using DbAccessManager.Components.Layout;
using DbAccessManager.Components.Pages;
using DbAccessManager.Components.Pages.Admin;
using DbAccessManager.Components.Pages.QueryWorkspace;
using DbAccessManager.Components.Shared;
using DbAccessManager.Data;
using DbAccessManager.Security;
using DbAccessManager.Services;
using DbAccessManager.Services.Ai;
using DbAccessManager.Services.Providers;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DbAccessManager.Tests;

public class BlazorComponentTests : BunitContext
{
    [Fact]
    public void Icon_RendersSvgWithGivenNameAndAttributes()
    {
        var cut = Render<Icon>(parameters => parameters
            .Add(p => p.Name, "db")
            .Add(p => p.Class, "test-icon-class")
            .Add(p => p.Style, "color:red;")
        );

        var svg = cut.Find("svg");
        Assert.NotNull(svg);
        Assert.Contains("test-icon-class", svg.GetAttribute("class"));
        Assert.Contains("color:red;", svg.GetAttribute("style"));
        Assert.Contains("<ellipse", cut.Markup);
    }

    [Fact]
    public void Icon_UnknownName_RendersEmptySvg()
    {
        var cut = Render<Icon>(parameters => parameters
            .Add(p => p.Name, "non_existent_icon_name")
        );

        var svg = cut.Find("svg");
        Assert.NotNull(svg);
        Assert.Empty(svg.Children);
    }

    [Theory]
    [InlineData("panel-bottom")]
    [InlineData("panel-right")]
    [InlineData("layers")]
    [InlineData("zap")]
    [InlineData("hard-drive")]
    [InlineData("rotate-ccw")]
    [InlineData("arrow-up-circle")]
    [InlineData("tag")]
    public void Icon_WorkspacePanelIcons_RenderSvgGeometry(string iconName)
    {
        var cut = Render<Icon>(parameters => parameters
            .Add(p => p.Name, iconName)
        );

        var svg = cut.Find("svg");
        Assert.NotNull(svg);
        Assert.NotEmpty(svg.Children);
    }

    [Fact]
    public void ConfirmDialog_WhenClosed_RendersNothing()
    {
        var cut = Render<ConfirmDialog>(parameters => parameters
            .Add(p => p.IsOpen, false)
            .Add(p => p.Title, "Delete Item")
            .Add(p => p.Message, "Are you sure?")
        );

        Assert.Empty(cut.Markup.Trim());
    }

    [Fact]
    public void ConfirmDialog_WhenOpen_RendersDetailsAndButtons()
    {
        var confirmed = false;
        var cancelled = false;

        var cut = Render<ConfirmDialog>(parameters => parameters
            .Add(p => p.IsOpen, true)
            .Add(p => p.Title, "Drop Database")
            .Add(p => p.Message, "This action cannot be undone.")
            .Add(p => p.Details, "All tables will be deleted permanently.")
            .Add(p => p.ConfirmText, "Yes, drop")
            .Add(p => p.CancelText, "No, keep")
            .Add(p => p.IsDanger, true)
            .Add(p => p.OnConfirm, () => { confirmed = true; })
            .Add(p => p.OnCancel, () => { cancelled = true; })
        );

        Assert.Contains("Drop Database", cut.Markup);
        Assert.Contains("This action cannot be undone.", cut.Markup);
        Assert.Contains("All tables will be deleted permanently.", cut.Markup);

        var buttons = cut.FindAll("button");
        Assert.Equal(2, buttons.Count);

        var cancelButton = buttons[0];
        Assert.Equal("No, keep", cancelButton.TextContent.Trim());
        cancelButton.Click();
        Assert.True(cancelled);

        var confirmButton = buttons[1];
        Assert.Equal("Yes, drop", confirmButton.TextContent.Trim());
        Assert.Contains("btn-danger", confirmButton.ClassName);
        confirmButton.Click();
        Assert.True(confirmed);
    }

    [Fact]
    public void ConfirmDialog_NotDanger_UsesPrimaryButton()
    {
        var cut = Render<ConfirmDialog>(parameters => parameters
            .Add(p => p.IsOpen, true)
            .Add(p => p.Title, "Save Changes")
            .Add(p => p.Message, "Do you want to apply settings?")
            .Add(p => p.IsDanger, false)
        );

        var confirmButton = cut.FindAll("button")[1];
        Assert.Contains("btn-primary", confirmButton.ClassName);
        Assert.DoesNotContain("btn-danger", confirmButton.ClassName);
    }

    [Fact]
    public void ToastHost_InitiallyEmpty_RendersNoToasts()
    {
        Services.AddSingleton<ToastService>();
        var cut = Render<ToastHost>();

        Assert.Empty(cut.FindAll(".toast"));
    }

    [Fact]
    public void ToastHost_DisplaysNotification_AndDismissesOnClick()
    {
        var toastService = new ToastService();
        Services.AddSingleton(toastService);

        var cut = Render<ToastHost>();

        toastService.Show("Data saved successfully", title: "Success");
        cut.WaitForAssertion(() =>
        {
            var toasts = cut.FindAll(".toast");
            Assert.Single(toasts);
            Assert.Contains("Data saved successfully", cut.Markup);
            Assert.Contains("Success", cut.Markup);
        });

        // Add error toast
        toastService.Show("Syntax error at line 4", isError: true, title: "Query Failed");
        cut.WaitForAssertion(() =>
        {
            var toasts = cut.FindAll(".toast");
            Assert.Equal(2, toasts.Count);
            Assert.Contains("toast-bad", cut.Markup);
        });

        // Dismiss first toast
        var dismissButtons = cut.FindAll(".toast-close");
        dismissButtons[0].Click();

        cut.WaitForAssertion(() =>
        {
            var toasts = cut.FindAll(".toast");
            Assert.Single(toasts);
            Assert.DoesNotContain("Data saved successfully", cut.Markup);
            Assert.Contains("Syntax error at line 4", cut.Markup);
        });
    }

    [Fact]
    public void ShowRecoveryCodes_RendersCodesAndWarning()
    {
        var codes = new[] { "ABCD-1234", "EFGH-5678", "IJKL-9012" };
        var httpContext = new DefaultHttpContext();

        var cut = Render<ShowRecoveryCodes>(parameters => parameters
            .AddCascadingValue(httpContext)
            .Add(p => p.RecoveryCodes, codes)
            .Add(p => p.StatusMessage, "Codes generated")
        );

        Assert.Contains("Put these codes in a safe place", cut.Markup);
        var renderedCodes = cut.FindAll("code.recovery-code");
        Assert.Equal(3, renderedCodes.Count);
        Assert.Equal("ABCD-1234", renderedCodes[0].TextContent);
        Assert.Equal("EFGH-5678", renderedCodes[1].TextContent);
        Assert.Equal("IJKL-9012", renderedCodes[2].TextContent);
    }

    [Fact]
    public void AccessDenied_RendersDeniedMessage()
    {
        var cut = Render<AccessDenied>();

        Assert.Contains("Access denied", cut.Markup);
        Assert.Contains("You do not have access to this resource.", cut.Markup);
    }

    [Fact]
    public void Lockout_RendersLockedOutMessage()
    {
        var cut = Render<Lockout>();

        Assert.Contains("Locked out", cut.Markup);
        Assert.Contains("This account has been locked out, please try again later.", cut.Markup);
    }

    [Fact]
    public void NotFound_RendersNotFoundMessage()
    {
        var cut = Render<NotFound>();

        Assert.Contains("Not Found", cut.Markup);
        Assert.Contains("Sorry, the content you are looking for does not exist.", cut.Markup);
    }

    private sealed class TestAuthStateProvider : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync()
        {
            var identity = new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, "admin-1"),
                new Claim(ClaimTypes.Name, "admin@example.com"),
                new Claim(ClaimTypes.Role, Roles.Admin)
            ], "Test");
            return Task.FromResult(new AuthenticationState(new ClaimsPrincipal(identity)));
        }
    }

    private sealed class TestDbContextFactory(DbContextOptions<ApplicationDbContext> options) : IDbContextFactory<ApplicationDbContext>
    {
        public ApplicationDbContext CreateDbContext() => new(options);
        public Task<ApplicationDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new ApplicationDbContext(options));
    }

    [Fact]
    public async Task Settings_EmailTab_AllowsSelectingEnableSslOptionAndSaves()
    {
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(conn).Options;
        await using (var initDb = new ApplicationDbContext(options))
        {
            await initDb.Database.EnsureCreatedAsync();
        }

        var factory = new TestDbContextFactory(options);
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Encryption:Key"] = Convert.ToBase64String(new byte[32])
            })
            .Build();
        var memCache = new MemoryCache(new MemoryCacheOptions());
        var tenantCtx = new TenantContext();
        var tenantAccessor = new TenantContextAccessor { Current = tenantCtx };
        var crypto = new CryptoService(config);
        var settingsSvc = new SettingsService(factory, memCache, tenantAccessor);
        var auditSvc = new AuditService(factory, NullLogger<AuditService>.Instance);
        var providers = new DatabaseProviderFactory();
        var metadataSvc = new MetadataService(factory, crypto, memCache, settingsSvc, providers);
        var httpServices = new ServiceCollection();
        httpServices.AddHttpClient();
        var httpFactory = httpServices.BuildServiceProvider().GetRequiredService<IHttpClientFactory>();
        var webhookSvc = new WebhookService(factory, httpFactory, NullLogger<WebhookService>.Instance);
        var notificationSvc = new NotificationService(factory, config, settingsSvc, crypto, webhookSvc, NullLogger<NotificationService>.Instance);
        var aiSvc = new AiAssistantService(httpFactory, settingsSvc, crypto, metadataSvc, new SqlGate(), auditSvc, NullLogger<AiAssistantService>.Instance);
        var oidcSvc = new OidcService(httpFactory, settingsSvc, crypto);
        var piiSvc = new PiiDiscoveryService(metadataSvc, factory);

        Services.AddSingleton<IConfiguration>(config);
        Services.AddSingleton<IDbContextFactory<ApplicationDbContext>>(factory);
        Services.AddSingleton<AuthenticationStateProvider, TestAuthStateProvider>();
        Services.AddSingleton(new ClientInfo());
        Services.AddSingleton<ToastService>();
        Services.AddSingleton<ITenantContext>(tenantCtx);
        Services.AddSingleton<ITenantContextAccessor>(tenantAccessor);
        Services.AddSingleton(crypto);
        Services.AddSingleton(settingsSvc);
        Services.AddSingleton(auditSvc);
        Services.AddSingleton(metadataSvc);
        Services.AddSingleton(webhookSvc);
        Services.AddSingleton(notificationSvc);
        Services.AddSingleton(aiSvc);
        Services.AddSingleton(oidcSvc);
        Services.AddSingleton(piiSvc);

        var cut = Render<Settings>();
        cut.WaitForAssertion(() => Assert.Contains("Email & SMTP", cut.Markup));

        cut.FindAll("button.tab").First(b => b.TextContent.Contains("Email & SMTP")).Click();

        var sslSelect = cut.FindAll("select")
            .First(s => s.InnerHtml.Contains("Yes (SSL/TLS / STARTTLS)"));
        Assert.Equal("true", sslSelect.GetAttribute("value"));

        sslSelect.Change("false");
        Assert.Equal("false", cut.FindAll("select")
            .First(s => s.InnerHtml.Contains("Yes (SSL/TLS / STARTTLS)"))
            .GetAttribute("value"));

        cut.Find("input[placeholder='e.g. smtp.office365.com, smtp.gmail.com']").Change("smtp.example.com");
        cut.Find("input[placeholder='e.g. Query Gate Notifications']").Change("Query Gate Alerts");
        cut.FindAll("button").First(b => b.TextContent.Contains("Save SMTP configuration")).Click();

        await cut.InvokeAsync(async () =>
        {
            var saved = await settingsSvc.GetSmtpConfigAsync(crypto, config);
            Assert.True(saved.IsConfigured);
            Assert.False(saved.EnableSsl);
            Assert.Equal("smtp.example.com", saved.Host);
            Assert.Equal("Query Gate Alerts", saved.FromName);
        });
    }

    [Fact]
    public async Task ResultsGridPanel_ShortCellCopiesDirectly_JsonAndLongCellOpensInspector()
    {
        var result = new ExecutionResult
        {
            Outcome = "Success"
        };
        var rs = new ResultSetDto();
        rs.Columns.AddRange(["City", "State", "Payload"]);
        rs.Rows.Add(["Austin", "TX", "{\"customer\":\"Acme\",\"active\":true}"]);
        result.ResultSets.Add(rs);

        object? copiedValue = null;
        object? inspectedValue = null;

        var cut = Render<ResultsGridPanel>(parameters => parameters
            .Add(p => p.Last, result)
            .Add(p => p.ActiveResult, 0)
            .Add(p => p.OnCopyCell, v => { copiedValue = v; })
            .Add(p => p.OnOpenCellInspector, v => { inspectedValue = v; })
        );

        // 1. Clicking quick copy button on "Austin" copies directly without opening overlay
        await cut.InvokeAsync(() => cut.FindAll("td.cell-val")[0].QuerySelector("button[aria-label='Copy cell value']")!.Click());
        Assert.Equal("Austin", copiedValue);
        Assert.Null(inspectedValue);

        // 2. Double-clicking short value "TX" copies directly without opening overlay
        copiedValue = null;
        await cut.InvokeAsync(() => cut.FindAll("td.cell-val")[1].DoubleClick());
        Assert.Equal("TX", copiedValue);
        Assert.Null(inspectedValue);

        // 3. Double-clicking JSON payload opens the Cell Inspector overlay
        copiedValue = null;
        await cut.InvokeAsync(() => cut.FindAll("td.cell-val")[2].DoubleClick());
        Assert.Null(copiedValue);
        Assert.Equal("{\"customer\":\"Acme\",\"active\":true}", inspectedValue);
    }

    [Fact]
    public void Landing_WorkspacePreview_PlacesToolbarBeforeTabs()
    {
        var markup = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "Components", "Pages", "Landing.razor"));
        var barIdx = markup.IndexOf("<div class=\"preview-ws-bar\">", StringComparison.Ordinal);
        var tabsIdx = markup.IndexOf("<div class=\"preview-ws-tabs\">", StringComparison.Ordinal);
        Assert.True(barIdx > 0 && tabsIdx > 0, "Preview toolbar and tabs should exist in Landing.razor");
        Assert.True(barIdx < tabsIdx, "Toolbar (.preview-ws-bar) must appear before tabs (.preview-ws-tabs)");

        var queryMarkup = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "Components", "Pages", "Query.razor"));
        var qBarIdx = queryMarkup.IndexOf("<div class=\"row-inline ws-bar\">", StringComparison.Ordinal);
        var qTabsIdx = queryMarkup.IndexOf("<div class=\"ws-tabs\">", StringComparison.Ordinal);
        Assert.True(qBarIdx > 0 && qTabsIdx > 0, "Workspace toolbar and tabs should exist in Query.razor");
        Assert.True(qBarIdx < qTabsIdx, "Toolbar (.ws-bar) must appear before tabs (.ws-tabs)");
    }

    [Fact]
    public async Task MainLayout_RemovesSidebarSwitchWorkspace_KeepsTopbarWorkspaceHub_AndMarksActiveSubmenuGroup()
    {
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(conn).Options;
        var acmeId = Guid.NewGuid();
        var betaId = Guid.NewGuid();
        await using (var initDb = new ApplicationDbContext(options))
        {
            await initDb.Database.EnsureCreatedAsync();
            initDb.Users.Add(new ApplicationUser { Id = "super-1", UserName = "super@example.com", Email = "super@example.com", DisplayName = "Super Admin" });
            initDb.Tenants.AddRange(
                new Tenant { Id = acmeId, Name = "Acme Corp", Slug = "acme", IsActive = true },
                new Tenant { Id = betaId, Name = "Beta Labs", Slug = "beta", IsActive = true }
            );
            await initDb.SaveChangesAsync();
        }

        RegisterLayoutServices(options, "super-1", "super@example.com", Roles.SuperAdmin, acmeId, "acme", "Acme Corp");
        var nav = Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
        nav.NavigateTo("http://localhost/admin/users");

        JSInterop.Mode = JSRuntimeMode.Loose;
        var cut = Render<MainLayout>(p => p.Add(x => x.Body, builder => builder.AddContent(0, "Body")));

        cut.WaitForAssertion(() => Assert.Contains("Acme Corp", cut.Find("details.topbar-workspace").TextContent));

        var sidebar = cut.Find("aside#app-navigation");
        Assert.DoesNotContain("Switch workspace", sidebar.TextContent);
        Assert.Empty(sidebar.QuerySelectorAll("a[href='select-tenant'], a[href='/select-tenant']"));

        var topbarWorkspace = cut.Find("details.topbar-workspace");
        Assert.Contains("Switch Workspace", topbarWorkspace.TextContent);
        var hubLink = topbarWorkspace.QuerySelector("a[href='/select-tenant']");
        Assert.NotNull(hubLink);
        Assert.Contains("Workspace Hub", hubLink!.TextContent);

        var accessToggle = sidebar.QuerySelectorAll("button.nav-group-toggle")
            .First(b => b.TextContent.Contains("Access"));
        Assert.Contains("open", accessToggle.ClassList);
        Assert.Contains("has-active", accessToggle.ClassList);

        var activeUsersLink = sidebar.QuerySelector(".nav-sub a[href='admin/users']");
        Assert.NotNull(activeUsersLink);
        Assert.Contains("active", activeUsersLink!.ClassList);

        Assert.Null(sidebar.QuerySelector("a[href='platform/updates']"));
        Assert.NotNull(sidebar.QuerySelector("a[href='platform/settings']"));
        Assert.Contains("v0.1.0", sidebar.TextContent);
        Assert.DoesNotContain("@VersionInfo", sidebar.TextContent);
    }

    [Fact]
    public async Task MainLayout_ShowsScheduledMaintenanceBanner_ToUsers_WhenUpdateScheduled()
    {
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(conn).Options;
        var acmeId = Guid.NewGuid();
        await using (var initDb = new ApplicationDbContext(options))
        {
            await initDb.Database.EnsureCreatedAsync();
            initDb.Users.Add(new ApplicationUser { Id = "dev-1", UserName = "dev@example.com", Email = "dev@example.com", DisplayName = "Developer" });
            initDb.Tenants.Add(new Tenant { Id = acmeId, Name = "Acme Corp", Slug = "acme", IsActive = true });
            initDb.PlatformUpdateJobs.Add(new PlatformUpdateJob
            {
                FromVersion = "0.1.0",
                TargetVersion = "0.2.0",
                Status = UpdateJobStatus.Scheduled,
                TriggerMode = "Scheduled",
                ScheduledForUtc = DateTimeOffset.UtcNow.AddHours(1),
                ScheduledBannerMessage = "Scheduled upgrade to v0.2.0 tonight.",
                RequestedByUserId = "super-1",
                RequestedByEmail = "super@example.com"
            });
            await initDb.SaveChangesAsync();
        }

        RegisterLayoutServices(options, "dev-1", "dev@example.com", Roles.Developer, acmeId, "acme", "Acme Corp");
        JSInterop.Mode = JSRuntimeMode.Loose;
        var cut = Render<MainLayout>(p => p.Add(x => x.Body, builder => builder.AddContent(0, "Workspace Body")));

        cut.WaitForAssertion(() => Assert.Contains("Scheduled Maintenance:", cut.Markup));
        Assert.Contains("Scheduled upgrade to v0.2.0 tonight.", cut.Markup);
        Assert.Contains("Workspace Body", cut.Markup);
        Assert.Null(cut.Find("aside#app-navigation").QuerySelector("a[href='platform/updates']"));
    }

    [Fact]
    public void PlatformSettingsPage_RequiresSuperAdminRole()
    {
        var authAttr = typeof(DbAccessManager.Components.Pages.Admin.Platform.Settings)
            .GetCustomAttributes(typeof(Microsoft.AspNetCore.Authorization.AuthorizeAttribute), inherit: true)
            .Cast<Microsoft.AspNetCore.Authorization.AuthorizeAttribute>()
            .FirstOrDefault();

        Assert.NotNull(authAttr);
        Assert.Equal(Roles.SuperAdmin, authAttr!.Roles);
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }

    private sealed class StubHttpFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    [Fact]
    public async Task PlatformUpdatesPanel_ListsOnlyUpgrades_UsesDropdown_ShowsDisclaimer_AndScrollContainers()
    {
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(conn).Options;
        await using (var initDb = new ApplicationDbContext(options))
        {
            await initDb.Database.EnsureCreatedAsync();
            initDb.PlatformUpdateJobs.Add(new PlatformUpdateJob
            {
                FromVersion = "0.0.9",
                TargetVersion = "0.1.0",
                Status = UpdateJobStatus.Succeeded,
                TriggerMode = "Immediate",
                RequestedByUserId = "super-1",
                RequestedByEmail = "super@example.com",
                StartedAt = DateTimeOffset.UtcNow.AddDays(-1),
                CompletedAt = DateTimeOffset.UtcNow.AddDays(-1).AddMinutes(2)
            });
            await initDb.SaveChangesAsync();
        }

        var releasesJson = JsonSerializer.Serialize(new object[]
        {
            new { tag_name = "v0.2.0", name = "Query Gate v0.2.0", body = "Upgrade release", html_url = "https://github.test/0.2.0", published_at = DateTimeOffset.UtcNow, prerelease = false, draft = false },
            new { tag_name = "v0.1.0", name = "Query Gate v0.1.0", body = "Current release", html_url = "https://github.test/0.1.0", published_at = DateTimeOffset.UtcNow.AddDays(-3), prerelease = false, draft = false },
            new { tag_name = "v0.0.9", name = "Query Gate v0.0.9", body = "Old downgrade", html_url = "https://github.test/0.0.9", published_at = DateTimeOffset.UtcNow.AddDays(-10), prerelease = false, draft = false }
        });

        var stubHandler = new StubHttpHandler(req =>
        {
            if (req.RequestUri!.AbsoluteUri.Contains("releases"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(releasesJson, Encoding.UTF8, "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var cfg = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Encryption:Key"] = Convert.ToBase64String(new byte[32]),
                ["Updates:ReleasesUrl"] = "https://api.github.test/releases"
            })
            .Build();

        RegisterLayoutServices(
            options,
            "super-1",
            "super@example.com",
            Roles.SuperAdmin,
            Guid.Empty,
            "platform",
            "Platform Administration",
            configOverride: cfg,
            httpFactoryOverride: new StubHttpFactory(stubHandler));
        Services.AddSingleton(new ClientInfo());

        var cut = Render<DbAccessManager.Components.Pages.Admin.Platform.PlatformUpdatesPanel>();
        cut.WaitForAssertion(() => Assert.Contains("Available Releases", cut.Markup));

        Assert.DoesNotContain("@VersionInfo", cut.Markup);
        var releasesCard = cut.Find(".updates-releases-card");
        Assert.Contains("Query Gate v0.2.0", releasesCard.TextContent);
        Assert.DoesNotContain("Query Gate v0.1.0", releasesCard.TextContent);
        Assert.DoesNotContain("Query Gate v0.0.9", releasesCard.TextContent);

        var select = cut.Find("select#target-upgrade-version");
        var optionValues = select.QuerySelectorAll("option").Select(o => o.GetAttribute("value")).ToList();
        Assert.Equal(["0.2.0"], optionValues);

        Assert.Contains("Downgrades are not allowed", cut.Markup);
        Assert.NotNull(cut.Find(".updates-history-wrap"));
    }

    [Fact]
    public void LandingPage_ShowsInstallScript_AutomatedUpdates_AndRemovesHeroDocsButton()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var layoutRazor = File.ReadAllText(Path.Combine(repoRoot, "Components", "Layout", "PublicLayout.razor"));
        var landingRazor = File.ReadAllText(Path.Combine(repoRoot, "Components", "Pages", "Landing.razor"));
        var docsRazor = File.ReadAllText(Path.Combine(repoRoot, "Components", "Pages", "Documentation.razor"));
        var landingJs = File.ReadAllText(Path.Combine(repoRoot, "wwwroot", "js", "landing.js"));
        var publicCss = File.ReadAllText(Path.Combine(repoRoot, "wwwroot", "css", "public.css"));

        Assert.Contains("scripts/install.sh | sudo bash", landingRazor);
        Assert.Contains("Automated in-app updates", landingRazor);
        Assert.DoesNotContain("<a class=\"btn landing-button\" href=\"/documentation\">", landingRazor);
        Assert.Contains(".landing-install-bar", publicCss);

        // Topbar keeps only Documentation, GitHub, theme toggle, and Dashboard/Sign in
        Assert.DoesNotContain("/#interactive-workspace", layoutRazor);
        Assert.DoesNotContain("/#security-posture", layoutRazor);

        // Author trust chip removed, copy buttons are icon-only and anchored inside command bars
        Assert.DoesNotContain("Built by Arjun Reddy", landingRazor);
        Assert.DoesNotContain("<span>Copy</span>", landingRazor);
        Assert.DoesNotContain("<span>Copy</span>", docsRazor);
        Assert.Contains(".landing-install-bar .btn-code-copy.landing-install-copy", publicCss);
        Assert.Contains("docs-hero-pills", docsRazor);
        Assert.Contains(".docs-callout", publicCss);
        Assert.Contains("docs-resource-grid", docsRazor);

        // Duplicate hero simulator removed in favor of the elevated workspace preview
        Assert.DoesNotContain("LIVE QUERY GATE SIMULATOR", landingRazor);
        Assert.DoesNotContain("sim-window", landingRazor);
        Assert.DoesNotContain("data-sim-", landingJs);
        Assert.Contains("data-ws-tab=\"blocked\"", landingRazor);
        Assert.Contains("blocked_ddl.sql", landingRazor);
        Assert.Contains("data-ws-outcome-bad", landingJs);
    }

    [Fact]
    public void DocumentationPage_MobileToc_SticksBelowPublicHeader()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var publicCss = File.ReadAllText(Path.Combine(repoRoot, "wwwroot", "css", "public.css"));
        var appJs = File.ReadAllText(Path.Combine(repoRoot, "wwwroot", "js", "app.js"));

        Assert.Contains("--docs-header-h: 59px;", publicCss);
        Assert.Contains("--docs-header-h: 61px;", publicCss);
        Assert.Contains("top: var(--docs-header-h, 59px);", publicCss);
        Assert.Contains("scroll-margin-top: calc(var(--docs-header-h, 59px) + var(--docs-mobile-nav-h, 72px) + 16px);", publicCss);
        Assert.Contains("syncStickyOffsets", appJs);
    }

    [Theory]
    [InlineData("super-1", Roles.SuperAdmin, 2, true)]
    [InlineData("dev-multi", Roles.Developer, 2, true)]
    [InlineData("dev-single", Roles.Developer, 1, false)]
    public async Task CommandPalette_ShowsWorkspaceHub_OnlyWhenUserCanSwitchWorkspaces(
        string userId, string role, int activeMembershipCount, bool expectWorkspaceHub)
    {
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(conn).Options;
        var t1 = Guid.NewGuid();
        var t2 = Guid.NewGuid();
        await using (var initDb = new ApplicationDbContext(options))
        {
            await initDb.Database.EnsureCreatedAsync();
            initDb.Users.Add(new ApplicationUser { Id = userId, UserName = $"{userId}@example.com", Email = $"{userId}@example.com" });
            initDb.Tenants.AddRange(
                new Tenant { Id = t1, Name = "Workspace One", Slug = "ws-1", IsActive = true },
                new Tenant { Id = t2, Name = "Workspace Two", Slug = "ws-2", IsActive = true }
            );
            initDb.UserTenantMemberships.Add(new UserTenantMembership { UserId = userId, TenantId = t1, Role = role });
            if (activeMembershipCount > 1)
            {
                initDb.UserTenantMemberships.Add(new UserTenantMembership { UserId = userId, TenantId = t2, Role = role });
            }
            await initDb.SaveChangesAsync();
        }

        RegisterLayoutServices(options, userId, $"{userId}@example.com", role, t1, "ws-1", "Workspace One");
        JSInterop.Mode = JSRuntimeMode.Loose;
        var cut = Render<CommandPalette>();

        await cut.InvokeAsync(() => cut.Instance.OpenPalette());

        var items = cut.FindAll(".cmd-palette-item");
        var hasHub = items.Any(i => i.TextContent.Contains("Workspace Hub"));
        Assert.Equal(expectWorkspaceHub, hasHub);
    }

    [Fact]
    public async Task AuditLogsAndMatrixPages_RenderExportDropdownStructureAndDisabledState()
    {
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(conn).Options;
        await using (var initDb = new ApplicationDbContext(options))
        {
            await initDb.Database.EnsureCreatedAsync();
        }

        RegisterLayoutServices(options, "admin-1", "admin@example.com", Roles.Admin, Guid.Empty, "", "Default");
        Services.AddSingleton(new ClientInfo());

        // Empty state: Export button is disabled and wrapped inside .export-dropdown with .export-dropdown-menu
        var auditCut = Render<Audit>();
        auditCut.WaitForAssertion(() => Assert.DoesNotContain("Loading audit logs", auditCut.Markup));
        var auditTrigger = auditCut.Find(".export-dropdown > button");
        Assert.True(auditTrigger.HasAttribute("disabled"));
        Assert.Equal(3, auditCut.FindAll(".export-dropdown > .export-dropdown-menu > .export-dropdown-item").Count);

        var logsCut = Render<Logs>();
        logsCut.WaitForAssertion(() => Assert.DoesNotContain("Loading application logs", logsCut.Markup));
        var logsTrigger = logsCut.Find(".export-dropdown > button");
        Assert.True(logsTrigger.HasAttribute("disabled"));
        Assert.Equal(3, logsCut.FindAll(".export-dropdown > .export-dropdown-menu > .export-dropdown-item").Count);

        var matrixCut = Render<Matrix>();
        matrixCut.WaitForAssertion(() => Assert.NotNull(matrixCut.Find(".export-dropdown")));
        var matrixTrigger = matrixCut.Find(".export-dropdown > button");
        Assert.True(matrixTrigger.HasAttribute("disabled"));
        Assert.Equal(3, matrixCut.FindAll(".export-dropdown > .export-dropdown-menu > .export-dropdown-item").Count);

        // Seed rows and verify Audit & Logs enable their Export trigger
        await using (var seedDb = new ApplicationDbContext(options))
        {
            seedDb.AuditLogs.Add(new AuditLog
            {
                UserId = "admin-1",
                UserName = "admin@example.com",
                Category = "Query",
                Action = "Execute",
                Outcome = "Success",
                Timestamp = DateTime.UtcNow
            });
            seedDb.AppLogs.Add(new AppLog
            {
                Level = "Error",
                Message = "Sample error",
                UserName = "admin@example.com",
                Timestamp = DateTime.UtcNow
            });
            await seedDb.SaveChangesAsync();
        }

        var populatedAudit = Render<Audit>();
        populatedAudit.WaitForAssertion(() => Assert.False(populatedAudit.Find(".export-dropdown > button").HasAttribute("disabled")));

        var populatedLogs = Render<Logs>();
        populatedLogs.WaitForAssertion(() => Assert.False(populatedLogs.Find(".export-dropdown > button").HasAttribute("disabled")));
    }

    [Fact]
    public void WorkspaceSplit_DefaultsEditorLargerThanResults_AndGuardsEarlySplitClamping()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var workspaceCss = File.ReadAllText(Path.Combine(repoRoot, "wwwroot", "css", "workspace.css"));
        Assert.Contains(".ws-editor-pane {\n  flex: 1.85 1 0%;\n  min-height: 120px;", workspaceCss);
        Assert.Contains(".results {\n  flex: 1 1 0%;", workspaceCss);

        var themeJs = File.ReadAllText(Path.Combine(repoRoot, "wwwroot", "js", "theme.js"));
        Assert.Contains("isSplitContainerReady", themeJs);
        Assert.Contains("ensureSplitResizeObserver", themeJs);
        Assert.Contains("if (!isSplitContainerReady(body, isHoriz))", themeJs);
    }

    [Fact]
    public void PublicLayout_WithDocumentation_AlwaysRendersPublicCssLink()
    {
        this.AddAuthorization();
        JSInterop.Mode = JSRuntimeMode.Loose;

        var cut = Render<PublicLayout>(p => p.Add(
            x => x.Body,
            builder =>
            {
                builder.OpenComponent<Documentation>(0);
                builder.CloseComponent();
            }));

        Assert.Contains("css/public.css", cut.Markup);
        Assert.Contains("docs-page", cut.Markup);
        Assert.DoesNotContain("<HeadContent>", cut.Markup);
    }

    [Fact]
    public void QueryToolbar_And_LandingPreview_ShareConsistentIconsAndResponsiveStyles()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var queryRazor = File.ReadAllText(Path.Combine(repoRoot, "Components", "Pages", "Query.razor"));
        var landingRazor = File.ReadAllText(Path.Combine(repoRoot, "Components", "Pages", "Landing.razor"));
        var workspaceCss = File.ReadAllText(Path.Combine(repoRoot, "wwwroot", "css", "workspace.css"));
        var publicCss = File.ReadAllText(Path.Combine(repoRoot, "wwwroot", "css", "public.css"));

        var qStart = queryRazor.IndexOf("<div class=\"row-inline ws-bar\">", StringComparison.Ordinal);
        var qEnd = queryRazor.IndexOf("<div class=\"ws-tabs\">", qStart, StringComparison.Ordinal);
        var queryToolbar = queryRazor[qStart..qEnd];

        var lStart = landingRazor.IndexOf("<div class=\"preview-ws-bar\">", StringComparison.Ordinal);
        var lEnd = landingRazor.IndexOf("<div class=\"preview-ws-tabs\">", lStart, StringComparison.Ordinal);
        var landingToolbar = landingRazor[lStart..lEnd];

        Assert.Contains("Name=\"chevron-down\" Class=\"ws-caret-icon\"", queryToolbar);
        Assert.Contains("Name=\"rotate-ccw\"", queryToolbar);
        Assert.DoesNotContain("▾", queryToolbar);

        Assert.Contains("Name=\"chevron-down\" Class=\"ws-caret-icon\"", landingToolbar);
        Assert.DoesNotContain("btn-hover-expand", landingToolbar);
        Assert.DoesNotContain("Dry run", landingToolbar);
        Assert.DoesNotContain("Impact", landingToolbar);
        Assert.DoesNotContain("ws-bar-seg", landingToolbar);
        Assert.DoesNotContain("▾", landingToolbar);

        Assert.Contains("container-name: ws-bar;", workspaceCss);
        Assert.Contains("--ws-ctrl-h: 34px;", workspaceCss);
        Assert.Contains("container-name: preview-ws-bar;", publicCss);
        Assert.Contains("flex-wrap: nowrap;", publicCss);
        Assert.Contains("--ws-ctrl-h: 34px;", publicCss);
    }

    private void RegisterLayoutServices(
        DbContextOptions<ApplicationDbContext> options,
        string userId,
        string email,
        string role,
        Guid tenantId,
        string tenantSlug,
        string tenantName,
        IConfiguration? configOverride = null,
        IHttpClientFactory? httpFactoryOverride = null)
    {
        var factory = new TestDbContextFactory(options);
        var config = configOverride ?? new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Encryption:Key"] = Convert.ToBase64String(new byte[32])
            })
            .Build();
        var memCache = new MemoryCache(new MemoryCacheOptions());
        var tenantCtx = new TenantContext();
        tenantCtx.SetTenant(tenantId, tenantSlug, tenantName);
        var tenantAccessor = new TenantContextAccessor { Current = tenantCtx };
        var crypto = new CryptoService(config);
        var settingsSvc = new SettingsService(factory, memCache, tenantAccessor);
        var auditSvc = new AuditService(factory, NullLogger<AuditService>.Instance);
        IHttpClientFactory httpFactory;
        if (httpFactoryOverride is not null)
        {
            httpFactory = httpFactoryOverride;
        }
        else
        {
            var httpServices = new ServiceCollection();
            httpServices.AddHttpClient();
            httpFactory = httpServices.BuildServiceProvider().GetRequiredService<IHttpClientFactory>();
        }
        var webhookSvc = new WebhookService(factory, httpFactory, NullLogger<WebhookService>.Instance);
        var notificationSvc = new NotificationService(factory, config, settingsSvc, crypto, webhookSvc, NullLogger<NotificationService>.Instance);
        var permSvc = new PermissionService(factory, memCache);
        var scopeFactory = new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        var accessConfig = new AccessConfigurationService(factory, scopeFactory, auditSvc, NullLogger<AccessConfigurationService>.Instance, null, permSvc, memCache, notificationSvc);

        var stateEvents = new PlatformStateEvents();
        var versionInfo = new AppVersionInfo("0.1.0");
        var updateSvc = new PlatformUpdateService(factory, settingsSvc, auditSvc, versionInfo, stateEvents, config, httpFactory, memCache, notificationSvc, NullLogger<PlatformUpdateService>.Instance);

        Services.AddSingleton<IConfiguration>(config);
        Services.AddSingleton<IMemoryCache>(memCache);
        Services.AddSingleton<IDbContextFactory<ApplicationDbContext>>(factory);
        Services.AddSingleton<AuthenticationStateProvider>(new CustomAuthStateProvider(userId, email, role));
        Services.AddSingleton<ITenantContext>(tenantCtx);
        Services.AddSingleton<ITenantContextAccessor>(tenantAccessor);
        Services.AddSingleton(crypto);
        Services.AddSingleton(settingsSvc);
        Services.AddSingleton(auditSvc);
        Services.AddSingleton(webhookSvc);
        Services.AddSingleton(notificationSvc);
        Services.AddSingleton(permSvc);
        Services.AddSingleton(accessConfig);
        Services.AddSingleton<ToastService>();
        Services.AddSingleton(new UserProfileEvents());
        Services.AddSingleton(versionInfo);
        Services.AddSingleton(stateEvents);
        Services.AddSingleton(updateSvc);
    }

    private sealed class CustomAuthStateProvider(string userId, string email, string role) : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync()
        {
            var identity = new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, userId),
                new Claim(ClaimTypes.Name, email),
                new Claim(ClaimTypes.Role, role)
            ], "Test");
            return Task.FromResult(new AuthenticationState(new ClaimsPrincipal(identity)));
        }
    }
}
