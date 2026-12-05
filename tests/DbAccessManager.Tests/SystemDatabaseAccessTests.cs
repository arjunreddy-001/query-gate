using DbAccessManager.Data;
using DbAccessManager.Security;
using DbAccessManager.Services;
using DbAccessManager.Services.Providers;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DbAccessManager.Tests;

public class SystemDatabaseAccessTests
{
    private const string InternalPgConn = "Host=localhost;Port=5432;Database=QueryGate;Username=postgres;Password=secret;";

    private sealed class StubHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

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
        public IDbContextFactory<ApplicationDbContext> Factory { get; }
        public IServiceScopeFactory ScopeFactory { get; }
        public CryptoService Crypto { get; }
        public SettingsService Settings { get; }
        public AuditService Audit { get; }
        public PermissionService Permissions { get; }
        public UserStatusCache UserCache { get; }
        public DatabaseCache DbCache { get; }
        public DatabaseAdminService DatabaseAdmin { get; }
        public AccessConfigurationService AccessConfig { get; }
        public ExecutionService Execution { get; }
        public RequestService Requests { get; }
        public Guid WorkspaceAId { get; }
        public Guid WorkspaceBId { get; }

        public Harness()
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
            var tenantAccessor = new TenantContextAccessor { Current = TenantCtx };
            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Encryption:Key"] = Convert.ToBase64String(new byte[32]),
                    ["ConnectionStrings:DefaultConnection"] = InternalPgConn
                })
                .Build();

            Crypto = new CryptoService(config);
            Settings = new SettingsService(Factory, memCache, tenantAccessor);
            Audit = new AuditService(Factory, NullLogger<AuditService>.Instance);
            Permissions = new PermissionService(Factory, memCache);
            UserCache = new UserStatusCache(memCache);
            DbCache = new DatabaseCache(Factory, Crypto, memCache);

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton(Factory);
            services.AddScoped(_ => Factory.CreateDbContext());
            services.AddIdentityCore<ApplicationUser>(o =>
            {
                o.Password.RequiredLength = 12;
                o.Password.RequireDigit = true;
                o.Password.RequireLowercase = true;
                o.Password.RequireUppercase = true;
                o.Password.RequireNonAlphanumeric = true;
            })
                .AddRoles<IdentityRole>()
                .AddEntityFrameworkStores<ApplicationDbContext>();
            var provider = services.BuildServiceProvider();
            ScopeFactory = provider.GetRequiredService<IServiceScopeFactory>();

            var providers = new DatabaseProviderFactory();
            var gate = new SqlGate(memCache);
            var webhooks = new WebhookService(Factory, new StubHttpClientFactory(), NullLogger<WebhookService>.Instance);
            var notifications = new NotificationService(Factory, config, Settings, Crypto, webhooks, NullLogger<NotificationService>.Instance);

            Execution = new ExecutionService(Factory, ScopeFactory, gate, Permissions, Audit, Crypto, Settings, NullLogger<ExecutionService>.Instance, providers, DbCache, UserCache);
            DatabaseAdmin = new DatabaseAdminService(Factory, Crypto, Audit, providers, DbCache, Permissions, config);
            AccessConfig = new AccessConfigurationService(Factory, ScopeFactory, Audit, null, null, Permissions, memCache);
            Requests = new RequestService(Factory, Settings, notifications, Audit, Execution, Permissions);

            using var scope = ScopeFactory.CreateScope();
            var roleMgr = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>();
            foreach (var r in new[] { Roles.SuperAdmin, Roles.Admin, Roles.Developer, Roles.Tester, Roles.Auditor })
            {
                roleMgr.CreateAsync(new IdentityRole(r)).GetAwaiter().GetResult();
            }

            using var db = Factory.CreateDbContext();
            var tA = new Tenant { Name = "Workspace A", Slug = "workspace-a", IsActive = true };
            var tB = new Tenant { Name = "Workspace B", Slug = "workspace-b", IsActive = true };
            db.Tenants.AddRange(tA, tB);
            db.SaveChanges();
            WorkspaceAId = tA.Id;
            WorkspaceBId = tB.Id;

            db.DatabaseEnvironments.Add(new DatabaseEnvironment { TenantId = WorkspaceAId, Name = "Production" });
            db.ManagedDatabases.Add(new ManagedDatabase
            {
                Id = WellKnownDatabases.QueryGate,
                TenantId = WellKnownTenants.Platform,
                Name = WellKnownDatabases.QueryGateName,
                Environment = WellKnownDatabases.QueryGateEnvironment,
                Engine = DatabaseEngine.PostgreSql,
                Description = WellKnownDatabases.QueryGateDescription,
                EncryptedConnectionString = Crypto.Encrypt(InternalPgConn),
                DefaultTimeoutSeconds = 30,
                MaxRows = 1000,
                IsActive = true,
                IsSystemDatabase = true
            });
            db.SaveChanges();

            TenantCtx.SetTenant(WorkspaceAId, tA.Slug, tA.Name);
        }

        public async Task<ApplicationUser> CreateUserAsync(string id, string email, Guid? memberTenantId, params string[] roles)
        {
            using var scope = ScopeFactory.CreateScope();
            var userMgr = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var user = new ApplicationUser
            {
                Id = id,
                UserName = email,
                Email = email,
                EmailConfirmed = true,
                DisplayName = email,
                IsActive = true
            };
            var res = await userMgr.CreateAsync(user, "ValidPass!1234");
            Assert.True(res.Succeeded, string.Join(", ", res.Errors.Select(e => e.Description)));
            foreach (var role in roles)
            {
                await userMgr.AddToRoleAsync(user, role);
            }

            if (memberTenantId.HasValue)
            {
                await using var db = await Factory.CreateDbContextAsync();
                db.UserTenantMemberships.Add(new UserTenantMembership
                {
                    UserId = user.Id,
                    TenantId = memberTenantId.Value,
                    Role = roles.FirstOrDefault(r => r != Roles.SuperAdmin) ?? Roles.Developer
                });
                await db.SaveChangesAsync();
            }

            return user;
        }

        public async ValueTask DisposeAsync() => await Connection.DisposeAsync();
    }

    [Fact]
    public async Task SuperAdmin_HasReadOnlyAccessByDefault_AcrossWorkspaces()
    {
        await using var h = new Harness();
        var super = await h.CreateUserAsync("super-1", "super@qg.test", null, Roles.SuperAdmin);
        var admin = await h.CreateUserAsync("admin-1", "admin@qg.test", h.WorkspaceAId, Roles.Admin);
        var dev = await h.CreateUserAsync("dev-1", "dev@qg.test", h.WorkspaceAId, Roles.Developer);

        // SuperAdmin sees Query Gate in Workspace A and Workspace B
        var superDbsA = await h.Permissions.GetAccessibleDatabasesAsync(super.Id);
        Assert.Contains(superDbsA, d => d.Id == WellKnownDatabases.QueryGate);

        h.TenantCtx.SetTenant(h.WorkspaceBId, "workspace-b", "Workspace B");
        var superDbsB = await h.Permissions.GetAccessibleDatabasesAsync(super.Id);
        Assert.Contains(superDbsB, d => d.Id == WellKnownDatabases.QueryGate);

        // Effective permissions for SuperAdmin: only SELECT, VIEW_DEFINITION, EXPORT
        var effective = await h.Permissions.GetEffectiveAsync(super.Id, WellKnownDatabases.QueryGate);
        foreach (var perm in effective)
        {
            var expected = Perm.IsAllowedOnSystemDatabase(perm.PermissionCode);
            Assert.Equal(expected, perm.IsAllowed);
        }

        // Non-SuperAdmins (including workspace Admin) do NOT have default access
        h.TenantCtx.SetTenant(h.WorkspaceAId, "workspace-a", "Workspace A");
        Assert.DoesNotContain(await h.Permissions.GetAccessibleDatabasesAsync(admin.Id), d => d.Id == WellKnownDatabases.QueryGate);
        Assert.DoesNotContain(await h.Permissions.GetAccessibleDatabasesAsync(dev.Id), d => d.Id == WellKnownDatabases.QueryGate);
    }

    [Fact]
    public async Task SaveGrants_EnforcesSuperAdminAndReadOnlyPermissions()
    {
        await using var h = new Harness();
        var super = await h.CreateUserAsync("super-1", "super@qg.test", null, Roles.SuperAdmin);
        var admin = await h.CreateUserAsync("admin-1", "admin@qg.test", h.WorkspaceAId, Roles.Admin);
        var dev = await h.CreateUserAsync("dev-1", "dev@qg.test", h.WorkspaceAId, Roles.Developer);

        var adminActor = new Actor(admin.Id, admin.Email!, "127.0.0.1", "Test", h.WorkspaceAId);
        var superActor = new Actor(super.Id, super.Email!, "127.0.0.1", "Test", h.WorkspaceAId);

        // Workspace Admin cannot grant any permission on Query Gate's own database
        var nonSuperAttempt = await h.AccessConfig.SaveGrantsAsync(
            adminActor, WellKnownDatabases.QueryGate, null, dev.Id,
            [Perm.Select], [], PermissionEffect.Allow);
        Assert.False(nonSuperAttempt.Ok);
        Assert.Contains("Only SuperAdmins", nonSuperAttempt.Error);

        // SuperAdmin cannot grant write, DDL, execute, unmask, or SYSPROC permissions
        foreach (var badPerm in new[] { Perm.Insert, Perm.Update, Perm.Delete, Perm.Create, Perm.Alter, Perm.Drop, Perm.Truncate, Perm.Execute, Perm.Unmask, Perm.DynamicSql, "SYSPROC:xp_readerrorlog" })
        {
            var writeAttempt = await h.AccessConfig.SaveGrantsAsync(
                superActor, WellKnownDatabases.QueryGate, null, dev.Id,
                [Perm.Select, badPerm], [], PermissionEffect.Allow);
            Assert.False(writeAttempt.Ok, $"Expected failure when granting {badPerm}");
            Assert.Contains("read-only", writeAttempt.Error, StringComparison.OrdinalIgnoreCase);
        }

        // GrantUserAccessAsync also returns clean error message when attempting write permissions
        var bulkAttempt = await h.AccessConfig.GrantUserAccessAsync(
            superActor, dev.Id, [WellKnownDatabases.QueryGate], [Perm.Select, Perm.Insert]);
        Assert.False(bulkAttempt.Ok);
        Assert.Contains("read-only", bulkAttempt.Error, StringComparison.OrdinalIgnoreCase);

        // SuperAdmin CAN grant SELECT, VIEW_DEFINITION, EXPORT in Workspace A
        var okGrant = await h.AccessConfig.SaveGrantsAsync(
            superActor, WellKnownDatabases.QueryGate, null, dev.Id,
            [Perm.Select, Perm.ViewDefinition, Perm.Export], [], PermissionEffect.Allow);
        Assert.True(okGrant.Ok, okGrant.Error);

        // Dev now has access in Workspace A, but NOT in Workspace B
        Assert.True(await h.Permissions.HasAsync(dev.Id, WellKnownDatabases.QueryGate, Perm.Select));
        Assert.True(await h.Permissions.HasAsync(dev.Id, WellKnownDatabases.QueryGate, Perm.ViewDefinition));
        Assert.True(await h.Permissions.HasAsync(dev.Id, WellKnownDatabases.QueryGate, Perm.Export));
        Assert.False(await h.Permissions.HasAsync(dev.Id, WellKnownDatabases.QueryGate, Perm.Insert));

        h.TenantCtx.SetTenant(h.WorkspaceBId, "workspace-b", "Workspace B");
        Assert.False(await h.Permissions.HasAsync(dev.Id, WellKnownDatabases.QueryGate, Perm.Select));
    }

    [Fact]
    public async Task PermissionService_StripsDisallowedGrantsInsertedDirectly()
    {
        await using var h = new Harness();
        var dev = await h.CreateUserAsync("dev-1", "dev@qg.test", h.WorkspaceAId, Roles.Developer);

        await using (var db = await h.Factory.CreateDbContextAsync())
        {
            db.PermissionGrants.Add(new PermissionGrant
            {
                TenantId = h.WorkspaceAId,
                DatabaseId = WellKnownDatabases.QueryGate,
                UserId = dev.Id,
                PermissionCode = Perm.Insert,
                Effect = PermissionEffect.Allow
            });
            await db.SaveChangesAsync();
        }

        Assert.False(await h.Permissions.HasAsync(dev.Id, WellKnownDatabases.QueryGate, Perm.Insert));
        Assert.DoesNotContain(await h.Permissions.GetAccessibleDatabasesAsync(dev.Id), d => d.Id == WellKnownDatabases.QueryGate);
    }

    [Fact]
    public async Task DatabaseAdminService_BlocksModifyingOrDuplicateRegisteringSystemDatabase()
    {
        await using var h = new Harness();
        var super = await h.CreateUserAsync("super-1", "super@qg.test", null, Roles.SuperAdmin);
        var superActor = new Actor(super.Id, super.Email!, "127.0.0.1", "Test", h.WorkspaceAId);

        var updateRes = await h.DatabaseAdmin.UpdateAsync(
            superActor, WellKnownDatabases.QueryGate, "Renamed", "Production", "Changed", null, 60, 500, false);
        Assert.False(updateRes.Ok);
        Assert.Contains("cannot be modified", updateRes.Error, StringComparison.OrdinalIgnoreCase);

        var dbRulesRes = await h.DatabaseAdmin.UpdateDatabaseObjectRulesAsync(
            superActor, WellKnownDatabases.QueryGate, "*", "public.AuditLogs");
        Assert.False(dbRulesRes.Ok);
        Assert.Contains("cannot be modified", dbRulesRes.Error, StringComparison.OrdinalIgnoreCase);

        await using var db = await h.Factory.CreateDbContextAsync();
        var devRole = await db.Roles.FirstAsync(r => r.Name == Roles.Developer);

        var roleRuleSaveRes = await h.DatabaseAdmin.SaveRoleScopeRuleAsync(
            superActor, WellKnownDatabases.QueryGate, devRole.Id, "*", "public.AuditLogs");
        Assert.False(roleRuleSaveRes.Ok);
        Assert.Contains("cannot be modified", roleRuleSaveRes.Error, StringComparison.OrdinalIgnoreCase);

        var roleRuleDelRes = await h.DatabaseAdmin.DeleteRoleScopeRuleAsync(
            superActor, WellKnownDatabases.QueryGate, devRole.Id);
        Assert.False(roleRuleDelRes.Ok);
        Assert.Contains("cannot be modified", roleRuleDelRes.Error, StringComparison.OrdinalIgnoreCase);

        var sysEnvReg = await h.DatabaseAdmin.RegisterAsync(
            superActor, "FakeSystem", WellKnownDatabases.QueryGateEnvironment, null,
            "Host=other;Port=5432;Database=Other;Username=postgres;Password=secret;", 30, 1000, DatabaseEngine.PostgreSql);
        Assert.False(sysEnvReg.Ok);
        Assert.Contains("System", sysEnvReg.Error);

        var dupInternalReg = await h.DatabaseAdmin.RegisterAsync(
            superActor, "DuplicateInternal", "Production", null,
            "Host=127.0.0.1;Port=5432;Database=QueryGate;Username=postgres;Password=secret;", 30, 1000, DatabaseEngine.PostgreSql);
        Assert.False(dupInternalReg.Ok);
        Assert.Contains("built in", dupInternalReg.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ExecutionService_BlocksAllWritesDdlAndScriptsOnSystemDatabase()
    {
        await using var h = new Harness();
        var super = await h.CreateUserAsync("super-1", "super@qg.test", null, Roles.SuperAdmin);
        var superActor = new Actor(super.Id, super.Email!, "127.0.0.1", "Test", h.WorkspaceAId);

        var mutatingQueries = new[]
        {
            "INSERT INTO \"AspNetRoles\" (\"Id\", \"Name\") VALUES ('x', 'Hacker');",
            "UPDATE \"AspNetUsers\" SET \"IsActive\" = false WHERE \"Id\" = '1';",
            "DELETE FROM \"AuditLogs\" WHERE \"Id\" = 1;",
            "CREATE TABLE temp_hack (id int);",
            "DROP TABLE \"AuditLogs\";",
            "TRUNCATE TABLE \"AppLogs\";",
            "CALL some_proc();",
            "SET default_transaction_read_only = off;"
        };

        foreach (var sql in mutatingQueries)
        {
            var res = await h.Execution.ExecuteAsync(superActor, new ExecutionOptions
            {
                DatabaseId = WellKnownDatabases.QueryGate,
                SqlText = sql,
                DryRun = true,
                ApprovedScript = true,
                ConfirmUnfilteredWrites = true
            });
            Assert.Equal("Denied", res.Outcome);
            Assert.Contains("read-only", res.Error ?? "", StringComparison.OrdinalIgnoreCase);
        }

        var planRes = await h.Execution.GetEstimatedPlanAsync(superActor, WellKnownDatabases.QueryGate, "DELETE FROM \"AuditLogs\" WHERE \"Id\" = 1;");
        Assert.Equal("Denied", planRes.Outcome);

        var impactRes = await h.Execution.AssessImpactAsync(superActor, new ExecutionOptions
        {
            DatabaseId = WellKnownDatabases.QueryGate,
            SqlText = "DELETE FROM \"AuditLogs\" WHERE \"Id\" = 1;"
        });
        Assert.Contains("read-only", impactRes.Error ?? "", StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RequestService_EnforcesReadOnlyAndSuperAdminApproval()
    {
        await using var h = new Harness();
        var super = await h.CreateUserAsync("super-1", "super@qg.test", null, Roles.SuperAdmin);
        var admin = await h.CreateUserAsync("admin-1", "admin@qg.test", h.WorkspaceAId, Roles.Admin);
        var dev = await h.CreateUserAsync("dev-1", "dev@qg.test", h.WorkspaceAId, Roles.Developer);

        var devActor = new Actor(dev.Id, dev.Email!, "127.0.0.1", "Test", h.WorkspaceAId);
        var adminActor = new Actor(admin.Id, admin.Email!, "127.0.0.1", "Test", h.WorkspaceAId);
        var superActor = new Actor(super.Id, super.Email!, "127.0.0.1", "Test", h.WorkspaceAId);

        // Cannot request write permission on Query Gate
        var writeReq = await h.Requests.SubmitAccessAsync(devActor, WellKnownDatabases.QueryGate, [Perm.Select, Perm.Update], "Need update", null, 24, false);
        Assert.False(writeReq.Ok);
        Assert.Contains("read-only", writeReq.Error, StringComparison.OrdinalIgnoreCase);

        // Cannot submit script request for Query Gate
        var scriptReq = await h.Requests.SubmitScriptAsync(devActor, WellKnownDatabases.QueryGate, "Fix data", "UPDATE \"AuditLogs\" SET \"Outcome\"='Success';", "Need fix", new SqlGate());
        Assert.False(scriptReq.Ok);
        Assert.Contains("read-only", scriptReq.Error, StringComparison.OrdinalIgnoreCase);

        // Can request SELECT/VIEW_DEFINITION/EXPORT
        var readReq = await h.Requests.SubmitAccessAsync(devActor, WellKnownDatabases.QueryGate, [Perm.Select, Perm.ViewDefinition, Perm.Export], "Transparency audit", null, 24, false);
        Assert.True(readReq.Ok, readReq.Error);
        var reqId = Guid.Parse(readReq.Value!);

        // Workspace Admin cannot approve access to Query Gate
        var adminApprove = await h.Requests.ReviewAccessAsync(adminActor, reqId, true, "OK", 24);
        Assert.False(adminApprove.Ok);
        Assert.Contains("SuperAdmins", adminApprove.Error);

        // SuperAdmin CAN approve access to Query Gate
        var superApprove = await h.Requests.ReviewAccessAsync(superActor, reqId, true, "Approved for audit", 24);
        Assert.True(superApprove.Ok, superApprove.Error);
        Assert.True(await h.Permissions.HasAsync(dev.Id, WellKnownDatabases.QueryGate, Perm.Select));
        Assert.True(await h.Permissions.HasAsync(dev.Id, WellKnownDatabases.QueryGate, Perm.ViewDefinition));
        Assert.True(await h.Permissions.HasAsync(dev.Id, WellKnownDatabases.QueryGate, Perm.Export));
    }
}
