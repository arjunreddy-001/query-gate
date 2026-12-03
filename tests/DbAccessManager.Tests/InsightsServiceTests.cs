using System.Security.Claims;
using Bunit;
using DbAccessManager.Components.Pages;
using DbAccessManager.Components.Shared;
using DbAccessManager.Components.Shared.Charts;
using DbAccessManager.Data;
using DbAccessManager.Security;
using DbAccessManager.Services;
using DbAccessManager.Services.Providers;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DbAccessManager.Tests;

public class InsightsServiceTests : BunitContext
{
    private sealed class TenantTestFactory(DbContextOptions<ApplicationDbContext> options, ITenantContext tenantContext)
        : IDbContextFactory<ApplicationDbContext>
    {
        public ApplicationDbContext CreateDbContext() => new(options, tenantContext);
        public Task<ApplicationDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new ApplicationDbContext(options, tenantContext));
    }

    private sealed class TestAuthStateProvider(string userId, string email, params string[] roles) : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync()
        {
            var claims = new List<Claim>
            {
                new(ClaimTypes.NameIdentifier, userId),
                new(ClaimTypes.Name, email)
            };
            foreach (var r in roles)
            {
                claims.Add(new Claim(ClaimTypes.Role, r));
            }
            return Task.FromResult(new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity(claims, "Test"))));
        }
    }

    private sealed class TestHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    private sealed class InsightsHarness : IAsyncDisposable
    {
        public SqliteConnection Connection { get; }
        public TenantContext TenantCtx { get; } = new();
        public TenantContextAccessor TenantAccessor { get; }
        public IDbContextFactory<ApplicationDbContext> Factory { get; }
        public IServiceScopeFactory ScopeFactory { get; }
        public CryptoService Crypto { get; }
        public SettingsService Settings { get; }
        public AuditService Audit { get; }
        public PermissionService Permissions { get; }
        public HealthMonitorService HealthMonitor { get; }
        public InsightsService Insights { get; }
        public NotificationService Notifications { get; }
        public Guid Tenant1Id { get; }
        public Guid Tenant2Id { get; }

        public InsightsHarness()
        {
            Connection = new SqliteConnection("Data Source=:memory:");
            Connection.Open();

            var options = new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseSqlite(Connection)
                .Options;

            using (var init = new ApplicationDbContext(options))
            {
                init.Database.EnsureCreated();
            }

            Factory = new TenantTestFactory(options, TenantCtx);
            var memCache = new MemoryCache(new MemoryCacheOptions());
            TenantAccessor = new TenantContextAccessor { Current = TenantCtx };
            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Encryption:Key"] = Convert.ToBase64String(new byte[32]) })
                .Build();

            Crypto = new CryptoService(config);
            Settings = new SettingsService(Factory, memCache, TenantAccessor);
            Audit = new AuditService(Factory, NullLogger<AuditService>.Instance);
            Permissions = new PermissionService(Factory, memCache);
            var providers = new DatabaseProviderFactory();
            var webhooks = new WebhookService(Factory, new TestHttpClientFactory(), NullLogger<WebhookService>.Instance);
            Notifications = new NotificationService(Factory, config, Settings, Crypto, webhooks, NullLogger<NotificationService>.Instance);
            HealthMonitor = new HealthMonitorService(Factory, Crypto, providers, Notifications, webhooks, NullLogger<HealthMonitorService>.Instance);
            Insights = new InsightsService(Factory, HealthMonitor, Permissions, Settings, memCache);

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton(Factory);
            services.AddScoped(_ => Factory.CreateDbContext());
            services.AddIdentityCore<ApplicationUser>()
                .AddRoles<IdentityRole>()
                .AddEntityFrameworkStores<ApplicationDbContext>();
            var provider = services.BuildServiceProvider();
            ScopeFactory = provider.GetRequiredService<IServiceScopeFactory>();

            using var scope = ScopeFactory.CreateScope();
            var roleMgr = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>();
            foreach (var r in new[] { Roles.SuperAdmin, Roles.Admin, Roles.Developer, Roles.Tester, Roles.Auditor })
            {
                roleMgr.CreateAsync(new IdentityRole(r)).GetAwaiter().GetResult();
            }

            using var db = Factory.CreateDbContext();
            var t1 = new Tenant { Name = "Acme Corp", Slug = "acme", Plan = "Enterprise", MaxDatabases = 5, MaxUsers = 10, IsActive = true };
            var t2 = new Tenant { Name = "Beta Labs", Slug = "beta", Plan = "Standard", MaxDatabases = 5, MaxUsers = 5, IsActive = true };
            db.Tenants.AddRange(t1, t2);
            db.SaveChanges();
            Tenant1Id = t1.Id;
            Tenant2Id = t2.Id;
            TenantCtx.SetTenant(t1.Id, t1.Slug, t1.Name);
        }

        public async Task<ApplicationUser> CreateUserAsync(string id, string email, Guid tenantId, string workspaceRole, bool isActive = true, bool locked = false, bool mustChangePwd = false)
        {
            using var scope = ScopeFactory.CreateScope();
            var userMgr = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var user = new ApplicationUser
            {
                Id = id,
                UserName = email,
                Email = email,
                DisplayName = email.Split('@')[0],
                IsActive = isActive,
                MustChangePassword = mustChangePwd,
                LockoutEnd = locked ? DateTimeOffset.UtcNow.AddMinutes(15) : null,
                EmailConfirmed = true
            };
            await userMgr.CreateAsync(user, "Str0ng!Pass#1234");
            await userMgr.AddToRoleAsync(user, workspaceRole);

            await using var db = await Factory.CreateDbContextAsync();
            db.UserTenantMemberships.Add(new UserTenantMembership
            {
                UserId = user.Id,
                TenantId = tenantId,
                Role = workspaceRole
            });
            await db.SaveChangesAsync();
            return user;
        }

        public async ValueTask DisposeAsync()
        {
            await Connection.DisposeAsync();
        }
    }

    [Fact]
    public async Task UserInsights_ComputesMetricsCapabilitiesDenialsAndIsolatesTenants()
    {
        await using var h = new InsightsHarness();
        var userA = await h.CreateUserAsync("u-a", "alice@acme.com", h.Tenant1Id, Roles.Developer);
        var userB = await h.CreateUserAsync("u-b", "bob@acme.com", h.Tenant1Id, Roles.Developer);
        var userC = await h.CreateUserAsync("u-c", "carol@beta.com", h.Tenant2Id, Roles.Developer);

        var db1 = new ManagedDatabase { TenantId = h.Tenant1Id, Name = "OrdersDb", Environment = "Production", Engine = DatabaseEngine.PostgreSql, EncryptedConnectionString = "enc", IsActive = true };
        var db2 = new ManagedDatabase { TenantId = h.Tenant1Id, Name = "SandboxDb", Environment = "Development", Engine = DatabaseEngine.SqlServer, EncryptedConnectionString = "enc", IsActive = true };
        var dbOther = new ManagedDatabase { TenantId = h.Tenant2Id, Name = "BetaDb", Environment = "Production", Engine = DatabaseEngine.MySql, EncryptedConnectionString = "enc", IsActive = true };

        var now = DateTimeOffset.UtcNow;
        await using (var db = await h.Factory.CreateDbContextAsync())
        {
            db.ManagedDatabases.AddRange(db1, db2, dbOther);
            db.PermissionGrants.AddRange(
                new PermissionGrant { TenantId = h.Tenant1Id, UserId = userA.Id, DatabaseId = db1.Id, PermissionCode = Perm.Select, Effect = PermissionEffect.Allow },
                new PermissionGrant { TenantId = h.Tenant1Id, UserId = userA.Id, DatabaseId = db1.Id, PermissionCode = Perm.Export, Effect = PermissionEffect.Allow, EndsAt = now.AddHours(6) },
                new PermissionGrant { TenantId = h.Tenant1Id, UserId = userA.Id, DatabaseId = db2.Id, PermissionCode = Perm.Select, Effect = PermissionEffect.Allow },
                new PermissionGrant { TenantId = h.Tenant1Id, UserId = userA.Id, DatabaseId = db2.Id, PermissionCode = Perm.Update, Effect = PermissionEffect.Allow, EndsAt = now.AddDays(3) }
            );
            db.AuditLogs.AddRange(
                new AuditLog { TenantId = h.Tenant1Id, UserId = userA.Id, UserName = userA.Email, DatabaseId = db1.Id, DatabaseName = db1.Name, Category = "Query", Action = "Execute", Outcome = "Success", DurationMs = 40, RowsReturned = 25, Timestamp = now.AddHours(-2) },
                new AuditLog { TenantId = h.Tenant1Id, UserId = userA.Id, UserName = userA.Email, DatabaseId = db1.Id, DatabaseName = db1.Name, Category = "Query", Action = "Execute", Outcome = "Success", DurationMs = 120, RowsReturned = 10, Timestamp = now.AddHours(-1) },
                new AuditLog { TenantId = h.Tenant1Id, UserId = userA.Id, UserName = userA.Email, DatabaseId = db1.Id, DatabaseName = db1.Name, Category = "Query", Action = "Execute", Outcome = "Denied", DurationMs = 5, Details = "Missing permission: DELETE", Timestamp = now.AddMinutes(-30) },
                new AuditLog { TenantId = h.Tenant1Id, UserId = userB.Id, UserName = userB.Email, DatabaseId = db1.Id, DatabaseName = db1.Name, Category = "Query", Action = "Execute", Outcome = "Success", DurationMs = 200, RowsReturned = 50, Timestamp = now.AddHours(-1) },
                new AuditLog { TenantId = h.Tenant2Id, UserId = userC.Id, UserName = userC.Email, DatabaseId = dbOther.Id, DatabaseName = dbOther.Name, Category = "Query", Action = "Execute", Outcome = "Success", DurationMs = 10, RowsReturned = 5, Timestamp = now.AddHours(-1) }
            );
            db.SavedQueries.AddRange(
                new SavedQuery { TenantId = h.Tenant1Id, UserId = userA.Id, DatabaseId = db1.Id, Name = "MyOrders", SqlText = "SELECT 1", IsShared = false },
                new SavedQuery { TenantId = h.Tenant1Id, UserId = userB.Id, DatabaseId = db1.Id, Name = "TeamOrders", SqlText = "SELECT 2", IsShared = true }
            );
            db.AccessRequests.Add(new AccessRequest { TenantId = h.Tenant1Id, RequesterId = userA.Id, DatabaseId = db1.Id, Permissions = Perm.Unmask, Justification = "Need debug", Status = RequestStatus.Pending });
            await db.SaveChangesAsync();
        }

        h.TenantCtx.SetTenant(h.Tenant1Id, "acme", "Acme Corp");
        var res = await h.Insights.GetUserInsightsAsync(userA.Id, days: 7, bypassCache: true);

        Assert.Equal(3, res.Executions.Total);
        Assert.Equal(2, res.Executions.SuccessCount);
        Assert.Equal(1, res.Executions.DeniedCount);
        Assert.Equal(35, res.Executions.TotalRows);
        Assert.Equal(120, res.Executions.P95LatencyMs);
        Assert.Equal(7, res.DailyTrend.Count);
        Assert.Equal(2, res.DatabaseAccess.Count);
        Assert.Contains(res.DatabaseAccess, d => d.DatabaseId == db1.Id && d.CanRead && !d.CanWrite && d.CanExport);
        Assert.Contains(res.DatabaseAccess, d => d.DatabaseId == db2.Id && d.CanRead && d.CanWrite);
        Assert.Equal(2, res.ActiveGrantCount);
        Assert.Equal(1, res.ExpiringWithin24hCount);
        Assert.Single(res.RecentDenials);
        Assert.Contains("DELETE", res.RecentDenials[0].Reason);
        Assert.Equal(1, res.PendingAccessRequests);
        Assert.Equal(1, res.PersonalSavedQueries);
        Assert.Equal(1, res.SharedSavedQueries);
    }

    [Fact]
    public async Task AdminInsights_AggregatesWorkspaceGovernanceMaskingAndHygiene()
    {
        await using var h = new InsightsHarness();
        var dev = await h.CreateUserAsync("dev-1", "dev@acme.com", h.Tenant1Id, Roles.Developer, mustChangePwd: true);
        var lockedUser = await h.CreateUserAsync("lock-1", "locked@acme.com", h.Tenant1Id, Roles.Tester, locked: true);
        var tenant2User = await h.CreateUserAsync("t2-u", "other@beta.com", h.Tenant2Id, Roles.Developer);

        var db1 = new ManagedDatabase { TenantId = h.Tenant1Id, Name = "BillingDb", Environment = "Production", Engine = DatabaseEngine.PostgreSql, EncryptedConnectionString = "enc", IsActive = true };
        var db2 = new ManagedDatabase { TenantId = h.Tenant2Id, Name = "BetaOnlyDb", Environment = "Production", Engine = DatabaseEngine.SqlServer, EncryptedConnectionString = "enc", IsActive = true };
        var now = DateTimeOffset.UtcNow;

        await using (var db = await h.Factory.CreateDbContextAsync())
        {
            db.ManagedDatabases.AddRange(db1, db2);
            db.PermissionGrants.AddRange(
                new PermissionGrant { TenantId = h.Tenant1Id, UserId = dev.Id, DatabaseId = db1.Id, PermissionCode = Perm.Unmask, Effect = PermissionEffect.Allow, EndsAt = now.AddHours(12) },
                new PermissionGrant { TenantId = h.Tenant1Id, UserId = dev.Id, DatabaseId = db1.Id, PermissionCode = Perm.Drop, Effect = PermissionEffect.Allow }
            );
            db.AuditLogs.AddRange(
                new AuditLog { TenantId = h.Tenant1Id, UserId = dev.Id, UserName = dev.Email, DatabaseId = db1.Id, DatabaseName = db1.Name, Category = "Query", Action = "Execute", Outcome = "Success", DurationMs = 50, Details = "[Masked: Email]", Timestamp = now.AddHours(-2) },
                new AuditLog { TenantId = h.Tenant1Id, UserId = dev.Id, UserName = dev.Email, DatabaseId = db1.Id, DatabaseName = db1.Name, Category = "Export", Action = "AuditExportCsv", Outcome = "Success", Timestamp = now.AddHours(-1) },
                new AuditLog { TenantId = h.Tenant1Id, UserId = lockedUser.Id, UserName = lockedUser.Email, DatabaseId = db1.Id, DatabaseName = db1.Name, Category = "Query", Action = "Execute", Outcome = "Denied", Details = "Missing permission: SELECT", Timestamp = now.AddHours(-1) },
                new AuditLog { TenantId = h.Tenant2Id, UserId = tenant2User.Id, UserName = tenant2User.Email, DatabaseId = db2.Id, DatabaseName = db2.Name, Category = "Query", Action = "Execute", Outcome = "Success", DurationMs = 999, Timestamp = now.AddHours(-1) }
            );
            db.AccessRequests.Add(new AccessRequest { TenantId = h.Tenant1Id, RequesterId = dev.Id, DatabaseId = db1.Id, Permissions = Perm.Select, Justification = "Need", Status = RequestStatus.Pending, CreatedAt = now.AddHours(-10) });
            db.AppLogs.AddRange(
                new AppLog { TenantId = h.Tenant1Id, Level = "Error", Message = "Timeout in tenant 1", Timestamp = now.AddHours(-2) },
                new AppLog { TenantId = h.Tenant2Id, Level = "Error", Message = "Error in tenant 2", Timestamp = now.AddHours(-2) }
            );
            await db.SaveChangesAsync();
        }

        h.TenantCtx.SetTenant(h.Tenant1Id, "acme", "Acme Corp");
        var res = await h.Insights.GetAdminInsightsAsync(days: 7, bypassCache: true);

        Assert.Equal(2, res.Executions.Total);
        Assert.Equal(1, res.Executions.SuccessCount);
        Assert.Equal(1, res.Executions.DeniedCount);
        Assert.Equal(1, res.MaskedQueryCount);
        Assert.Equal(1, res.ExportCount);
        Assert.Equal(1, res.AppErrors24h);
        Assert.Equal(1, res.HighRiskExposure.UnmaskGrants);
        Assert.Equal(1, res.HighRiskExposure.DestructiveDdlGrants);
        Assert.Equal(1, res.HighRiskExposure.ExpiringWithin48hGrants);
        Assert.Equal(2, res.UserHygiene.TotalMembers);
        Assert.Equal(1, res.UserHygiene.LockedUsers);
        Assert.Equal(1, res.UserHygiene.MustChangePasswordUsers);
        Assert.Equal(1, res.ApprovalSla.TotalPending);
        Assert.True(res.ApprovalSla.OldestPendingHours >= 9.5);
        Assert.Single(res.DatabaseHotspots);
        Assert.Single(res.DenialHotspots);
    }

    [Fact]
    public async Task PlatformInsights_AggregatesCrossTenantAndDetectsQuotaAndDormantAlerts()
    {
        await using var h = new InsightsHarness();
        var u1 = await h.CreateUserAsync("p-1", "u1@acme.com", h.Tenant1Id, Roles.Developer);
        await h.CreateUserAsync("p-2", "u2@beta.com", h.Tenant2Id, Roles.Developer);

        var now = DateTimeOffset.UtcNow;
        await using (var db = await h.Factory.CreateDbContextAsync())
        {
            // Tenant 1: 4 of 5 DBs (80% quota -> triggers quota alert)
            for (var i = 0; i < 4; i++)
            {
                db.ManagedDatabases.Add(new ManagedDatabase { TenantId = h.Tenant1Id, Name = $"AcmeDb{i}", Environment = "Production", Engine = DatabaseEngine.PostgreSql, EncryptedConnectionString = "enc", IsActive = true });
            }
            // Tenant 2: 1 DB, 0 queries (dormant alert)
            db.ManagedDatabases.Add(new ManagedDatabase { TenantId = h.Tenant2Id, Name = "BetaDb", Environment = "Development", Engine = DatabaseEngine.MySql, EncryptedConnectionString = "enc", IsActive = true });
            db.AuditLogs.Add(new AuditLog { TenantId = h.Tenant1Id, UserId = u1.Id, UserName = u1.Email, Category = "Query", Action = "Execute", Outcome = "Success", DurationMs = 30, Timestamp = now.AddHours(-1) });
            db.AppLogs.Add(new AppLog { TenantId = h.Tenant2Id, Level = "Error", Message = "Beta error", Timestamp = now.AddHours(-1) });
            await db.SaveChangesAsync();
        }

        var res = await h.Insights.GetPlatformInsightsAsync(days: 7, bypassCache: true);

        Assert.Equal(2, res.TotalWorkspaces);
        Assert.Equal(2, res.ActiveWorkspaces);
        Assert.Equal(2, res.TotalGlobalUsers);
        Assert.Equal(5, res.TotalDatabases);
        Assert.Equal(1, res.Executions.Total);
        Assert.Equal(1, res.GlobalAppErrors24h);
        Assert.Equal(2, res.EngineBreakdown.Count);
        Assert.Contains(res.Alerts, a => a.TenantSlug == "acme" && a.Title.Contains("Database quota"));
        Assert.Contains(res.Alerts, a => a.TenantSlug == "beta" && a.Title.Contains("No query activity"));
        Assert.Contains(res.Alerts, a => a.TenantSlug == "beta" && a.Title.Contains("application error"));
    }

    [Fact]
    public void ChartsAndIcons_RenderCleanlyInBunit()
    {
        var barIcon = Render<Icon>(p => p.Add(x => x.Name, "bar-chart"));
        Assert.NotEmpty(barIcon.Find("svg").Children);

        var trendIcon = Render<Icon>(p => p.Add(x => x.Name, "trending-up"));
        Assert.NotEmpty(trendIcon.Find("svg").Children);

        var emptyChart = Render<BarTrendChart>(p => p.Add(x => x.Data, []));
        Assert.Contains("No execution activity", emptyChart.Markup);

        var points = new List<DailyTrendPoint>
        {
            new(DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-1)), 4, 1, 0, 25),
            new(DateOnly.FromDateTime(DateTime.UtcNow), 6, 0, 1, 40)
        };
        var populatedChart = Render<BarTrendChart>(p => p.Add(x => x.Data, points));
        Assert.Contains("chart-bar-ok", populatedChart.Markup);
        Assert.Contains("Success (10)", populatedChart.Markup);

        var ratio = Render<RatioBar>(p => p.Add(x => x.Segments, [new("Success", 8, "ok"), new("Denied", 2, "warn")]));
        Assert.Contains("tone-ok", ratio.Markup);
        Assert.Contains("80%", ratio.Markup);
    }

    [Fact]
    public async Task AdminAndPlatformInsightsPages_RenderForAuthorizedRoles()
    {
        await using var h = new InsightsHarness();
        await h.CreateUserAsync("aud-1", "auditor@acme.com", h.Tenant1Id, Roles.Auditor);

        Services.AddSingleton(h.Factory);
        Services.AddSingleton(h.Insights);
        Services.AddSingleton(h.Audit);
        Services.AddSingleton(h.HealthMonitor);
        Services.AddSingleton(h.Permissions);
        Services.AddSingleton(h.Notifications);
        Services.AddSingleton<ITenantContext>(h.TenantCtx);
        Services.AddSingleton<ITenantContextAccessor>(h.TenantAccessor);
        Services.AddSingleton<ClientInfo>();
        Services.AddScoped<ToastService>();
        Services.AddSingleton<AuthenticationStateProvider>(new TestAuthStateProvider("aud-1", "auditor@acme.com", Roles.Auditor, Roles.SuperAdmin));

        var adminCut = Render<DbAccessManager.Components.Pages.Admin.Insights>();
        adminCut.WaitForAssertion(() =>
        {
            Assert.Contains("Workspace Insights", adminCut.Markup);
            Assert.Contains("High-Risk Permission Exposure", adminCut.Markup);
        });

        var platformCut = Render<DbAccessManager.Components.Pages.Admin.Platform.Insights>();
        platformCut.WaitForAssertion(() =>
        {
            Assert.Contains("Platform Insights", platformCut.Markup);
            Assert.Contains("Acme Corp", platformCut.Markup);
            Assert.Contains("Beta Labs", platformCut.Markup);
        });

        JSInterop.Mode = Bunit.JSRuntimeMode.Loose;
        var homeCut = Render<Home>();
        homeCut.WaitForAssertion(() =>
        {
            Assert.Contains("Recent runs", homeCut.Markup);
            Assert.DoesNotContain("My query activity", homeCut.Markup);
            Assert.DoesNotContain("Insights &amp; grants", homeCut.Markup);
        });
    }

    [Fact]
    public async Task DashboardTour_CanReplayAfterCompletion()
    {
        await using var h = new InsightsHarness();
        await h.CreateUserAsync("tour-user", "tour@acme.com", h.Tenant1Id, Roles.Admin);
        await using (var db = await h.Factory.CreateDbContextAsync())
        {
            var user = await db.Users.SingleAsync(u => u.Id == "tour-user");
            user.OnboardingCompleted = true;
            await db.SaveChangesAsync();
        }

        Services.AddSingleton(h.Factory);
        Services.AddSingleton(h.Insights);
        Services.AddSingleton(h.Permissions);
        Services.AddSingleton(h.Notifications);
        Services.AddSingleton<ITenantContext>(h.TenantCtx);
        Services.AddSingleton<ITenantContextAccessor>(h.TenantAccessor);
        Services.AddSingleton<ClientInfo>();
        Services.AddScoped<ToastService>();
        Services.AddSingleton<AuthenticationStateProvider>(new TestAuthStateProvider("tour-user", "tour@acme.com", Roles.Admin));
        JSInterop.Mode = Bunit.JSRuntimeMode.Loose;

        var nav = Services.GetRequiredService<NavigationManager>();
        nav.NavigateTo("/dashboard?tour=1");
        var home = Render<Home>();
        home.WaitForAssertion(() => Assert.Single(home.FindComponents<OnboardingTour>()));
        await home.FindComponent<OnboardingTour>().InvokeAsync(() => home.FindComponent<OnboardingTour>().Instance.OnTourFinished());
        home.WaitForAssertion(() => Assert.Empty(home.FindComponents<OnboardingTour>()));
        Assert.Equal("http://localhost/dashboard", nav.Uri);

        nav.NavigateTo("/dashboard?tour=1");
        home.WaitForAssertion(() => Assert.Single(home.FindComponents<OnboardingTour>()));
        Assert.Equal(2, JSInterop.Invocations.Count(i => i.Identifier == "dbamTour.start"));
    }
}
