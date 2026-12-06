using DbAccessManager.Data;
using DbAccessManager.Security;
using DbAccessManager.Services;
using DbAccessManager.Services.Ai;
using DbAccessManager.Services.Providers;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace DbAccessManager.Tests.Fixtures;

public sealed class QueryWorkspaceTestHost : IAsyncDisposable
{
    public SqliteConnection Connection { get; }
    public IDbContextFactory<ApplicationDbContext> Factory { get; }
    public IConfiguration Configuration { get; }
    public MemoryCache Cache { get; }
    public CryptoService Crypto { get; }
    public TenantContext TenantCtx { get; }
    public TenantContextAccessor TenantAccessor { get; }
    public SettingsService Settings { get; }
    public AuditService Audit { get; }
    public SqlGate Gate { get; }
    public PermissionService Permissions { get; }
    public DatabaseProviderFactory Providers { get; }
    public UserStatusCache UserCache { get; }
    public DatabaseCache DbCache { get; }
    public MetadataService Metadata { get; }
    public DatabaseToolsService Tools { get; }
    public WorkspaceService Workspace { get; }
    public ExecutionService Execution { get; }
    public AiAssistantService AiAssistant { get; }
    public ToastService Toast { get; }
    public IServiceScopeFactory ScopeFactory { get; }
    public ServiceProvider RootServiceProvider { get; }

    private sealed class SimpleDbContextFactory(DbContextOptions<ApplicationDbContext> options)
        : IDbContextFactory<ApplicationDbContext>
    {
        public ApplicationDbContext CreateDbContext() => new(options);
        public Task<ApplicationDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new ApplicationDbContext(options));
    }

    public QueryWorkspaceTestHost()
    {
        Connection = new SqliteConnection("Data Source=:memory:");
        Connection.Open();

        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(Connection)
            .Options;

        using (var initDb = new ApplicationDbContext(options))
        {
            initDb.Database.EnsureCreated();
        }

        Factory = new SimpleDbContextFactory(options);
        Configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Encryption:Key"] = Convert.ToBase64String(new byte[32])
            })
            .Build();

        Cache = new MemoryCache(new MemoryCacheOptions());
        Crypto = new CryptoService(Configuration);
        TenantCtx = new TenantContext();
        TenantAccessor = new TenantContextAccessor { Current = TenantCtx };
        Settings = new SettingsService(Factory, Cache, TenantAccessor);
        Audit = new AuditService(Factory, NullLogger<AuditService>.Instance);
        Gate = new SqlGate(Cache);
        Permissions = new PermissionService(Factory, Cache);
        Providers = new DatabaseProviderFactory();
        UserCache = new UserStatusCache(Cache);
        DbCache = new DatabaseCache(Factory, Crypto, Cache);
        Metadata = new MetadataService(Factory, Crypto, Cache, Settings, Providers, DbCache);
        Tools = new DatabaseToolsService(Factory, Crypto, Providers, Permissions, Audit, DbCache);
        Workspace = new WorkspaceService(Factory);
        Toast = new ToastService();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHttpClient();
        services.AddMemoryCache();
        services.AddDataProtection();
        services.AddSingleton(Configuration);
        services.AddSingleton(Factory);
        services.AddScoped(_ => Factory.CreateDbContext());
        services.AddIdentityCore<ApplicationUser>()
            .AddRoles<IdentityRole>()
            .AddEntityFrameworkStores<ApplicationDbContext>();
        RootServiceProvider = services.BuildServiceProvider();
        ScopeFactory = RootServiceProvider.GetRequiredService<IServiceScopeFactory>();

        var httpFactory = RootServiceProvider.GetRequiredService<IHttpClientFactory>();
        AiAssistant = new AiAssistantService(
            httpFactory,
            Settings,
            Crypto,
            Metadata,
            Gate,
            Audit,
            NullLogger<AiAssistantService>.Instance);

        Execution = new ExecutionService(
            Factory,
            ScopeFactory,
            Gate,
            Permissions,
            Audit,
            Crypto,
            Settings,
            NullLogger<ExecutionService>.Instance,
            Providers,
            DbCache,
            UserCache,
            Metadata);
    }

    public async Task<ApplicationUser> SeedUserAsync(
        string userId,
        string email,
        string? roleName = null,
        bool isActive = true)
    {
        await using var db = await Factory.CreateDbContextAsync();
        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == userId);
        if (user is null)
        {
            user = new ApplicationUser
            {
                Id = userId,
                UserName = email,
                NormalizedUserName = email.ToUpperInvariant(),
                Email = email,
                NormalizedEmail = email.ToUpperInvariant(),
                EmailConfirmed = true,
                DisplayName = email,
                IsActive = isActive
            };
            db.Users.Add(user);
        }

        if (!string.IsNullOrWhiteSpace(roleName))
        {
            var role = await db.Roles.FirstOrDefaultAsync(r => r.Name == roleName);
            if (role is null)
            {
                role = new IdentityRole
                {
                    Id = Guid.NewGuid().ToString(),
                    Name = roleName,
                    NormalizedName = roleName.ToUpperInvariant()
                };
                db.Roles.Add(role);
            }

            if (!await db.UserRoles.AnyAsync(ur => ur.UserId == userId && ur.RoleId == role.Id))
            {
                db.UserRoles.Add(new IdentityUserRole<string> { UserId = userId, RoleId = role.Id });
            }
        }

        await db.SaveChangesAsync();
        UserCache.Invalidate(userId);
        return user;
    }

    public async Task<ManagedDatabase> RegisterDatabaseAsync(
        DatabaseEngine engine,
        string connectionString,
        string? name = null,
        string environment = "Development",
        int maxRows = 1000,
        int defaultTimeoutSeconds = 30,
        string? includedObjects = null,
        string? excludedObjects = null)
    {
        await using var db = await Factory.CreateDbContextAsync();
        var entity = new ManagedDatabase
        {
            Id = Guid.NewGuid(),
            Name = name ?? $"{engine}-TestDb",
            Environment = environment,
            Engine = engine,
            Description = $"Live {engine} container",
            EncryptedConnectionString = Crypto.Encrypt(connectionString),
            DefaultTimeoutSeconds = defaultTimeoutSeconds,
            MaxRows = maxRows,
            IsActive = true,
            IncludedObjects = includedObjects,
            ExcludedObjects = excludedObjects
        };
        db.ManagedDatabases.Add(entity);
        await db.SaveChangesAsync();
        DbCache.Invalidate(entity.Id);
        return entity;
    }

    public async Task GrantUserPermissionsAsync(
        string userId,
        Guid databaseId,
        params string[] permissionCodes)
    {
        await GrantScopedPermissionsAsync(userId, databaseId, null, null, permissionCodes);
    }

    public async Task GrantScopedPermissionsAsync(
        string userId,
        Guid databaseId,
        string? schema,
        string? objectName,
        params string[] permissionCodes)
    {
        await using var db = await Factory.CreateDbContextAsync();
        foreach (var code in permissionCodes)
        {
            db.PermissionGrants.Add(new PermissionGrant
            {
                UserId = userId,
                DatabaseId = databaseId,
                PermissionCode = code,
                Schema = schema,
                ObjectName = objectName,
                Effect = PermissionEffect.Allow
            });
        }
        await db.SaveChangesAsync();
        Permissions.Invalidate(userId, databaseId);
    }

    public async Task SetMaskingEnabledAsync(bool enabled)
    {
        await Settings.SetRawAsync(DataMaskingService.SettingsKeyEnabled, enabled ? "true" : "false");
        DataMaskingService.InvalidateCache();
    }

    public async ValueTask DisposeAsync()
    {
        await RootServiceProvider.DisposeAsync();
        await Connection.DisposeAsync();
        Cache.Dispose();
    }
}
