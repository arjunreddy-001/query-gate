using System.Net.Mail;
using System.Net.Mime;
using DbAccessManager.Data;
using DbAccessManager.Security;
using DbAccessManager.Services;
using DbAccessManager.Services.Email;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DbAccessManager.Tests;

public class EmailTemplateTests
{
    private sealed class TenantTestFactory(DbContextOptions<ApplicationDbContext> options, ITenantContext tenantContext)
        : IDbContextFactory<ApplicationDbContext>
    {
        public ApplicationDbContext CreateDbContext() => new(options, tenantContext);
        public Task<ApplicationDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new ApplicationDbContext(options, tenantContext));
    }

    private sealed class Harness : IAsyncDisposable
    {
        public SqliteConnection Connection { get; }
        public TenantContext TenantCtx { get; } = new();
        public TenantContextAccessor TenantAccessor { get; } = new();
        public IDbContextFactory<ApplicationDbContext> Factory { get; }
        public MemoryCache Cache { get; } = new(new MemoryCacheOptions());
        public CryptoService Crypto { get; }
        public SettingsService Settings { get; }
        public AuditService Audit { get; }
        public EmailTemplateService Templates { get; }
        public NotificationService Notifications { get; }
        public IConfiguration Config { get; }

        public Harness(Dictionary<string, string?>? extraConfig = null)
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

            TenantCtx.SetTenant(WellKnownTenants.Default, "default", "Default Workspace");
            TenantAccessor.Current = TenantCtx;
            Factory = new TenantTestFactory(options, TenantCtx);

            var cfgMap = new Dictionary<string, string?>
            {
                ["Encryption:Key"] = Convert.ToBase64String(new byte[32])
            };
            if (extraConfig is not null)
            {
                foreach (var kv in extraConfig) cfgMap[kv.Key] = kv.Value;
            }
            Config = new ConfigurationBuilder().AddInMemoryCollection(cfgMap).Build();

            Crypto = new CryptoService(Config);
            Settings = new SettingsService(Factory, Cache, TenantAccessor);
            Audit = new AuditService(Factory, NullLogger<AuditService>.Instance);
            Templates = new EmailTemplateService(Factory, Audit, Cache);

            var services = new ServiceCollection();
            services.AddHttpClient();
            var sp = services.BuildServiceProvider();
            var webhooks = new WebhookService(Factory, sp.GetRequiredService<IHttpClientFactory>(), NullLogger<WebhookService>.Instance);
            Notifications = new NotificationService(Factory, Config, Settings, Crypto, webhooks, NullLogger<NotificationService>.Instance, Templates, TenantAccessor);
        }

        public ValueTask DisposeAsync() => Connection.DisposeAsync();
    }

    [Fact]
    public void All_Default_Templates_Render_Valid_Branded_Html_And_PlainText()
    {
        Assert.Equal(24, EmailTemplateDefaults.All.Count);

        foreach (var def in EmailTemplateDefaults.All)
        {
            var rendered = EmailTemplateRenderer.Render(def.Blueprint, def.SampleTokens, "https://querygate.example.com");
            Assert.False(string.IsNullOrWhiteSpace(rendered.Subject));
            Assert.False(string.IsNullOrWhiteSpace(rendered.HtmlBody));
            Assert.False(string.IsNullOrWhiteSpace(rendered.PlainTextBody));
            Assert.Contains("Query Gate", rendered.HtmlBody);
            Assert.Contains("#5b5bf0", rendered.HtmlBody);
            Assert.DoesNotContain("{{", rendered.Subject);
            Assert.DoesNotContain("{{", rendered.HtmlBody);
            Assert.DoesNotContain("{{", rendered.PlainTextBody);
        }
    }

    [Fact]
    public void Renderer_HtmlEncodes_UserControlled_Tokens_And_Blocks_Javascript_Urls()
    {
        var template = EmailTemplateDefaults.CreateDefaultEntity(EmailTemplateKeys.SecurityQueryDenied);
        var tokens = new Dictionary<string, string>
        {
            ["WorkspaceName"] = "<script>alert('ws')</script>",
            ["ActorEmail"] = "evil\"onclick=\"alert(1)@acme.com",
            ["DatabaseName"] = "Orders<DB>",
            ["Environment"] = "Production",
            ["DenialReason"] = "Blocked <b>tag</b>",
            ["SqlPreview"] = "SELECT '<script>xss()</script>' FROM dual;",
            ["ClientIp"] = "127.0.0.1",
            ["ActionUrl"] = "javascript:alert(1)"
        };

        var rendered = EmailTemplateRenderer.Render(template, tokens, "https://querygate.example.com");

        Assert.DoesNotContain("<script>", rendered.HtmlBody);
        Assert.Contains("&lt;script&gt;alert", rendered.HtmlBody);
        Assert.DoesNotContain("javascript:alert", rendered.HtmlBody);
        Assert.DoesNotContain("\"onclick=\"", rendered.HtmlBody);
    }

    [Fact]
    public void Renderer_Resolves_Relative_ActionUrl_Against_BaseUrl()
    {
        var template = EmailTemplateDefaults.CreateDefaultEntity(EmailTemplateKeys.UserWelcomeCredentials);
        var tokens = new Dictionary<string, string>
        {
            ["WorkspaceName"] = "Acme",
            ["UserDisplayName"] = "Alice",
            ["UserEmail"] = "alice@acme.com",
            ["AssignedRole"] = "Developer",
            ["TemporaryPassword"] = "Secr3t!Pass99",
            ["ActorEmail"] = "admin@acme.com",
            ["ActionUrl"] = "/Account/Login"
        };

        var rendered = EmailTemplateRenderer.Render(template, tokens, "https://gate.acme.com/");

        Assert.Contains("https://gate.acme.com/Account/Login", rendered.HtmlBody);
        Assert.Contains("Secr3t!Pass99", rendered.HtmlBody);
        Assert.Contains("Secr3t!Pass99", rendered.PlainTextBody);
    }

    [Fact]
    public async Task EmailTemplateService_Save_Cache_And_Reset_RoundTrips()
    {
        await using var h = new Harness();
        var actor = new Actor("super-1", "super@acme.com", "127.0.0.1", "Test");

        var initial = await h.Templates.GetEffectiveAsync(EmailTemplateKeys.AccessRequestSubmitted);
        Assert.True(initial.IsEnabled);

        initial.SubjectTemplate = "[Custom] Request on {{DatabaseName}}";
        initial.IsEnabled = false;
        initial.BadgeText = "REVIEW";
        var saveRes = await h.Templates.SaveAsync(actor, initial);
        Assert.True(saveRes.Ok);

        var loaded = await h.Templates.GetEffectiveAsync(EmailTemplateKeys.AccessRequestSubmitted);
        Assert.False(loaded.IsEnabled);
        Assert.Equal("[Custom] Request on {{DatabaseName}}", loaded.SubjectTemplate);
        Assert.Equal("REVIEW", loaded.BadgeText);

        var resetRes = await h.Templates.ResetToDefaultAsync(actor, EmailTemplateKeys.AccessRequestSubmitted);
        Assert.True(resetRes.Ok);

        var afterReset = await h.Templates.GetEffectiveAsync(EmailTemplateKeys.AccessRequestSubmitted);
        Assert.True(afterReset.IsEnabled);
        Assert.NotEqual("[Custom] Request on {{DatabaseName}}", afterReset.SubjectTemplate);
    }

    [Fact]
    public async Task SettingsService_Smtp_Falls_Back_From_Workspace_To_Platform_To_Config()
    {
        await using var h = new Harness(new Dictionary<string, string?>
        {
            ["Smtp:Host"] = "smtp.config.local",
            ["Smtp:Port"] = "2525",
            ["Smtp:From"] = "config@acme.com"
        });

        // 1. Neither workspace nor platform configured -> falls back to IConfiguration
        var cfg1 = await h.Settings.GetSmtpConfigAsync(h.Crypto, h.Config);
        Assert.True(cfg1.IsConfigured);
        Assert.Equal("smtp.config.local", cfg1.Host);

        // 2. Platform SMTP configured -> workspace inherits Platform SMTP over IConfiguration
        await h.Settings.SavePlatformSmtpConfigAsync(h.Crypto, "smtp.platform.local", 587, true, "plat@acme.com", "plat-secret", "noreply@platform.acme.com", "Platform Mailer");
        var cfg2 = await h.Settings.GetSmtpConfigAsync(h.Crypto, h.Config);
        Assert.Equal("smtp.platform.local", cfg2.Host);
        Assert.Equal("noreply@platform.acme.com", cfg2.From);
        Assert.Equal("Platform Mailer", cfg2.FromName);

        // 3. Workspace SMTP configured -> overrides Platform SMTP
        await h.Settings.SaveSmtpConfigAsync(h.Crypto, "smtp.tenant.local", 465, true, "ws@acme.com", "ws-secret", "ws@acme.com", "Tenant Mailer");
        var cfg3 = await h.Settings.GetSmtpConfigAsync(h.Crypto, h.Config);
        Assert.Equal("smtp.tenant.local", cfg3.Host);
        Assert.Equal("ws@acme.com", cfg3.From);
    }

    [Fact]
    public void TryBuildTemplatedMailMessage_Creates_Multipart_Plain_And_Html_Views()
    {
        var smtp = new SmtpConfig("smtp.example.com", 587, true, null, null, "noreply@example.com", true, false, "Query Gate Alerts");
        var to = new MailAddress("alice@example.com");

        var ok = NotificationService.TryBuildTemplatedMailMessage(smtp, to, "Hello", "<html><body>Hi</body></html>", "Hi", out var msg, out var error);

        Assert.True(ok);
        Assert.Null(error);
        Assert.NotNull(msg);
        Assert.Equal(2, msg!.AlternateViews.Count);
        Assert.Equal(MediaTypeNames.Text.Plain, msg.AlternateViews[0].ContentType.MediaType);
        Assert.Equal(MediaTypeNames.Text.Html, msg.AlternateViews[1].ContentType.MediaType);
    }

    [Fact]
    public async Task SendTemplateEmailAsync_Respects_Disabled_Template_Flag()
    {
        await using var h = new Harness();
        var actor = new Actor("super-1", "super@acme.com", "127.0.0.1", "Test");

        var tpl = await h.Templates.GetEffectiveAsync(EmailTemplateKeys.UserWelcomeCredentials);
        tpl.IsEnabled = false;
        await h.Templates.SaveAsync(actor, tpl);

        var res = await h.Notifications.SendTemplateEmailAsync("alice@acme.com", EmailTemplateKeys.UserWelcomeCredentials, ignoreEnabledFlag: false);
        Assert.False(res.Ok);
        Assert.Contains("disabled", res.Error);
    }
}
