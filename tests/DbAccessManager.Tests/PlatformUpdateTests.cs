using System.Net;
using System.Text;
using System.Text.Json;
using DbAccessManager.Data;
using DbAccessManager.Security;
using DbAccessManager.Services;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DbAccessManager.Tests;

public class PlatformUpdateTests
{
    private sealed class TestFactory(DbContextOptions<ApplicationDbContext> options) : IDbContextFactory<ApplicationDbContext>
    {
        public ApplicationDbContext CreateDbContext() => new(options);
        public Task<ApplicationDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new ApplicationDbContext(options));
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Url, string? Body, string? Auth)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add((request.Method, request.RequestUri?.ToString() ?? "", body, request.Headers.Authorization?.ToString()));
            return responder(request);
        }
    }

    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class Harness : IAsyncDisposable
    {
        public SqliteConnection Connection { get; }
        public DbContextOptions<ApplicationDbContext> Options { get; }
        public TestFactory Factory { get; }
        public SettingsService Settings { get; }
        public AuditService Audit { get; }
        public PlatformStateEvents StateEvents { get; } = new();
        public MemoryCache Cache { get; } = new(new MemoryCacheOptions());
        public NotificationService Notifications { get; }

        public Harness()
        {
            Connection = new SqliteConnection("Data Source=:memory:");
            Connection.Open();
            Options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(Connection).Options;
            using var init = new ApplicationDbContext(Options);
            init.Database.EnsureCreated();

            Factory = new TestFactory(Options);
            var tenantCtx = new TenantContext();
            tenantCtx.SetPlatformAdmin();
            var accessor = new TenantContextAccessor { Current = tenantCtx };
            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Encryption:Key"] = Convert.ToBase64String(new byte[32]) })
                .Build();
            var crypto = new CryptoService(config);
            Settings = new SettingsService(Factory, Cache, accessor);
            Audit = new AuditService(Factory, NullLogger<AuditService>.Instance);
            var services = new ServiceCollection().AddHttpClient().BuildServiceProvider();
            var webhook = new WebhookService(Factory, services.GetRequiredService<IHttpClientFactory>(), NullLogger<WebhookService>.Instance);
            Notifications = new NotificationService(Factory, config, Settings, crypto, webhook, NullLogger<NotificationService>.Instance);
        }

        public PlatformUpdateService CreateService(
            string runningVersion,
            StubHandler handler,
            bool configureUpdater = true)
        {
            var dict = new Dictionary<string, string?>
            {
                ["Updates:ReleasesUrl"] = "https://api.github.test/releases"
            };
            if (configureUpdater)
            {
                dict["Updater:Endpoint"] = "http://updater.test:9090";
                dict["Updater:Token"] = "test-secret-token";
            }

            var config = new ConfigurationBuilder().AddInMemoryCollection(dict).Build();
            return new PlatformUpdateService(
                Factory,
                Settings,
                Audit,
                new AppVersionInfo(runningVersion),
                StateEvents,
                config,
                new StubHttpClientFactory(handler),
                Cache,
                Notifications,
                NullLogger<PlatformUpdateService>.Instance);
        }

        public async ValueTask DisposeAsync() => await Connection.DisposeAsync();
    }

    [Fact]
    public void SemVerComparer_ComparesVersionsAndValidatesTags()
    {
        Assert.True(SemVerComparer.IsNewer("v0.2.0", "0.1.0"));
        Assert.True(SemVerComparer.IsNewer("0.1.1", "0.1.0"));
        Assert.True(SemVerComparer.IsNewer("0.1.0", "0.1.0-rc.1"));
        Assert.False(SemVerComparer.IsNewer("0.1.0", "0.1.0"));
        Assert.False(SemVerComparer.IsNewer("0.0.9", "0.1.0"));
        Assert.Equal("0.2.0", SemVerComparer.NormalizeTagVersion("v0.2.0"));

        Assert.True(SemVerComparer.IsValidDockerTag("0.2.0"));
        Assert.True(SemVerComparer.IsValidDockerTag("0.2.0-rc.1"));
        Assert.False(SemVerComparer.IsValidDockerTag("0.2.0; rm -rf /"));
        Assert.False(SemVerComparer.IsValidDockerTag("../bad"));

        var info = new AppVersionInfo("0.2.0+1234567890abcdef");
        Assert.Equal("0.2.0", info.Version);
        Assert.Equal("1234567", info.CommitSha);
    }

    [Fact]
    public async Task CheckForUpdates_FiltersDraftsAndMarksNewerReleases()
    {
        await using var h = new Harness();
        var releasesJson = JsonSerializer.Serialize(new object[]
        {
            new { tag_name = "v0.3.0-rc.1", name = "v0.3.0-rc.1", body = "RC", html_url = "https://github.test/rc", published_at = DateTimeOffset.UtcNow, prerelease = true, draft = false },
            new { tag_name = "v0.2.0", name = "Query Gate v0.2.0", body = "New features", html_url = "https://github.test/0.2.0", published_at = DateTimeOffset.UtcNow.AddDays(-1), prerelease = false, draft = false },
            new { tag_name = "v0.1.0", name = "Query Gate v0.1.0", body = "Initial", html_url = "https://github.test/0.1.0", published_at = DateTimeOffset.UtcNow.AddDays(-5), prerelease = false, draft = false },
            new { tag_name = "v0.9.0", name = "Draft", body = "Draft", html_url = "https://github.test/draft", published_at = DateTimeOffset.UtcNow, prerelease = false, draft = true }
        });

        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(releasesJson, Encoding.UTF8, "application/json")
        });

        var svc = h.CreateService("0.1.0", handler);
        var check = await svc.CheckForUpdatesAsync(forceRefresh: true, includePrereleases: false);

        Assert.Null(check.Error);
        Assert.Equal(2, check.Releases.Count);
        Assert.NotNull(check.LatestRelease);
        Assert.Equal("0.2.0", check.LatestRelease!.Version);
        Assert.True(check.LatestRelease.IsNewer);
        Assert.True(check.Releases.Single(r => r.Version == "0.1.0").IsCurrent);
    }

    [Fact]
    public async Task ImmediateUpdate_EnablesMaintenanceMode_AndStartupReconcileDisablesIt()
    {
        await using var h = new Harness();
        await using (var db = await h.Factory.CreateDbContextAsync())
        {
            var role = new IdentityRole { Id = "r-super", Name = Roles.SuperAdmin, NormalizedName = "SUPERADMIN" };
            var user = new ApplicationUser { Id = "u-super", UserName = "super@example.com", Email = "super@example.com" };
            db.Roles.Add(role);
            db.Users.Add(user);
            db.UserRoles.Add(new IdentityUserRole<string> { UserId = user.Id, RoleId = role.Id });
            await db.SaveChangesAsync();
        }

        var handler = new StubHandler(req =>
        {
            var url = req.RequestUri!.AbsolutePath;
            if (url == "/health")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"ok":true,"dockerReady":true,"currentTag":"0.1.0"}""", Encoding.UTF8, "application/json")
                };
            }
            if (url == "/update")
            {
                return new HttpResponseMessage(HttpStatusCode.Accepted)
                {
                    Content = new StringContent("""{"accepted":true}""", Encoding.UTF8, "application/json")
                };
            }
            if (url.StartsWith("/jobs/"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"status":"succeeded","phase":"completed","logs":"Pulled 0.2.0\nHealthy","rolledBack":false}""", Encoding.UTF8, "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var eventFired = 0;
        h.StateEvents.Changed += () => eventFired++;

        var svc = h.CreateService("0.1.0", handler);
        var actor = new Actor("u-super", "super@example.com", "127.0.0.1", "Test", WellKnownTenants.Platform);
        var result = await svc.TriggerImmediateUpdateAsync(actor, "v0.2.0", customMaintenanceMessage: "Updating to 0.2.0 now.");

        Assert.True(result.Ok);
        Assert.True(eventFired >= 1);
        Assert.True(await h.Settings.GetPlatformBoolAsync("Platform:MaintenanceMode"));
        Assert.Equal("Updating to 0.2.0 now.", await h.Settings.GetPlatformAsync("Platform:MaintenanceMessage"));

        var updateReq = handler.Requests.Single(r => r.Url.EndsWith("/update"));
        Assert.Equal("Bearer test-secret-token", updateReq.Auth);
        Assert.Contains("\"targetTag\":\"0.2.0\"", updateReq.Body);

        // Simulate new container booting on 0.2.0
        var newSvc = h.CreateService("0.2.0", handler);
        await newSvc.ReconcileOnStartupAsync();

        Assert.False(await h.Settings.GetPlatformBoolAsync("Platform:MaintenanceMode"));
        var jobs = await newSvc.ListJobsAsync();
        var job = Assert.Single(jobs);
        Assert.Equal(UpdateJobStatus.Succeeded, job.Status);
        Assert.Contains("Pulled 0.2.0", job.Logs);

        await using var verifyDb = await h.Factory.CreateDbContextAsync();
        Assert.True(await verifyDb.AuditLogs.IgnoreQueryFilters().AnyAsync(a => a.Action == "SystemUpdateStarted"));
        Assert.True(await verifyDb.AuditLogs.IgnoreQueryFilters().AnyAsync(a => a.Action == "SystemUpdateCompleted"));
        Assert.True(await verifyDb.Notifications.IgnoreQueryFilters().AnyAsync(n => n.UserId == "u-super" && n.Title.Contains("0.2.0")));
    }

    [Fact]
    public async Task ImmediateUpdate_RestoresMaintenanceMode_WhenUpdaterRejects()
    {
        await using var h = new Harness();
        var handler = new StubHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath == "/health")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"ok":true,"dockerReady":true,"currentTag":"0.1.0"}""", Encoding.UTF8, "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.InternalServerError)
            {
                Content = new StringContent("Docker pull error")
            };
        });

        var svc = h.CreateService("0.1.0", handler);
        var actor = new Actor("u-super", "super@example.com", null, null, WellKnownTenants.Platform);
        var result = await svc.TriggerImmediateUpdateAsync(actor, "0.2.0");

        Assert.False(result.Ok);
        Assert.False(await h.Settings.GetPlatformBoolAsync("Platform:MaintenanceMode"));
        var job = Assert.Single(await svc.ListJobsAsync());
        Assert.Equal(UpdateJobStatus.Failed, job.Status);
    }

    [Fact]
    public async Task ScheduledUpdate_DisplaysBanner_CanBeCancelled_AndDueJobTriggersUpdate()
    {
        await using var h = new Harness();
        var handler = new StubHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath == "/health")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"ok":true,"dockerReady":true,"currentTag":"0.1.0"}""", Encoding.UTF8, "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.Accepted)
            {
                Content = new StringContent("""{"accepted":true}""", Encoding.UTF8, "application/json")
            };
        });

        var svc = h.CreateService("0.1.0", handler);
        var actor = new Actor("u-super", "super@example.com", null, null, WellKnownTenants.Platform);

        // Past schedule is rejected
        var past = await svc.ScheduleUpdateAsync(actor, "0.2.0", DateTimeOffset.UtcNow.AddMinutes(-5));
        Assert.False(past.Ok);

        // Valid future schedule
        var future = DateTimeOffset.UtcNow.AddHours(2);
        var scheduled = await svc.ScheduleUpdateAsync(actor, "0.2.0", future, customBannerMessage: "Planned upgrade tonight.");
        Assert.True(scheduled.Ok);
        Assert.False(await h.Settings.GetPlatformBoolAsync("Platform:MaintenanceMode"));

        var pending = await svc.GetPendingScheduledUpdateAsync();
        Assert.NotNull(pending);
        Assert.Equal("Planned upgrade tonight.", pending!.ScheduledBannerMessage);

        // Cancel works
        var cancelled = await svc.CancelScheduledUpdateAsync(actor, pending.Id);
        Assert.True(cancelled.Ok);
        Assert.Null(await svc.GetPendingScheduledUpdateAsync());

        // Schedule again, then simulate time advancing past ScheduledForUtc
        Assert.True((await svc.ScheduleUpdateAsync(actor, "0.2.0", DateTimeOffset.UtcNow.AddMinutes(10))).Ok);
        await using (var db = await h.Factory.CreateDbContextAsync())
        {
            var row = await db.PlatformUpdateJobs.FirstAsync(j => j.Status == UpdateJobStatus.Scheduled);
            row.ScheduledForUtc = DateTimeOffset.UtcNow.AddSeconds(-10);
            await db.SaveChangesAsync();
        }

        await svc.ProcessDueUpdatesAsync();
        Assert.True(await h.Settings.GetPlatformBoolAsync("Platform:MaintenanceMode"));
        Assert.Contains(handler.Requests, r => r.Url.EndsWith("/update"));
    }

    [Fact]
    public async Task ReconcileOnStartup_MarksRolledBackJobFailed_AndDisablesMaintenanceMode()
    {
        await using var h = new Harness();
        var jobId = Guid.NewGuid();
        await using (var db = await h.Factory.CreateDbContextAsync())
        {
            db.PlatformUpdateJobs.Add(new PlatformUpdateJob
            {
                Id = jobId,
                FromVersion = "0.1.0",
                TargetVersion = "0.2.0",
                Status = UpdateJobStatus.InProgress,
                TriggerMode = "Immediate",
                PreviousMaintenanceMode = false,
                RequestedByUserId = "u-super",
                RequestedByEmail = "super@example.com",
                StartedAt = DateTimeOffset.UtcNow.AddMinutes(-2)
            });
            await db.SaveChangesAsync();
        }
        await h.Settings.SetPlatformAsync("Platform:MaintenanceMode", "true");

        var handler = new StubHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath == $"/jobs/{jobId}")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"status":"rolled_back","phase":"failed","error":"Healthcheck failed","logs":"Rolled back to 0.1.0","rolledBack":true}""", Encoding.UTF8, "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var svc = h.CreateService("0.1.0", handler);
        await svc.ReconcileOnStartupAsync();

        Assert.False(await h.Settings.GetPlatformBoolAsync("Platform:MaintenanceMode"));
        var job = Assert.Single(await svc.ListJobsAsync());
        Assert.Equal(UpdateJobStatus.Failed, job.Status);
        Assert.Contains("Healthcheck failed", job.ErrorMessage);
        Assert.Contains("Rolled back to 0.1.0", job.Logs);
    }

    [Fact]
    public async Task CheckForUpdates_UpgradeReleases_ExcludesCurrentAndDowngrades()
    {
        await using var h = new Harness();
        var releasesJson = JsonSerializer.Serialize(new object[]
        {
            new { tag_name = "v0.3.0", name = "v0.3.0", body = "New", html_url = "https://github.test/0.3.0", published_at = DateTimeOffset.UtcNow, prerelease = false, draft = false },
            new { tag_name = "v0.2.0", name = "v0.2.0", body = "Current", html_url = "https://github.test/0.2.0", published_at = DateTimeOffset.UtcNow.AddDays(-2), prerelease = false, draft = false },
            new { tag_name = "v0.1.0", name = "v0.1.0", body = "Old", html_url = "https://github.test/0.1.0", published_at = DateTimeOffset.UtcNow.AddDays(-5), prerelease = false, draft = false }
        });

        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(releasesJson, Encoding.UTF8, "application/json")
        });

        var svc = h.CreateService("0.2.0", handler);
        var check = await svc.CheckForUpdatesAsync(forceRefresh: true, includePrereleases: false);

        Assert.Single(check.UpgradeReleases);
        Assert.Equal("0.3.0", check.UpgradeReleases[0].Version);
    }

    [Theory]
    [InlineData("0.1.0")]
    [InlineData("v0.1.0")]
    [InlineData("0.2.0")]
    [InlineData("latest")]
    public async Task TriggerAndScheduleUpdate_RejectDowngradesSameVersionAndNonSemVerTags(string targetVersion)
    {
        await using var h = new Harness();
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"ok":true,"dockerReady":true,"currentTag":"0.2.0"}""", Encoding.UTF8, "application/json")
        });

        var svc = h.CreateService("0.2.0", handler);
        var actor = new Actor("u-super", "super@example.com", null, null, WellKnownTenants.Platform);

        var imm = await svc.TriggerImmediateUpdateAsync(actor, targetVersion);
        Assert.False(imm.Ok);

        var sched = await svc.ScheduleUpdateAsync(actor, targetVersion, DateTimeOffset.UtcNow.AddHours(1));
        Assert.False(sched.Ok);
        Assert.Empty(await svc.ListJobsAsync());
    }
}
