using System.Net;
using System.Security.Claims;
using DbAccessManager.Components;
using DbAccessManager.Data;
using DbAccessManager.Security;
using DbAccessManager.Services;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DbAccessManager.Tests;

public class AntiforgeryAndLoggingTests
{
    private sealed class SimpleDbContextFactory(DbContextOptions<ApplicationDbContext> options) : IDbContextFactory<ApplicationDbContext>
    {
        public ApplicationDbContext CreateDbContext() => new(options);
        public Task<ApplicationDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new ApplicationDbContext(options));
    }

    [Fact]
    public async Task AppDbLoggerProvider_EnrichesEntriesWithHttpContextAndReExecutePath()
    {
        var services = new ServiceCollection();
        var dbName = "LoggerHttpContextTests_" + Guid.NewGuid();
        services.AddDbContextFactory<ApplicationDbContext>(opt => opt.UseInMemoryDatabase(dbName));
        services.AddSingleton<ITenantContext, TenantContext>();
        var tenantAccessor = new TenantContextAccessor();
        var tenantId = Guid.NewGuid();
        var resolvedTenant = new TenantContext();
        resolvedTenant.SetTenant(tenantId, "acme", "Acme");
        tenantAccessor.Current = resolvedTenant;
        services.AddSingleton<ITenantContextAccessor>(tenantAccessor);

        var httpContext = new DefaultHttpContext
        {
            TraceIdentifier = "corr-123456",
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "alice@acme.test")], "Cookies"))
        };
        httpContext.Request.Method = HttpMethods.Post;
        httpContext.Request.PathBase = "/t/acme";
        httpContext.Request.Path = "/not-found";
        httpContext.Request.ContentType = "application/x-www-form-urlencoded";
        httpContext.Request.Headers.Referer = "https://querygate.local/t/acme/dashboard";
        httpContext.Response.StatusCode = StatusCodes.Status400BadRequest;
        httpContext.Features.Set<IStatusCodeReExecuteFeature>(new StatusCodeReExecuteFeature
        {
            OriginalPathBase = "",
            OriginalPath = "/Account/Logout",
            OriginalQueryString = ""
        });

        var httpAccessor = new HttpContextAccessor { HttpContext = httpContext };
        services.AddSingleton<IHttpContextAccessor>(httpAccessor);

        var sp = services.BuildServiceProvider();

        using (var provider = new AppDbLoggerProvider(
            sp.GetRequiredService<IServiceScopeFactory>(),
            httpAccessor,
            tenantAccessor))
        {
            var logger = provider.CreateLogger("Microsoft.AspNetCore.Diagnostics.ExceptionHandlerMiddleware");
            logger.LogError(new InvalidOperationException("Boom"), "An unhandled exception has occurred while executing the request.");
            await Task.Delay(450);
        }

        var factory = sp.GetRequiredService<IDbContextFactory<ApplicationDbContext>>();
        await using var db = await factory.CreateDbContextAsync();
        var log = await db.AppLogs.IgnoreQueryFilters().SingleAsync();

        Assert.Equal("Error", log.Level);
        Assert.Equal("corr-123456", log.CorrelationId);
        Assert.Equal("alice@acme.test", log.UserName);
        Assert.Equal(tenantId, log.TenantId);
        Assert.Contains("POST /Account/Logout -> /t/acme/not-found", log.Endpoint);
        Assert.Contains("POST /Account/Logout -> /t/acme/not-found", log.Message);
        Assert.Contains("Status: 400", log.Exception);
        Assert.Contains("Referer: https://querygate.local/t/acme/dashboard", log.Exception);
        Assert.Contains("Boom", log.Exception);
    }

    [Fact]
    public async Task TenantResolutionMiddleware_DoesNotRedirectErrorPage()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase("TenantErrorPageTests_" + Guid.NewGuid())
            .Options;
        var factory = new SimpleDbContextFactory(options);
        var cache = new TenantLookupCache();
        cache.SetBySlug("default", new CachedTenant(Guid.NewGuid(), "default", "Default Workspace", true));

        var nextCalls = 0;
        var middleware = new TenantResolutionMiddleware(
            _ => { nextCalls++; return Task.CompletedTask; },
            factory,
            cache,
            NullLogger<TenantResolutionMiddleware>.Instance);

        var context = new DefaultHttpContext();
        context.Request.Path = "/Error";

        await middleware.InvokeAsync(context, new TenantContext(), new TenantContextAccessor());

        Assert.Equal(1, nextCalls);
        Assert.NotEqual(StatusCodes.Status302Found, context.Response.StatusCode);
    }

    [Fact]
    public async Task Pipeline_PostWithInvalidAntiforgery_DoesNotCrashOnStatusCodeReExecute_AndRootAntiforgeryCookieWorksAcrossTenantLogout()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = Environments.Production,
            ApplicationName = typeof(App).Assembly.GetName().Name
        });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();

        var services = builder.Services;
        services.AddRazorComponents().AddInteractiveServerComponents();
        services.AddCascadingAuthenticationState();
        services.AddScoped<DbAccessManager.Components.Account.IdentityRedirectManager>();
        services.AddHttpContextAccessor();
        services.AddHttpClient();
        services.AddAntiforgery(options => options.Cookie.Path = "/");
        services.AddMemoryCache();
        services.AddDbContextFactory<ApplicationDbContext>(opt => opt.UseSqlite(connection));
        services.AddScoped(sp => sp.GetRequiredService<IDbContextFactory<ApplicationDbContext>>().CreateDbContext());
        services.AddIdentityCore<ApplicationUser>()
            .AddRoles<IdentityRole>()
            .AddEntityFrameworkStores<ApplicationDbContext>()
            .AddSignInManager()
            .AddDefaultTokenProviders();
        services.AddAuthentication(IdentityConstants.ApplicationScheme).AddIdentityCookies();
        services.AddAuthorization();
        services.AddSingleton<ITenantLookupCache, TenantLookupCache>();
        services.AddSingleton<IDatabaseCache, DatabaseCache>();
        services.AddSingleton<IUserStatusCache, UserStatusCache>();
        services.AddSingleton<PermissionResolver>();
        services.AddSingleton<CryptoService>();
        services.AddSingleton<SettingsService>();
        services.AddSingleton<AuditService>();
        services.AddSingleton<AppLogService>();
        services.AddSingleton<UserProfileEvents>();
        services.AddSingleton(new AppVersionInfo("0.1.0"));
        services.AddSingleton<PlatformStateEvents>();
        services.AddSingleton<PlatformUpdateService>();
        services.AddSingleton<PermissionService>();
        services.AddSingleton<AccessConfigurationService>();
        services.AddSingleton<WebhookService>();
        services.AddSingleton<NotificationService>();
        services.AddScoped<OidcService>();
        services.AddScoped<ClientInfo>();
        services.AddScoped<ToastService>();
        services.AddScoped<ITenantContext, TenantContext>();
        services.AddSingleton<ITenantContextAccessor, TenantContextAccessor>();
        services.AddSingleton<ILoggerProvider, AppDbLoggerProvider>();

        var app = builder.Build();

        app.Use(async (context, next) =>
        {
            context.TraceIdentifier = Guid.NewGuid().ToString("N")[..12];
            await next();
        });
        app.UseExceptionHandler("/Error", createScopeForErrors: true);
        app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
        app.UseStatusCodePagesGuard();
        app.UseMiddleware<TenantResolutionMiddleware>();
        app.UseRouting();
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseAntiforgery();
        app.UseAntiforgeryFailureHandling();

        app.MapStaticAssets();
        app.MapGet("/token-test", (HttpContext ctx, IAntiforgery af) =>
        {
            var tokens = af.GetAndStoreTokens(ctx);
            return Results.Json(new { tokens.RequestToken });
        });
        app.MapPost("/throw-post", () => { throw new InvalidOperationException("Simulated POST crash"); }).AllowAnonymous();
        app.MapRazorComponents<App>().AddInteractiveServerRenderMode();
        app.MapAdditionalIdentityEndpoints();

        using (var scope = app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            await db.Database.EnsureCreatedAsync();
            db.Tenants.Add(new Tenant { Name = "Default", Slug = "default", IsActive = true });
            await db.SaveChangesAsync();
        }

        await app.StartAsync();
        try
        {
            var baseUrl = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
            using var handler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false };
            using var client = new HttpClient(handler) { BaseAddress = new Uri(baseUrl) };

            // 1. POST /Account/Logout without antiforgery token must NOT throw InvalidOperationException (500).
            var logoutForm = new FormUrlEncodedContent([new KeyValuePair<string, string>("ReturnUrl", "/Account/Login")]);
            var logoutResp = await client.PostAsync("/Account/Logout", logoutForm);
            Assert.Equal(HttpStatusCode.SeeOther, logoutResp.StatusCode);
            Assert.Equal("/Account/Login", logoutResp.Headers.Location?.ToString());

            // 2. POST /Account/Login without antiforgery token redirects back to /Account/Login with error query param.
            var loginForm = new FormUrlEncodedContent([new KeyValuePair<string, string>("Input.Email", "a@b.com")]);
            var loginResp = await client.PostAsync("/Account/Login?ReturnUrl=%2Ft%2Fdefault%2Fquery", loginForm);
            Assert.Equal(HttpStatusCode.SeeOther, loginResp.StatusCode);
            var location = loginResp.Headers.Location?.ToString() ?? "";
            Assert.StartsWith("/Account/Login?error=", location);
            Assert.Contains("returnUrl=%2Ft%2Fdefault%2Fquery", location);

            // 3. POST to unknown route under resolved tenant must NOT re-execute /not-found or throw 500.
            var missingPost = await client.PostAsync("/t/default/does-not-exist", new FormUrlEncodedContent([]));
            Assert.True(missingPost.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed);

            // 4. GET to unknown route under resolved tenant re-executes /not-found and returns 404.
            var missingGet = await client.GetAsync("/t/default/does-not-exist");
            if (missingGet.StatusCode != HttpStatusCode.NotFound)
            {
                await Task.Delay(350);
                using var errScope = app.Services.CreateScope();
                var errDb = errScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                var errLogs = await errDb.AppLogs.IgnoreQueryFilters().ToListAsync();
                Assert.Fail($"Expected 404, got {missingGet.StatusCode}. Logs: {string.Join(" | ", errLogs.Select(l => $"{l.Level}: {l.Message} :: {l.Exception}"))}");
            }

            // 4b. Unhandled exception on POST re-executes /Error cleanly without antiforgery crash.
            var throwPost = await client.PostAsync("/t/default/throw-post", new FormUrlEncodedContent([]));
            Assert.Equal(HttpStatusCode.InternalServerError, throwPost.StatusCode);

            // 5. Antiforgery cookie issued under /t/default has Path=/ so POST /Account/Logout accepts it.
            var tokenResp = await client.GetAsync("/t/default/token-test");
            Assert.Equal(HttpStatusCode.OK, tokenResp.StatusCode);
            Assert.True(tokenResp.Headers.TryGetValues("Set-Cookie", out var setCookies));
            var afCookie = setCookies.First(c => c.StartsWith(".AspNetCore.Antiforgery", StringComparison.Ordinal));
            Assert.Contains("path=/;", afCookie, StringComparison.OrdinalIgnoreCase);

            var cookiePair = afCookie.Split(';')[0];
            var json = await tokenResp.Content.ReadAsStringAsync();
            var requestToken = System.Text.Json.JsonDocument.Parse(json).RootElement.GetProperty("requestToken").GetString()!;

            var validLogoutReq = new HttpRequestMessage(HttpMethod.Post, "/Account/Logout");
            validLogoutReq.Headers.Add("Cookie", cookiePair);
            validLogoutReq.Content = new FormUrlEncodedContent([
                new KeyValuePair<string, string>("__RequestVerificationToken", requestToken),
                new KeyValuePair<string, string>("ReturnUrl", "/Account/Login")
            ]);
            var validLogoutResp = await client.SendAsync(validLogoutReq);
            Assert.Equal(HttpStatusCode.Redirect, validLogoutResp.StatusCode);
            Assert.Equal("/Account/Login", validLogoutResp.Headers.Location?.ToString());

            // Allow AppDbLoggerProvider background batch to flush and confirm warnings were logged with path context.
            await Task.Delay(450);
            using var verifyScope = app.Services.CreateScope();
            var verifyDb = verifyScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var logs = await verifyDb.AppLogs.IgnoreQueryFilters().ToListAsync();
            Assert.Contains(logs, l => l.Level == "Warning" && l.Endpoint != null && l.Endpoint.Contains("POST /Account/Logout"));
            Assert.Contains(logs, l => l.Level == "Warning" && l.Endpoint != null && l.Endpoint.Contains("POST /Account/Login"));
            Assert.Contains(logs, l => l.Level == "Error" && l.Endpoint != null && l.Endpoint.Contains("POST /t/default/throw-post"));
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }
}
