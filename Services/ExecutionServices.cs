using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using DbAccessManager.Data;
using DbAccessManager.Security;
using DbAccessManager.Services.Email;
using DbAccessManager.Services.Providers;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace DbAccessManager.Services;

public sealed class PermissionService(
    IDbContextFactory<ApplicationDbContext> factory,
    IMemoryCache? cache = null)
{
    private readonly PermissionResolver _resolver = new();
    private readonly ConcurrentDictionary<string, byte> _trackedKeys = new();
    private readonly ConcurrentDictionary<string, byte> _trackedRoleKeys = new();
    private readonly ConcurrentDictionary<string, byte> _trackedScopeKeys = new();

    private sealed record CachedUserRoles(List<string> RoleIds, Dictionary<string, string> RoleNames);

    public async Task<(IReadOnlyList<string> RoleIds, IReadOnlyDictionary<string, string> RoleNames)> GetUserRolesAsync(
        ApplicationDbContext db, string userId)
    {
        var cacheKey = $"perm:userroles:{userId}";
        if (cache != null && cache.TryGetValue(cacheKey, out CachedUserRoles? cached) && cached != null)
        {
            return (cached.RoleIds, cached.RoleNames);
        }

        var roleIds = await db.UserRoles.Where(r => r.UserId == userId).Select(r => r.RoleId).ToListAsync();
        var roleNames = roleIds.Count == 0
            ? new Dictionary<string, string>()
            : await db.Roles.Where(r => roleIds.Contains(r.Id)).ToDictionaryAsync(r => r.Id, r => r.Name ?? "");

        if (cache != null)
        {
            var opts = new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(10) }
                .RegisterPostEvictionCallback((k, _, _, _) => _trackedRoleKeys.TryRemove(k.ToString()!, out _));
            cache.Set(cacheKey, new CachedUserRoles(roleIds, roleNames), opts);
            _trackedRoleKeys.TryAdd(cacheKey, 0);
        }

        return (roleIds, roleNames);
    }

    public async Task<List<DatabaseRoleScopeRule>> GetRoleScopeRulesAsync(
        ApplicationDbContext db, Guid databaseId, IReadOnlyCollection<string> roleIds)
    {
        if (roleIds.Count == 0) return [];

        var tenantId = db.CurrentTenantId ?? Guid.Empty;
        var cacheKey = $"perm:scopes:{tenantId}:{databaseId}";
        List<DatabaseRoleScopeRule>? allForDb;
        if (cache == null || !cache.TryGetValue(cacheKey, out allForDb) || allForDb == null)
        {
            allForDb = await db.DatabaseRoleScopeRules.AsNoTracking()
                .Where(r => r.DatabaseId == databaseId)
                .ToListAsync();

            if (cache != null)
            {
                var opts = new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(10) }
                    .RegisterPostEvictionCallback((k, _, _, _) => _trackedScopeKeys.TryRemove(k.ToString()!, out _));
                cache.Set(cacheKey, allForDb, opts);
                _trackedScopeKeys.TryAdd(cacheKey, 0);
            }
        }

        if (allForDb.Count == 0) return [];
        var roleSet = roleIds as HashSet<string> ?? new HashSet<string>(roleIds, StringComparer.Ordinal);
        return allForDb.Where(r => roleSet.Contains(r.RoleId)).ToList();
    }

    public async Task<List<PermissionRule>> GetRulesAsync(ApplicationDbContext db, string userId, Guid databaseId)
    {
        var tenantId = db.CurrentTenantId ?? Guid.Empty;
        var cacheKey = $"perm:rules:{tenantId}:{userId}:{databaseId}";
        if (cache != null && cache.TryGetValue(cacheKey, out List<PermissionRule>? cached) && cached != null)
        {
            return cached;
        }

        var (roleIds, roleNames) = await GetUserRolesAsync(db, userId);
        var database = await db.ManagedDatabases.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(d => d.Id == databaseId);
        if (database is not null && !database.IsSystemDatabase && db.CurrentTenantId is Guid activeTid && activeTid != Guid.Empty && database.TenantId != activeTid)
        {
            return [];
        }

        var grants = await db.PermissionGrants.AsNoTracking()
            .Where(g => g.DatabaseId == databaseId && (g.UserId == userId || (g.RoleId != null && roleIds.Contains(g.RoleId))))
            .ToListAsync();
        var roleScopeRules = await GetRoleScopeRulesAsync(db, databaseId, roleIds);

        var rules = BuildRules(database?.ExcludedObjects, database?.IsSystemDatabase == true, grants, roleScopeRules, roleNames);

        if (cache != null)
        {
            var opts = new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(10) }
                .RegisterPostEvictionCallback((k, _, _, _) => _trackedKeys.TryRemove(k.ToString()!, out _));
            cache.Set(cacheKey, rules, opts);
            _trackedKeys.TryAdd(cacheKey, 0);
        }

        return rules;
    }

    private static List<PermissionRule> BuildRules(
        string? databaseExcludedObjects,
        bool isSystemDatabase,
        IEnumerable<PermissionGrant> grants,
        IEnumerable<DatabaseRoleScopeRule> roleScopeRules,
        IReadOnlyDictionary<string, string> roleNames)
    {
        var filteredGrants = isSystemDatabase
            ? grants.Where(g => g.Effect == PermissionEffect.Deny || Perm.IsAllowedOnSystemDatabase(g.PermissionCode))
            : grants;

        var rules = filteredGrants.Select(g => new PermissionRule(
            g.PermissionCode, g.UserId != null, g.Effect == PermissionEffect.Allow,
            g.RoleId is null ? null : roleNames.GetValueOrDefault(g.RoleId), g.StartsAt, g.EndsAt,
            g.Schema, g.ObjectName)).ToList();

        if (isSystemDatabase && roleNames.Values.Any(r => string.Equals(r, Roles.SuperAdmin, StringComparison.OrdinalIgnoreCase)))
        {
            foreach (var code in Perm.SystemDatabaseAllowedCatalog)
            {
                rules.Add(new PermissionRule(code, IsUserRule: false, IsAllowed: true, RoleName: Roles.SuperAdmin));
            }
        }

        // 1. Role-level exclusion rules on this database
        foreach (var rsr in roleScopeRules)
        {
            if (!string.IsNullOrWhiteSpace(rsr.ExcludedObjects))
            {
                var rName = roleNames.GetValueOrDefault(rsr.RoleId);
                foreach (var exc in ObjectScope.ParseList(rsr.ExcludedObjects))
                {
                    var (s, o) = ObjectScope.Parse(exc);
                    foreach (var code in Perm.Catalog)
                    {
                        rules.Add(new PermissionRule(code, false, false, rName, Schema: s, ObjectName: o));
                    }
                }
            }
        }

        // 2. Database-level exclusion rules (override deny across all roles and users)
        if (!string.IsNullOrWhiteSpace(databaseExcludedObjects))
        {
            foreach (var exc in ObjectScope.ParseList(databaseExcludedObjects))
            {
                var (s, o) = ObjectScope.Parse(exc);
                foreach (var code in Perm.Catalog)
                {
                    rules.Add(new PermissionRule(code, true, false, "DatabasePolicy", Schema: s, ObjectName: o));
                }
            }
        }

        return rules;
    }

    public void Invalidate(string? userId = null, Guid? databaseId = null, Guid? tenantId = null)
    {
        if (cache == null) return;
        var prefix = tenantId.HasValue ? $"perm:rules:{tenantId.Value}:" : "perm:rules:";
        foreach (var k in _trackedKeys.Keys.ToList())
        {
            if (!k.StartsWith(prefix, StringComparison.Ordinal)) continue;
            var parts = k.Split(':');
            if (parts.Length >= 5)
            {
                var kUser = parts[3];
                var kDb = parts[4];

                var matchUser = userId == null || string.Equals(kUser, userId, StringComparison.OrdinalIgnoreCase);
                var matchDb = databaseId == null || string.Equals(kDb, databaseId.ToString(), StringComparison.OrdinalIgnoreCase);

                if (matchUser && matchDb)
                {
                    cache.Remove(k);
                    _trackedKeys.TryRemove(k, out _);
                }
            }
        }

        if (databaseId == null && tenantId == null)
        {
            foreach (var k in _trackedRoleKeys.Keys.ToList())
            {
                var kUser = k["perm:userroles:".Length..];
                if (userId == null || string.Equals(kUser, userId, StringComparison.OrdinalIgnoreCase))
                {
                    cache.Remove(k);
                    _trackedRoleKeys.TryRemove(k, out _);
                }
            }
        }

        if (userId == null)
        {
            var scopePrefix = tenantId.HasValue ? $"perm:scopes:{tenantId.Value}:" : "perm:scopes:";
            foreach (var k in _trackedScopeKeys.Keys.ToList())
            {
                if (!k.StartsWith(scopePrefix, StringComparison.Ordinal)) continue;
                var parts = k.Split(':');
                if (parts.Length >= 4)
                {
                    var kDb = parts[3];
                    if (databaseId == null || string.Equals(kDb, databaseId.ToString(), StringComparison.OrdinalIgnoreCase))
                    {
                        cache.Remove(k);
                        _trackedScopeKeys.TryRemove(k, out _);
                    }
                }
            }
        }
    }

    public async Task<List<EffectivePermission>> GetEffectiveAsync(string userId, Guid databaseId)
    {
        await using var db = await factory.CreateDbContextAsync();
        var rules = await GetRulesAsync(db, userId, databaseId);
        var now = DateTimeOffset.UtcNow;
        var codes = Perm.Catalog.Concat(rules.Select(r => r.PermissionCode).Where(c => c.StartsWith(Perm.SysProcPrefix, StringComparison.OrdinalIgnoreCase)))
            .Distinct(StringComparer.OrdinalIgnoreCase);
        return codes.Select(c => _resolver.Resolve(c, rules, now)).ToList();
    }

    public async Task<bool> HasAsync(string userId, Guid databaseId, string code)
    {
        await using var db = await factory.CreateDbContextAsync();
        var rules = await GetRulesAsync(db, userId, databaseId);
        return _resolver.Resolve(code, rules, DateTimeOffset.UtcNow).IsAllowed;
    }

    public async Task<List<ManagedDatabase>> GetAccessibleDatabasesAsync(string userId, bool includeDisabled = false)
    {
        await using var db = await factory.CreateDbContextAsync();
        var tenantDbs = await db.ManagedDatabases.AsNoTracking().ToListAsync();
        var systemDbs = await db.ManagedDatabases.IgnoreQueryFilters().AsNoTracking().Where(d => d.IsSystemDatabase).ToListAsync();
        var all = tenantDbs
            .Concat(systemDbs)
            .GroupBy(d => d.Id)
            .Select(g => g.First())
            .OrderBy(d => d.Name)
            .ToList();
        var candidates = includeDisabled ? all : all.Where(d => d.IsActive).ToList();
        if (candidates.Count == 0) return [];

        var tenantId = db.CurrentTenantId ?? Guid.Empty;
        var rulesByDb = new Dictionary<Guid, List<PermissionRule>>(candidates.Count);
        var missingIds = new List<Guid>();

        foreach (var d in candidates)
        {
            var cacheKey = $"perm:rules:{tenantId}:{userId}:{d.Id}";
            if (cache != null && cache.TryGetValue(cacheKey, out List<PermissionRule>? cached) && cached != null)
            {
                rulesByDb[d.Id] = cached;
            }
            else
            {
                missingIds.Add(d.Id);
            }
        }

        if (missingIds.Count > 0)
        {
            var (roleIds, roleNames) = await GetUserRolesAsync(db, userId);
            var grants = await db.PermissionGrants.AsNoTracking()
                .Where(g => missingIds.Contains(g.DatabaseId) && (g.UserId == userId || (g.RoleId != null && roleIds.Contains(g.RoleId))))
                .ToListAsync();
            var roleScopeRules = roleIds.Count == 0
                ? []
                : await db.DatabaseRoleScopeRules.AsNoTracking()
                    .Where(r => missingIds.Contains(r.DatabaseId) && roleIds.Contains(r.RoleId))
                    .ToListAsync();

            var grantsByDb = grants.GroupBy(g => g.DatabaseId).ToDictionary(g => g.Key, g => g.ToList());
            var scopesByDb = roleScopeRules.GroupBy(r => r.DatabaseId).ToDictionary(g => g.Key, g => g.ToList());

            foreach (var d in candidates.Where(c => !rulesByDb.ContainsKey(c.Id)))
            {
                var dbGrants = grantsByDb.GetValueOrDefault(d.Id) ?? [];
                var dbScopes = scopesByDb.GetValueOrDefault(d.Id) ?? [];
                var rules = BuildRules(d.ExcludedObjects, d.IsSystemDatabase, dbGrants, dbScopes, roleNames);
                rulesByDb[d.Id] = rules;

                if (cache != null)
                {
                    var cacheKey = $"perm:rules:{tenantId}:{userId}:{d.Id}";
                    cache.Set(cacheKey, rules, TimeSpan.FromMinutes(10));
                    _trackedKeys.TryAdd(cacheKey, 0);
                }
            }
        }

        var now = DateTimeOffset.UtcNow;
        var result = new List<ManagedDatabase>();
        foreach (var d in candidates)
        {
            if (rulesByDb.TryGetValue(d.Id, out var rules) &&
                Perm.Catalog.Any(c => _resolver.Resolve(c, rules, now).IsAllowed))
            {
                result.Add(d);
            }
        }
        return result;
    }

    public bool Resolve(string code, IEnumerable<PermissionRule> rules) => _resolver.Resolve(code, rules, DateTimeOffset.UtcNow).IsAllowed;

    public bool ResolveObject(string code, string? schema, string objectName, IEnumerable<PermissionRule> rules) =>
        _resolver.ResolveObject(code, schema, objectName, rules, DateTimeOffset.UtcNow).IsAllowed;
}

public sealed class ResultSetDto
{
    public List<string> Columns { get; set; } = [];
    public List<object?[]> Rows { get; set; } = [];
    public bool Truncated { get; set; }
    public bool IsMasked { get; set; }
    public List<string> MaskedColumns { get; set; } = [];
}

public sealed class ExecutionResult
{
    public Guid RunId { get; set; }
    public string Outcome { get; set; } = "Success";
    public List<ResultSetDto> ResultSets { get; } = [];
    public List<string> Messages { get; } = [];
    public string? Error { get; set; }
    public int? ErrorLine { get; set; }
    public List<string> Denials { get; } = [];
    public List<string> UnfilteredWrites { get; } = [];
    public long DurationMs { get; set; }
    public long RowsAffected { get; set; }
    public long RowsReturned { get; set; }
    public long AuditId { get; set; }
    public bool IsMasked { get; set; }
    public List<string> MaskedColumns { get; } = [];
    public ExecutionPlanDto? ExecutionPlan { get; set; }
    public bool Ok => Outcome == "Success";
}

public sealed class ImpactAssessmentResult
{
    public bool HasImpact { get; set; }
    public long TotalRowsAffected { get; set; }
    public List<ImpactItem> Items { get; set; } = [];
    public List<string> Warnings { get; set; } = [];
    public string? Error { get; set; }
    public long DurationMs { get; set; }
    public string DatabaseName { get; set; } = "";
    public string Environment { get; set; } = "";
    public bool IsProduction { get; set; }
}

public sealed class ImpactItem
{
    public string StatementType { get; set; } = "";
    public string? TargetObject { get; set; }
    public long? RowsAffected { get; set; }
    public long? ExistingRowCount { get; set; }
    public string Summary { get; set; } = "";
    public string Severity { get; set; } = "warn";
}

public sealed class ExecutionOptions
{
    public string SqlText { get; init; } = "";
    public Guid DatabaseId { get; init; }
    public int? TimeoutSeconds { get; init; }
    public bool DryRun { get; init; }
    public bool ConfirmUnfilteredWrites { get; init; }
    public string Executor { get; init; } = "User";
    public Guid? LinkedRequestId { get; init; }
    public bool ApprovedScript { get; init; }
    public bool Export { get; init; }
    public Guid? RunId { get; init; }
    public Dictionary<string, object?> Parameters { get; init; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class ExecutionService(
    IDbContextFactory<ApplicationDbContext> factory,
    IServiceScopeFactory scopes,
    SqlGate gate,
    PermissionService permissions,
    AuditService audit,
    CryptoService crypto,
    SettingsService settings,
    ILogger<ExecutionService> logger,
    DatabaseProviderFactory providers,
    IDatabaseCache? databaseCache = null,
    IUserStatusCache? userStatusCache = null,
    MetadataService? metadata = null,
    NotificationService? notifications = null)
{
    private sealed class BatchExecutionTracker
    {
        public string? SqlText { get; set; }
        public int LineOffset { get; set; }
    }
    private readonly ConcurrentDictionary<Guid, (string UserId, Guid DatabaseId, CancellationTokenSource Cts)> _running = new();
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _userSlots = new();
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _dbSlots = new();
    private readonly ConcurrentDictionary<string, int> _historyWriteCounts = new();

    public int GetInFlightQueryCount(Guid databaseId) => _running.Values.Count(r => r.DatabaseId == databaseId);


    public async Task<OpResult> AuthorizeExportAsync(Actor actor, Guid databaseId, long rows, string sql, string format = "Csv", string? databaseName = null)
    {
        var action = $"Export{format}";
        if (string.IsNullOrWhiteSpace(databaseName) && databaseId != Guid.Empty)
        {
            try
            {
                await using var db = await factory.CreateDbContextAsync();
                databaseName = await db.ManagedDatabases.IgnoreQueryFilters().Where(d => d.Id == databaseId).Select(d => d.Name).FirstOrDefaultAsync();
            }
            catch
            {
                // Non-critical database name lookup
            }
        }

        if (!await permissions.HasAsync(actor.UserId, databaseId, Perm.Export))
        {
            await audit.TryWriteAsync(actor, "Export", action, "Denied", "Missing permission: EXPORT", databaseId, databaseName);
            return OpResult.Fail("You do not have the EXPORT permission on this database.");
        }
        try
        {
            await audit.WriteAsync(new AuditLog
            {
                UserId = actor.UserId,
                UserName = actor.UserName,
                ClientIp = actor.Ip,
                UserAgent = AuditService.Truncate(actor.UserAgent, 512),
                DatabaseId = databaseId,
                DatabaseName = databaseName,
                Category = "Export",
                Action = action,
                SqlText = sql,
                Outcome = "Success",
                RowsReturned = rows,
                Executor = "User"
            });
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Audit write failed; refusing export");
            return OpResult.Fail("Auditing is unavailable, so the export was blocked.");
        }
        return OpResult.Success();
    }
    public bool Cancel(Guid runId, string userId, bool isAdmin = false)
    {
        if (_running.TryGetValue(runId, out var run) && (run.UserId == userId || isAdmin))
        {
            run.Cts.Cancel();
            return true;
        }
        return false;
    }

    public int CancelAllFor(string userId)
    {
        var count = 0;
        foreach (var (id, run) in _running.Where(r => r.Value.UserId == userId).ToList())
        {
            run.Cts.Cancel();
            count++;
        }
        return count;
    }

    public async Task<ExecutionResult> ExecuteAsync(Actor actor, ExecutionOptions options, CancellationToken ct = default)
    {
        var result = new ExecutionResult { RunId = options.RunId ?? Guid.NewGuid() };
        var isSystem = options.Executor == "System";
        var stopwatch = Stopwatch.StartNew();

        await using var db = await factory.CreateDbContextAsync(ct);
        CachedDatabaseDescriptor? dbDesc = databaseCache != null ? await databaseCache.GetAsync(options.DatabaseId) : null;
        ManagedDatabase? database = null;
        if (dbDesc is not null)
        {
            database = new ManagedDatabase
            {
                Id = dbDesc.Id,
                TenantId = dbDesc.TenantId,
                Name = dbDesc.Name,
                Environment = dbDesc.Environment,
                Engine = dbDesc.Engine,
                IsActive = dbDesc.IsActive,
                IsSystemDatabase = dbDesc.IsSystemDatabase,
                DefaultTimeoutSeconds = dbDesc.DefaultTimeoutSeconds,
                MaxRows = dbDesc.MaxRows,
                IncludedObjects = dbDesc.IncludedObjects,
                ExcludedObjects = dbDesc.ExcludedObjects,
                EncryptedConnectionString = ""
            };
        }
        else
        {
            database = await db.ManagedDatabases.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(d => d.Id == options.DatabaseId, ct);
        }

        async Task<ExecutionResult> Deny(string outcome, string reason, GateAnalysis? analysis = null)
        {
            result.Outcome = outcome;
            result.Error = reason;
            result.Denials.Add(reason);
            await audit.TryWriteAsync(NewAudit(actor, options, database, analysis, outcome, reason));
            return result;
        }

        if (database is null) return await Deny("Denied", "Database not found.");

        using var scope = scopes.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.Identity.UserManager<ApplicationUser>>();
        CachedUserStatus? userStatus = null;
        if (!isSystem)
        {
            if (userStatusCache != null)
            {
                userStatus = await userStatusCache.GetOrLoadAsync(actor.UserId, users);
            }
            else
            {
                var u = await users.FindByIdAsync(actor.UserId);
                userStatus = u is not null ? new CachedUserStatus(u.Id, u.Email ?? "", u.IsActive, u.ExpiresAt, u.TimeoutOverrideSeconds, u.SecurityStamp) : null;
            }
            if (userStatus is null || !userStatus.CanSignIn(DateTimeOffset.UtcNow)) return await Deny("Denied", "Your account is inactive or expired.");

            if (db.CurrentTenantId is Guid workspaceTenantId)
            {
                var (_, roleNames) = await permissions.GetUserRolesAsync(db, actor.UserId);
                var isSuperAdmin = roleNames.Values.Any(r => string.Equals(r, Roles.SuperAdmin, StringComparison.OrdinalIgnoreCase));
                if (!isSuperAdmin)
                {
                    if (!await WorkspaceMembership.IsMemberAsync(db, actor.UserId, workspaceTenantId, ct))
                        return await Deny("Denied", "You are not a member of this workspace.");
                }
            }
        }
        if (!database.IsActive) return await Deny("Denied", "This database is disabled.");

        if (!isSystem && !database.IsSystemDatabase && db.CurrentTenantId is Guid currentTenantId && database.TenantId != currentTenantId)
        {
            var (_, roleNamesForDb) = await permissions.GetUserRolesAsync(db, actor.UserId);
            var superAdmin = roleNamesForDb.Values.Any(r => string.Equals(r, Roles.SuperAdmin, StringComparison.OrdinalIgnoreCase));
            if (!superAdmin)
                return await Deny("Denied", "Database does not belong to the current workspace.");
        }

        if (!isSystem && await settings.GetPlatformBoolAsync("Platform:MaintenanceMode"))
        {
            var (_, userRoleNames) = await permissions.GetUserRolesAsync(db, actor.UserId);
            if (!userRoleNames.Values.Any(r => string.Equals(r, Roles.SuperAdmin, StringComparison.OrdinalIgnoreCase)))
            {
                var msg = await settings.GetPlatformAsync("Platform:MaintenanceMessage");
                return await Deny("Denied", string.IsNullOrWhiteSpace(msg) ? "Platform maintenance mode is active." : msg);
            }
        }

        var analysis = gate.Analyze(options.SqlText, database.Engine);
        if (analysis.HasHardDenial)
        {
            foreach (var d in analysis.ParseErrors.Concat(analysis.HardDenials)) result.Denials.Add(d);
            var denialReason = string.Join(" ", result.Denials);
            if (!isSystem && !database.IsSystemDatabase && notifications is not null)
            {
                var sqlPreview = options.SqlText.Length > 400 ? options.SqlText[..400] + "..." : options.SqlText;
                _ = notifications.NotifyRoleTemplatedAsync(
                    Roles.Admin,
                    $"Blocked SQL on {database.Name}",
                    $"{actor.UserName} triggered a SQL Gate denial on {database.Name}: {denialReason}",
                    EmailTemplateKeys.SecurityQueryDenied,
                    new Dictionary<string, string>
                    {
                        ["ActorEmail"] = actor.UserName,
                        ["DatabaseName"] = database.Name,
                        ["Environment"] = database.Environment,
                        ["DenialReason"] = denialReason,
                        ["SqlPreview"] = sqlPreview,
                        ["ClientIp"] = actor.Ip ?? "-"
                    },
                    "/admin/audit",
                    explicitTenantId: database.TenantId,
                    broadcastWebhook: false,
                    cooldownKey: $"sec-deny:{database.TenantId}:{actor.UserId}:{database.Id}",
                    cooldown: TimeSpan.FromMinutes(5));
            }
            return await Deny("Denied", denialReason, analysis);
        }

        if (database.IsSystemDatabase && IsSystemDatabaseReadOnlyViolation(analysis))
        {
            return await Deny("Denied", "Query Gate's internal database is strictly read-only. Only read queries (SELECT) are permitted.", analysis);
        }

        // Database-level inclusion and exclusion guardrails
        if (!string.IsNullOrWhiteSpace(database.ExcludedObjects))
        {
            var dbExcluded = ObjectScope.ParseList(database.ExcludedObjects);
            foreach (var obj in analysis.ObjectRequirements)
            {
                if (ObjectScope.MatchesAny(dbExcluded, obj.Schema, obj.ObjectName))
                {
                    result.Denials.Add($"Database policy: '{obj.TargetDisplay}' is excluded database-wide on {database.Name}.");
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(database.IncludedObjects))
        {
            var dbIncluded = ObjectScope.ParseList(database.IncludedObjects);
            if (!dbIncluded.Contains("*"))
            {
                foreach (var obj in analysis.ObjectRequirements)
                {
                    if (!ObjectScope.MatchesAny(dbIncluded, obj.Schema, obj.ObjectName))
                    {
                        result.Denials.Add($"Database policy: '{obj.TargetDisplay}' is not in allowed objects list on {database.Name}.");
                    }
                }
            }
        }

        // Role-level inclusion and exclusion guardrails per database
        if (!isSystem)
        {
            var (roleIds, _) = await permissions.GetUserRolesAsync(db, actor.UserId);
            var roleRules = await permissions.GetRoleScopeRulesAsync(db, database.Id, roleIds);

            if (roleRules.Count > 0)
            {
                foreach (var obj in analysis.ObjectRequirements)
                {
                    foreach (var rr in roleRules.Where(r => !string.IsNullOrWhiteSpace(r.ExcludedObjects)))
                    {
                        if (ObjectScope.MatchesAny(ObjectScope.ParseList(rr.ExcludedObjects), obj.Schema, obj.ObjectName))
                        {
                            result.Denials.Add($"Role policy: '{obj.TargetDisplay}' is excluded for your role on {database.Name}.");
                            break;
                        }
                    }

                    var rulesWithInclusion = roleRules.Where(r => !string.IsNullOrWhiteSpace(r.IncludedObjects) && !ObjectScope.ParseList(r.IncludedObjects).Contains("*")).ToList();
                    if (rulesWithInclusion.Count > 0 && rulesWithInclusion.Count == roleRules.Count)
                    {
                        var anyIncluded = rulesWithInclusion.Any(rr => ObjectScope.MatchesAny(ObjectScope.ParseList(rr.IncludedObjects), obj.Schema, obj.ObjectName));
                        if (!anyIncluded)
                        {
                            result.Denials.Add($"Role policy: '{obj.TargetDisplay}' is not in included role scopes on {database.Name}.");
                        }
                    }
                }
            }
        }

        if (result.Denials.Count > 0)
        {
            return await Deny("Denied", string.Join(" ", result.Denials), analysis);
        }

        var rules = await permissions.GetRulesAsync(db, actor.UserId, database.Id);
        var missing = new List<string>();
        foreach (var req in analysis.Requirements)
        {
            if (options.ApprovedScript && !Perm.IsDangerous(req)) continue;
            var matchingObjReqs = analysis.ObjectRequirements
                .Where(o => string.Equals(o.Permission, req, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (matchingObjReqs.Count > 0)
            {
                foreach (var objReq in matchingObjReqs)
                {
                    if (!permissions.ResolveObject(objReq.Permission, objReq.Schema, objReq.ObjectName, rules))
                    {
                        missing.Add($"{objReq.Permission} on {objReq.TargetDisplay}");
                    }
                }
            }
            else
            {
                if (!permissions.Resolve(req, rules)) missing.Add(req);
            }
        }
        if (options.Export && !permissions.Resolve(Perm.Export, rules)) missing.Add(Perm.Export);
        if (missing.Count > 0)
        {
            result.Denials.AddRange(missing.Select(m => $"Missing permission: {m}"));
            return await Deny("Denied", "Missing permission: " + string.Join(", ", missing), analysis);
        }

        if (analysis.UnfilteredWrites.Count > 0 && !options.ConfirmUnfilteredWrites && !options.ApprovedScript)
        {
            result.UnfilteredWrites.AddRange(analysis.UnfilteredWrites);
            result.Outcome = "NeedsConfirmation";
            result.Error = "UPDATE/DELETE without WHERE requires confirmation.";
            return result;
        }

        var maxTimeout = await settings.GetIntAsync("MaxTimeoutSeconds");
        var defaultTimeout = database.DefaultTimeoutSeconds > 0 ? database.DefaultTimeoutSeconds : await settings.GetIntAsync("DefaultTimeoutSeconds");
        var timeout = Math.Min(maxTimeout, options.TimeoutSeconds ?? userStatus?.TimeoutOverrideSeconds ?? defaultTimeout);
        var maxRows = database.MaxRows > 0 ? database.MaxRows : await settings.GetIntAsync("DefaultMaxRows");

        var perUser = Math.Max(1, await settings.GetIntAsync("MaxConcurrentPerUser"));
        var perDb = Math.Max(1, await settings.GetIntAsync("MaxConcurrentPerDatabase"));
        var userSlot = _userSlots.GetOrAdd(actor.UserId, _ => new SemaphoreSlim(perUser));
        var dbSlot = _dbSlots.GetOrAdd(database.Id, _ => new SemaphoreSlim(perDb));
        if (!await userSlot.WaitAsync(0, ct)) return await Deny("Denied", "Too many concurrent queries for your account.", analysis);
        if (!await dbSlot.WaitAsync(0, ct))
        {
            userSlot.Release();
            return await Deny("Denied", "Too many concurrent queries on this database.", analysis);
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _running[result.RunId] = (actor.UserId, database.Id, cts);
        long auditId;
        try
        {
            // Fail-closed: no audit row, no execution.
            var entry = NewAudit(actor, options, database, analysis, "Running", null);
            entry.RequestId = result.RunId.ToString();
            try { auditId = await audit.WriteAsync(entry); }
            catch (Exception ex)
            {
                logger.LogError(ex, "Audit write failed; refusing execution");
                result.Outcome = "AuditFailure";
                result.Error = "Auditing is unavailable, so the query was not executed.";
                return result;
            }

            var batchTracker = new BatchExecutionTracker();
            try
            {
                await RunAsync(database, dbDesc?.DecryptedConnectionString, options, analysis, result, timeout, maxRows, batchTracker, cts.Token);
                // MySQL SLEEP() returns normally when its query is killed, so honour the cancel request.
                cts.Token.ThrowIfCancellationRequested();
                result.Outcome = "Success";

                var canUnmask = permissions.Resolve(Perm.Unmask, rules);
                if (!canUnmask)
                {
                    var (maskRules, maskEnabled) = await DataMaskingService.GetConfigAsync(factory);
                    if (maskEnabled)
                    {
                        DataMaskingService.ApplyMasking(result, maskRules);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                result.Outcome = "Cancelled";
                result.Error = "Query cancelled.";
            }
            catch (Exception) when (cts.IsCancellationRequested)
            {
                result.Outcome = "Cancelled";
                result.Error = "Query cancelled.";
            }
            catch (Exception ex)
            {
                var provider = providers.GetProvider(database.Engine);
                var (outcome, errorMsg, errorLine) = provider.TranslateException(ex, timeout, batchTracker.SqlText);
                if (errorLine.HasValue && batchTracker.LineOffset > 0)
                {
                    errorLine = errorLine.Value + batchTracker.LineOffset;
                }
                if (outcome != "Timeout")
                {
                    logger.LogWarning(ex, "Query execution failed");
                }
                result.Outcome = outcome;
                result.Error = errorMsg;
                result.ErrorLine = errorLine;
            }

            stopwatch.Stop();
            result.DurationMs = stopwatch.ElapsedMilliseconds;
            try
            {
                await using var db2 = await factory.CreateDbContextAsync();
                var details = result.Error is null
                    ? (result.IsMasked ? $"[Masked: {string.Join(", ", result.MaskedColumns)}]" : null)
                    : AuditService.Truncate(result.Error, 2000);
                if (db2.Database.IsRelational())
                {
                    await db2.AuditLogs.Where(a => a.Id == auditId).ExecuteUpdateAsync(s => s
                        .SetProperty(a => a.Outcome, result.Outcome)
                        .SetProperty(a => a.DurationMs, result.DurationMs)
                        .SetProperty(a => a.RowsAffected, result.RowsAffected)
                        .SetProperty(a => a.RowsReturned, result.RowsReturned)
                        .SetProperty(a => a.Details, details));
                }
                else
                {
                    var row = await db2.AuditLogs.FindAsync(auditId);
                    if (row is not null)
                    {
                        row.Outcome = result.Outcome;
                        row.DurationMs = result.DurationMs;
                        row.RowsAffected = result.RowsAffected;
                        row.RowsReturned = result.RowsReturned;
                        row.Details = details;
                        await db2.SaveChangesAsync();
                    }
                }
                if (!isSystem)
                {
                    db2.QueryHistory.Add(new Data.QueryHistory
                    {
                        UserId = actor.UserId, DatabaseId = database.Id, SqlText = options.SqlText,
                        Outcome = result.Outcome, DurationMs = result.DurationMs
                    });
                    await db2.SaveChangesAsync();
                    var limit = await settings.GetIntAsync("HistoryLimit");
                    if (_historyWriteCounts.Count > 2000)
                    {
                        _historyWriteCounts.Clear();
                    }
                    var writeCount = _historyWriteCounts.AddOrUpdate(actor.UserId, 1, (_, c) => c + 1);
                    if (limit <= 10 || writeCount % 10 == 0)
                    {
                        var stale = await db2.QueryHistory.Where(h => h.UserId == actor.UserId)
                            .OrderByDescending(h => h.Id).Skip(limit).Select(h => h.Id).ToListAsync();
                        if (stale.Count > 0)
                        {
                            await db2.QueryHistory.Where(h => stale.Contains(h.Id)).ExecuteDeleteAsync();
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to finalize audit row {AuditId}", auditId);
            }

            result.AuditId = auditId;
            if (!isSystem &&
                !database.IsSystemDatabase &&
                string.Equals(result.Outcome, "Success", StringComparison.OrdinalIgnoreCase) &&
                !options.DryRun &&
                (string.Equals(database.Environment, "Prod", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(database.Environment, "Production", StringComparison.OrdinalIgnoreCase)) &&
                (analysis.HasMutatingStatements || !analysis.IsReadOnly) &&
                notifications is not null)
            {
                var sqlPreview = options.SqlText.Length > 400 ? options.SqlText[..400] + "..." : options.SqlText;
                var stmtTypes = string.Join(", ", analysis.StatementTypes);
                _ = notifications.NotifyRoleTemplatedAsync(
                    Roles.Admin,
                    $"Production write on {database.Name}",
                    $"{actor.UserName} executed {stmtTypes} on {database.Name} ({result.RowsAffected} rows affected).",
                    EmailTemplateKeys.ProductionWriteExecuted,
                    new Dictionary<string, string>
                    {
                        ["ActorEmail"] = actor.UserName,
                        ["DatabaseName"] = database.Name,
                        ["Environment"] = database.Environment,
                        ["StatementTypes"] = string.IsNullOrWhiteSpace(stmtTypes) ? "Write/DDL" : stmtTypes,
                        ["RowsAffected"] = result.RowsAffected.ToString(),
                        ["DurationMs"] = result.DurationMs.ToString(),
                        ["SqlPreview"] = sqlPreview
                    },
                    "/admin/audit",
                    explicitTenantId: database.TenantId,
                    broadcastWebhook: false,
                    cooldownKey: $"prod-write:{database.TenantId}:{actor.UserId}:{database.Id}",
                    cooldown: TimeSpan.FromMinutes(5));
            }
            return result;
        }
        finally
        {
            _running.TryRemove(result.RunId, out _);
            userSlot.Release();
            dbSlot.Release();
        }
    }

    public async Task<ExecutionResult> GetEstimatedPlanAsync(Actor actor, Guid databaseId, string sql, int? timeoutSeconds = null, CancellationToken ct = default)
    {
        var result = new ExecutionResult { RunId = Guid.NewGuid() };
        var stopwatch = Stopwatch.StartNew();

        await using var db = await factory.CreateDbContextAsync(ct);
        CachedDatabaseDescriptor? dbDesc = databaseCache != null ? await databaseCache.GetAsync(databaseId) : null;
        ManagedDatabase? database = null;
        if (dbDesc is not null)
        {
            database = new ManagedDatabase
            {
                Id = dbDesc.Id,
                TenantId = dbDesc.TenantId,
                Name = dbDesc.Name,
                Environment = dbDesc.Environment,
                Engine = dbDesc.Engine,
                IsActive = dbDesc.IsActive,
                IsSystemDatabase = dbDesc.IsSystemDatabase,
                DefaultTimeoutSeconds = dbDesc.DefaultTimeoutSeconds,
                MaxRows = dbDesc.MaxRows,
                IncludedObjects = dbDesc.IncludedObjects,
                ExcludedObjects = dbDesc.ExcludedObjects,
                EncryptedConnectionString = ""
            };
        }
        else
        {
            database = await db.ManagedDatabases.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(d => d.Id == databaseId, ct);
        }

        if (database is null)
        {
            result.Outcome = "Denied";
            result.Error = "Database not found.";
            return result;
        }

        using var scope = scopes.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.Identity.UserManager<ApplicationUser>>();
        CachedUserStatus? userStatus = null;
        if (userStatusCache != null)
        {
            userStatus = await userStatusCache.GetOrLoadAsync(actor.UserId, users);
        }
        else
        {
            var u = await users.FindByIdAsync(actor.UserId);
            userStatus = u is not null ? new CachedUserStatus(u.Id, u.Email ?? "", u.IsActive, u.ExpiresAt, u.TimeoutOverrideSeconds, u.SecurityStamp) : null;
        }
        if (userStatus is null || !userStatus.CanSignIn(DateTimeOffset.UtcNow))
        {
            result.Outcome = "Denied";
            result.Error = "Your account is inactive or expired.";
            return result;
        }
        if (!database.IsActive)
        {
            result.Outcome = "Denied";
            result.Error = "This database is disabled.";
            return result;
        }

        var analysis = gate.Analyze(sql, database.Engine);
        if (analysis.HasHardDenial)
        {
            foreach (var d in analysis.ParseErrors.Concat(analysis.HardDenials)) result.Denials.Add(d);
            result.Outcome = "Denied";
            result.Error = string.Join(" ", result.Denials);
            await audit.TryWriteAsync(NewAudit(actor, new ExecutionOptions { DatabaseId = databaseId, SqlText = sql }, database, analysis, "Denied", result.Error));
            return result;
        }

        if (database.IsSystemDatabase && IsSystemDatabaseReadOnlyViolation(analysis))
        {
            result.Outcome = "Denied";
            result.Error = "Query Gate's internal database is strictly read-only. Explain plans are only permitted for read queries.";
            result.Denials.Add(result.Error);
            await audit.TryWriteAsync(NewAudit(actor, new ExecutionOptions { DatabaseId = databaseId, SqlText = sql }, database, analysis, "Denied", result.Error));
            return result;
        }

        var rules = await permissions.GetRulesAsync(db, actor.UserId, database.Id);
        if (!permissions.Resolve(Perm.Select, rules))
        {
            result.Outcome = "Denied";
            result.Error = "Missing permission: SELECT (required for Explain Plan).";
            result.Denials.Add(result.Error);
            await audit.TryWriteAsync(NewAudit(actor, new ExecutionOptions { DatabaseId = databaseId, SqlText = sql }, database, analysis, "Denied", result.Error));
            return result;
        }

        var maxTimeout = await settings.GetIntAsync("MaxTimeoutSeconds");
        var defaultTimeout = database.DefaultTimeoutSeconds > 0 ? database.DefaultTimeoutSeconds : await settings.GetIntAsync("DefaultTimeoutSeconds");
        var timeout = Math.Min(maxTimeout, timeoutSeconds ?? userStatus?.TimeoutOverrideSeconds ?? defaultTimeout);

        var perUser = Math.Max(1, await settings.GetIntAsync("MaxConcurrentPerUser"));
        var perDb = Math.Max(1, await settings.GetIntAsync("MaxConcurrentPerDatabase"));
        var userSlot = _userSlots.GetOrAdd(actor.UserId, _ => new SemaphoreSlim(perUser));
        var dbSlot = _dbSlots.GetOrAdd(database.Id, _ => new SemaphoreSlim(perDb));
        if (!await userSlot.WaitAsync(0, ct))
        {
            result.Outcome = "Denied";
            result.Error = "Too many concurrent queries for your account.";
            return result;
        }
        if (!await dbSlot.WaitAsync(0, ct))
        {
            userSlot.Release();
            result.Outcome = "Denied";
            result.Error = "Too many concurrent queries on this database.";
            return result;
        }

        var explainSql = sql;
        try
        {
            var provider = providers.GetProvider(database.Engine);
            var connectionString = dbDesc?.DecryptedConnectionString ?? crypto.Decrypt(database.EncryptedConnectionString);
            if (database.Engine == DatabaseEngine.PostgreSql)
            {
                var pgMetadata = await TryGetPostgresMetadataAsync(database);
                if (pgMetadata is { Count: > 0 })
                {
                    explainSql = PostgresSqlIdentifierNormalizer.Normalize(explainSql, pgMetadata);
                }
            }
            var plan = await provider.ExplainPlanAsync(connectionString, explainSql, timeout, ct);
            if (plan is not null)
            {
                result.Outcome = "Success";
                result.ExecutionPlan = plan;
                result.Messages.Add($"Estimated plan generated in {stopwatch.ElapsedMilliseconds}ms (Subtree Cost: {plan.TotalCost:F4}).");
            }
            else
            {
                result.Outcome = "Success";
                result.Messages.Add($"Estimated plan generated in {stopwatch.ElapsedMilliseconds}ms.");
            }
        }
        catch (OperationCanceledException)
        {
            result.Outcome = "Cancelled";
            result.Error = "Explain plan cancelled.";
        }
        catch (Exception ex)
        {
            var provider = providers.GetProvider(database.Engine);
            var (outcome, errorMsg, errorLine) = provider.TranslateException(ex, timeout, explainSql);
            logger.LogWarning(ex, "Explain plan failed");
            result.Outcome = outcome;
            result.Error = errorMsg;
            result.ErrorLine = errorLine;
        }
        finally
        {
            userSlot.Release();
            dbSlot.Release();
        }

        stopwatch.Stop();
        result.DurationMs = stopwatch.ElapsedMilliseconds;

        var auditEntry = new AuditLog
        {
            UserId = actor.UserId,
            UserName = actor.UserName,
            ClientIp = actor.Ip,
            UserAgent = AuditService.Truncate(actor.UserAgent, 512),
            DatabaseId = database.Id,
            DatabaseName = database.Name,
            Category = "Query",
            Action = "ExplainPlan",
            SqlText = sql,
            StatementTypes = AuditService.Truncate(string.Join(",", analysis.StatementTypes), 512),
            Outcome = result.Outcome,
            DurationMs = result.DurationMs,
            Details = result.Error is null
                ? (result.ExecutionPlan is not null ? $"Cost: {result.ExecutionPlan.TotalCost:F4}, Operators: {result.ExecutionPlan.Operators.Count}" : null)
                : AuditService.Truncate(result.Error, 2000),
            Executor = "User"
        };
        await audit.TryWriteAsync(auditEntry);

        return result;
    }

    public async Task<ImpactAssessmentResult> AssessImpactAsync(Actor actor, ExecutionOptions options, CancellationToken ct = default)
    {
        var result = new ImpactAssessmentResult();
        var stopwatch = Stopwatch.StartNew();

        await using var db = await factory.CreateDbContextAsync(ct);
        CachedDatabaseDescriptor? dbDesc = databaseCache != null ? await databaseCache.GetAsync(options.DatabaseId) : null;
        ManagedDatabase? database = null;
        if (dbDesc is not null)
        {
            database = new ManagedDatabase
            {
                Id = dbDesc.Id,
                TenantId = dbDesc.TenantId,
                Name = dbDesc.Name,
                Environment = dbDesc.Environment,
                Engine = dbDesc.Engine,
                IsActive = dbDesc.IsActive,
                IsSystemDatabase = dbDesc.IsSystemDatabase,
                DefaultTimeoutSeconds = dbDesc.DefaultTimeoutSeconds,
                MaxRows = dbDesc.MaxRows,
                IncludedObjects = dbDesc.IncludedObjects,
                ExcludedObjects = dbDesc.ExcludedObjects,
                EncryptedConnectionString = ""
            };
        }
        else
        {
            database = await db.ManagedDatabases.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(d => d.Id == options.DatabaseId, ct);
        }

        if (database is null)
        {
            result.Error = "Database not found.";
            return result;
        }

        result.DatabaseName = database.Name;
        result.Environment = database.Environment;
        result.IsProduction = database.Environment.Equals("Production", StringComparison.OrdinalIgnoreCase) || database.Environment.StartsWith("Prod", StringComparison.OrdinalIgnoreCase);

        using var scope = scopes.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.Identity.UserManager<ApplicationUser>>();
        CachedUserStatus? userStatus = null;
        if (userStatusCache != null)
        {
            userStatus = await userStatusCache.GetOrLoadAsync(actor.UserId, users);
        }
        else
        {
            var u = await users.FindByIdAsync(actor.UserId);
            userStatus = u is not null ? new CachedUserStatus(u.Id, u.Email ?? "", u.IsActive, u.ExpiresAt, u.TimeoutOverrideSeconds, u.SecurityStamp) : null;
        }

        if (userStatus is null || !userStatus.CanSignIn(DateTimeOffset.UtcNow))
        {
            result.Error = "Your account is inactive or expired.";
            return result;
        }

        if (!database.IsActive)
        {
            result.Error = "This database is disabled.";
            return result;
        }

        var analysis = gate.Analyze(options.SqlText, database.Engine);
        if (analysis.HasHardDenial)
        {
            result.Error = string.Join(" ", analysis.ParseErrors.Concat(analysis.HardDenials));
            return result;
        }

        if (!analysis.HasMutatingStatements)
        {
            result.DurationMs = stopwatch.ElapsedMilliseconds;
            return result;
        }

        if (database.IsSystemDatabase)
        {
            result.Error = "Query Gate's internal database is strictly read-only and cannot be modified.";
            return result;
        }

        result.HasImpact = true;

        if (analysis.TopLevelUnfilteredWrites.Count > 0)
        {
            result.Warnings.Add("Unfiltered write detected: Statement has no WHERE clause and affects ALL rows in the table.");
        }

        var provider = providers.GetProvider(database.Engine);
        string? connectionString = null;
        try
        {
            connectionString = !string.IsNullOrEmpty(dbDesc?.DecryptedConnectionString)
                ? dbDesc.DecryptedConnectionString
                : crypto.Decrypt(string.IsNullOrEmpty(database.EncryptedConnectionString)
                    ? (await db.ManagedDatabases.AsNoTracking().Where(d => d.Id == database.Id).Select(d => d.EncryptedConnectionString).FirstOrDefaultAsync(ct)) ?? ""
                    : database.EncryptedConnectionString);
        }
        catch (Exception ex)
        {
            result.Error = $"Failed to decrypt connection string: {ex.Message}";
            return result;
        }

        var timeout = options.TimeoutSeconds ?? database.DefaultTimeoutSeconds;

        var ddlRequirements = analysis.ObjectRequirements
            .Where(r => !r.IsNestedDefinition && r.Permission is Perm.Drop or Perm.Truncate)
            .ToList();

        var ddlStatements = analysis.Statements
            .Where(s => !s.IsNestedDefinition &&
                        (s.Type is "DROP" or "TRUNCATE" || s.Type.StartsWith("Drop", StringComparison.OrdinalIgnoreCase)))
            .ToList();

        var definitionDdlStatements = analysis.Statements
            .Where(s => !s.IsNestedDefinition && IsDefinitionDdlStatement(s.Type))
            .ToList();

        var ddlCountResults = new List<(ObjectRequirement Req, long? Count, bool Consumed)>();
        if (ddlRequirements.Count > 0)
        {
            await using var conn = provider.CreateConnection(connectionString);
            try
            {
                await conn.OpenAsync(ct);
                foreach (var req in ddlRequirements)
                {
                    long? count = null;
                    try
                    {
                        var quotedTarget = QuoteIdentifier(provider.Engine, req.Schema, req.ObjectName);
                        await using var cmd = conn.CreateCommand();
                        cmd.CommandText = $"SELECT COUNT(1) FROM {quotedTarget}";
                        cmd.CommandTimeout = timeout;
                        var val = await cmd.ExecuteScalarAsync(ct);
                        if (val is not null && val != DBNull.Value)
                        {
                            count = Convert.ToInt64(val);
                        }
                    }
                    catch
                    {
                        // Object might not be a table or doesn't exist
                    }
                    ddlCountResults.Add((req, count, false));
                }
            }
            catch (Exception ex)
            {
                result.Warnings.Add($"Could not inspect DDL target metadata: {ex.Message}");
            }
        }

        var dmlStatements = analysis.Statements
            .Where(s => !s.IsNestedDefinition && s.Type is "UPDATE" or "DELETE" or "INSERT" or "REPLACE" or "MERGE")
            .ToList();
        var hasDml = dmlStatements.Count > 0;

        var isMySqlDdl = (database.Engine is DatabaseEngine.MySql or DatabaseEngine.MariaDb) &&
                         (ddlStatements.Count > 0 || definitionDdlStatements.Count > 0);

        long totalDmlRows = 0;
        var dmlDryRunSucceeded = false;

        if (hasDml && !isMySqlDdl)
        {
            var pgMetadata = database.Engine == DatabaseEngine.PostgreSql
                ? await TryGetPostgresMetadataAsync(database)
                : null;

            await using var connection = provider.CreateConnection(connectionString);
            await connection.OpenAsync(ct);
            await using var tx = await connection.BeginTransactionAsync(ct);
            try
            {
                foreach (var batch in analysis.Batches)
                {
                    await using var cmd = connection.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandTimeout = timeout;

                    var commandText = batch;
                    if (pgMetadata is { Count: > 0 })
                    {
                        commandText = PostgresSqlIdentifierNormalizer.Normalize(commandText, pgMetadata);
                    }
                    if (options.Parameters.Count > 0)
                    {
                        foreach (var (paramName, paramVal) in options.Parameters)
                        {
                            var cleanName = paramName.TrimStart('@', ':').Trim('{', '}');
                            var formattedName = provider.FormatParameterName(cleanName);
                            commandText = Regex.Replace(commandText, @"\{\{\s*" + Regex.Escape(cleanName) + @"\s*\}\}", formattedName, RegexOptions.IgnoreCase);
                            if (formattedName.StartsWith('@'))
                            {
                                commandText = Regex.Replace(commandText, @"(?<!:):" + Regex.Escape(cleanName) + @"\b", formattedName, RegexOptions.IgnoreCase);
                            }

                            var p = cmd.CreateParameter();
                            p.ParameterName = formattedName;
                            p.Value = paramVal ?? DBNull.Value;
                            cmd.Parameters.Add(p);
                        }
                    }

                    cmd.CommandText = commandText;
                    await using var reader = await cmd.ExecuteReaderAsync(ct);
                    while (await reader.NextResultAsync(ct)) { }
                    if (reader.RecordsAffected > 0) totalDmlRows += reader.RecordsAffected;
                }

                await tx.RollbackAsync(CancellationToken.None);
                result.TotalRowsAffected += totalDmlRows;
                dmlDryRunSucceeded = true;
            }
            catch (Exception ex)
            {
                try { await tx.RollbackAsync(CancellationToken.None); } catch { }
                result.Error = $"Pre-check caught database error: {ex.Message}";
                result.Warnings.Add("Executing this statement will fail on the target database.");
            }
        }
        else if (hasDml && isMySqlDdl)
        {
            result.Warnings.Add("Script contains mixed DDL and DML on MySQL/MariaDB; exact row count dry-run was skipped to prevent implicit commit.");
        }

        // Emit impact items in exact statement execution order so sequential scripts
        // (e.g. DROP PROCEDURE IF EXISTS followed by CREATE PROCEDURE) appear in true runtime order.
        foreach (var stmt in analysis.Statements.Where(s => !s.IsNestedDefinition))
        {
            if (IsDefinitionDdlStatement(stmt.Type))
            {
                var (label, verb, objKind) = FormatDefinitionDdlLabel(stmt.Type);
                result.Items.Add(new ImpactItem
                {
                    StatementType = label,
                    TargetObject = stmt.TargetObject,
                    Summary = !string.IsNullOrEmpty(stmt.TargetObject)
                        ? $"Will {verb} {objKind} '{stmt.TargetObject}'."
                        : $"Will execute {label} statement: {stmt.Preview}.",
                    Severity = "warn"
                });
                continue;
            }

            if (stmt.Type is "DROP" or "TRUNCATE" || stmt.Type.StartsWith("Drop", StringComparison.OrdinalIgnoreCase))
            {
                var expectedPerm = stmt.Type.StartsWith("TRUNCATE", StringComparison.OrdinalIgnoreCase) ? Perm.Truncate : Perm.Drop;
                var matchedIndices = new List<int>();
                for (var i = 0; i < ddlCountResults.Count; i++)
                {
                    if (ddlCountResults[i].Consumed) continue;
                    var req = ddlCountResults[i].Req;
                    if (!string.Equals(req.Permission, expectedPerm, StringComparison.OrdinalIgnoreCase)) continue;
                    if (string.IsNullOrEmpty(stmt.TargetObject) ||
                        string.Equals(req.TargetDisplay, stmt.TargetObject, StringComparison.OrdinalIgnoreCase) ||
                        stmt.Type.Equals("DROPTABLE", StringComparison.OrdinalIgnoreCase))
                    {
                        matchedIndices.Add(i);
                        if (!stmt.Type.Equals("DROPTABLE", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(stmt.TargetObject))
                        {
                            break;
                        }
                    }
                }

                if (matchedIndices.Count > 0)
                {
                    foreach (var idx in matchedIndices)
                    {
                        var entry = ddlCountResults[idx];
                        ddlCountResults[idx] = (entry.Req, entry.Count, true);
                        var isDrop = entry.Req.Permission == Perm.Drop;
                        var actionName = isDrop ? "DROP" : "TRUNCATE";
                        var countMsg = entry.Count.HasValue
                            ? (entry.Count.Value == 0 ? "table is currently empty (0 rows)" : $"table currently contains {entry.Count.Value:N0} record(s)")
                            : "schema object will be removed";

                        result.Items.Add(new ImpactItem
                        {
                            StatementType = actionName,
                            TargetObject = entry.Req.TargetDisplay,
                            ExistingRowCount = entry.Count,
                            Summary = $"Will {actionName.ToLowerInvariant()} '{entry.Req.TargetDisplay}': {countMsg}.",
                            Severity = "danger"
                        });
                    }
                }
                else
                {
                    var (dropLabel, dropKind) = FormatDropDdlLabel(stmt.Type);
                    result.Items.Add(new ImpactItem
                    {
                        StatementType = dropLabel,
                        TargetObject = stmt.TargetObject,
                        Summary = !string.IsNullOrEmpty(stmt.TargetObject)
                            ? $"Will drop {dropKind} '{stmt.TargetObject}'."
                            : $"Will execute {dropLabel} statement: {stmt.Preview}.",
                        Severity = "danger"
                    });
                }
                continue;
            }

            if (dmlDryRunSucceeded && stmt.Type is "UPDATE" or "DELETE" or "INSERT" or "REPLACE" or "MERGE")
            {
                var targetObj = analysis.ObjectRequirements.FirstOrDefault(o => !o.IsNestedDefinition && o.Permission == stmt.Permission)?.TargetDisplay;
                var isDelete = stmt.Type == "DELETE";
                var isUnfiltered = analysis.TopLevelUnfilteredWrites.Any(u => u.Contains(stmt.Type, StringComparison.OrdinalIgnoreCase));
                result.Items.Add(new ImpactItem
                {
                    StatementType = stmt.Type,
                    TargetObject = targetObj,
                    RowsAffected = totalDmlRows,
                    Summary = $"Will {stmt.Type.ToLowerInvariant()} {totalDmlRows:N0} record(s)" + (!string.IsNullOrEmpty(targetObj) ? $" in '{targetObj}'" : "") + ".",
                    Severity = isDelete || isUnfiltered ? "danger" : "warn"
                });
            }
        }

        result.DurationMs = stopwatch.ElapsedMilliseconds;

        var auditEntry = new AuditLog
        {
            UserId = actor.UserId,
            UserName = actor.UserName,
            ClientIp = actor.Ip,
            UserAgent = AuditService.Truncate(actor.UserAgent, 512),
            DatabaseId = database.Id,
            DatabaseName = database.Name,
            Category = "Query",
            Action = "ImpactCheck",
            SqlText = options.SqlText,
            StatementTypes = AuditService.Truncate(string.Join(",", analysis.StatementTypes), 512),
            Outcome = result.Error is null ? "Success" : "Error",
            DurationMs = result.DurationMs,
            RowsAffected = result.TotalRowsAffected,
            Details = result.Error ?? (result.Items.Count > 0 ? string.Join("; ", result.Items.Select(i => i.Summary)) : null),
            Executor = "User"
        };
        await audit.TryWriteAsync(auditEntry);

        return result;
    }

    private static bool IsDefinitionDdlStatement(string statementType) => statementType is
        "CREATEPROCEDURE" or "ALTERPROCEDURE" or "CREATEORALTERPROCEDURE" or
        "CREATEFUNCTION" or "ALTERFUNCTION" or "CREATEORALTERFUNCTION" or
        "CREATEVIEW" or "ALTERVIEW" or "CREATEORALTERVIEW";

    private static (string Label, string Verb, string Kind) FormatDefinitionDdlLabel(string statementType) => statementType switch
    {
        "CREATEPROCEDURE" => ("CREATE PROCEDURE", "create", "procedure"),
        "ALTERPROCEDURE" => ("ALTER PROCEDURE", "alter", "procedure"),
        "CREATEORALTERPROCEDURE" => ("CREATE OR ALTER PROCEDURE", "create or alter", "procedure"),
        "CREATEFUNCTION" => ("CREATE FUNCTION", "create", "function"),
        "ALTERFUNCTION" => ("ALTER FUNCTION", "alter", "function"),
        "CREATEORALTERFUNCTION" => ("CREATE OR ALTER FUNCTION", "create or alter", "function"),
        "CREATEVIEW" => ("CREATE VIEW", "create", "view"),
        "ALTERVIEW" => ("ALTER VIEW", "alter", "view"),
        "CREATEORALTERVIEW" => ("CREATE OR ALTER VIEW", "create or alter", "view"),
        _ => (statementType, "execute", "object")
    };

    private static (string Label, string Kind) FormatDropDdlLabel(string statementType) => statementType.ToUpperInvariant() switch
    {
        "DROPPROCEDURE" => ("DROP PROCEDURE", "procedure"),
        "DROPFUNCTION" => ("DROP FUNCTION", "function"),
        "DROPVIEW" => ("DROP VIEW", "view"),
        "DROPINDEX" => ("DROP INDEX", "index"),
        "DROPTABLE" => ("DROP TABLE", "table"),
        "TRUNCATETABLE" or "TRUNCATE" => ("TRUNCATE", "table"),
        _ => (statementType, "object")
    };

    private static string QuoteIdentifier(DatabaseEngine engine, string? schema, string objectName)
    {
        var cleanObj = objectName.Trim('[', ']', '`', '"');
        var cleanSchema = schema?.Trim('[', ']', '`', '"');

        return engine switch
        {
            DatabaseEngine.SqlServer => string.IsNullOrEmpty(cleanSchema) ? $"[{cleanObj}]" : $"[{cleanSchema}].[{cleanObj}]",
            DatabaseEngine.PostgreSql => string.IsNullOrEmpty(cleanSchema) ? $"\"{cleanObj}\"" : $"\"{cleanSchema}\".\"{cleanObj}\"",
            DatabaseEngine.MySql or DatabaseEngine.MariaDb => string.IsNullOrEmpty(cleanSchema) ? $"`{cleanObj}`" : $"`{cleanSchema}`.`{cleanObj}`",
            _ => string.IsNullOrEmpty(cleanSchema) ? cleanObj : $"{cleanSchema}.{cleanObj}"
        };
    }

    private async Task<IReadOnlyList<DbObjectInfo>?> TryGetPostgresMetadataAsync(ManagedDatabase database)
    {
        if (database.Engine != DatabaseEngine.PostgreSql || metadata is null) return null;
        try
        {
            return await metadata.GetAsync(database.Id);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not load PostgreSQL metadata for identifier normalization on database {DatabaseId}", database.Id);
            return null;
        }
    }

    private async Task RunAsync(ManagedDatabase database, string? decryptedConnectionString, ExecutionOptions options, GateAnalysis analysis, ExecutionResult result, int timeout, int maxRows, BatchExecutionTracker batchTracker, CancellationToken ct)
    {
        var provider = providers.GetProvider(database.Engine);
        var connectionString = !string.IsNullOrEmpty(decryptedConnectionString)
            ? decryptedConnectionString
            : crypto.Decrypt(database.EncryptedConnectionString);
        var pgMetadata = database.Engine == DatabaseEngine.PostgreSql
            ? await TryGetPostgresMetadataAsync(database)
            : null;
        await using var connection = provider.CreateConnection(connectionString);
        provider.RegisterMessageListener(connection, msg => result.Messages.Add(msg));
        await connection.OpenAsync(ct);

        DbTransaction? tx = (options.DryRun || database.IsSystemDatabase) ? await connection.BeginTransactionAsync(ct) : null;
        try
        {
            if (database.IsSystemDatabase && database.Engine == DatabaseEngine.PostgreSql && tx is not null)
            {
                await using var roCmd = connection.CreateCommand();
                roCmd.Transaction = tx;
                roCmd.CommandTimeout = timeout;
                roCmd.CommandText = "SET TRANSACTION READ ONLY;";
                await roCmd.ExecuteNonQueryAsync(ct);
            }

            for (var batchIndex = 0; batchIndex < analysis.Batches.Count; batchIndex++)
            {
                var batch = analysis.Batches[batchIndex];
                await using var cmd = connection.CreateCommand();
                var commandText = batch;
                if (pgMetadata is { Count: > 0 })
                {
                    commandText = PostgresSqlIdentifierNormalizer.Normalize(commandText, pgMetadata);
                }
                if (options.Parameters.Count > 0)
                {
                    foreach (var (paramName, paramVal) in options.Parameters)
                    {
                        var cleanName = paramName.TrimStart('@', ':').Trim('{', '}');
                        var formattedName = provider.FormatParameterName(cleanName);
                        commandText = Regex.Replace(commandText, @"\{\{\s*" + Regex.Escape(cleanName) + @"\s*\}\}", formattedName, RegexOptions.IgnoreCase);
                        if (formattedName.StartsWith('@'))
                        {
                            commandText = Regex.Replace(commandText, @"(?<!:):" + Regex.Escape(cleanName) + @"\b", formattedName, RegexOptions.IgnoreCase);
                        }

                        var p = cmd.CreateParameter();
                        p.ParameterName = formattedName;
                        p.Value = paramVal ?? DBNull.Value;
                        cmd.Parameters.Add(p);
                    }
                }
                batchTracker.SqlText = commandText;
                batchTracker.LineOffset = batchIndex < analysis.BatchOffsets.Count ? analysis.BatchOffsets[batchIndex] : 0;
                cmd.CommandText = commandText;
                cmd.CommandTimeout = timeout;
                if (tx is not null) cmd.Transaction = tx;

                await using var reader = await cmd.ExecuteReaderAsync(ct);
                do
                {
                    if (reader.FieldCount > 0)
                    {
                        var set = new ResultSetDto();
                        for (var i = 0; i < reader.FieldCount; i++) set.Columns.Add(reader.GetName(i));
                        var values = new object[reader.FieldCount];
                        while (await reader.ReadAsync(ct))
                        {
                            if (set.Rows.Count >= maxRows) { set.Truncated = true; break; }
                            reader.GetValues(values);
                            var row = new object?[reader.FieldCount];
                            for (var i = 0; i < values.Length; i++) row[i] = Normalize(values[i]);
                            set.Rows.Add(row);
                        }
                        result.RowsReturned += set.Rows.Count;
                        result.ResultSets.Add(set);
                        if (set.Truncated) { cmd.Cancel(); break; }
                    }
                } while (await reader.NextResultAsync(ct));
                if (reader.RecordsAffected > 0) result.RowsAffected += reader.RecordsAffected;
            }
            if (tx is not null)
            {
                await tx.RollbackAsync(CancellationToken.None);
                if (options.DryRun)
                {
                    result.Messages.Add("Dry run: all changes were rolled back.");
                }
            }
        }
        catch
        {
            if (tx is not null) try { await tx.RollbackAsync(CancellationToken.None); } catch { }
            throw;
        }
    }

    private static bool IsSystemDatabaseReadOnlyViolation(GateAnalysis analysis)
    {
        if (analysis.HasMutatingStatements) return true;
        if (analysis.Requirements.Any(r => !Perm.IsAllowedOnSystemDatabase(r))) return true;
        foreach (var stmt in analysis.Statements)
        {
            if (stmt.Permission is not null && !Perm.IsAllowedOnSystemDatabase(stmt.Permission)) return true;
            var t = stmt.Type.ToUpperInvariant();
            if (t is "INSERT" or "UPDATE" or "DELETE" or "REPLACE" or "MERGE" or "CREATE" or "ALTER" or "DROP" or "TRUNCATE"
                or "EXECUTE" or "CALL" or "DO" or "PERFORM" or "RENAME" or "SET" or "BEGIN" or "COMMIT" or "START" or "SAVEPOINT"
                || t.StartsWith("CREATE", StringComparison.Ordinal)
                || t.StartsWith("ALTER", StringComparison.Ordinal)
                || t.StartsWith("DROP", StringComparison.Ordinal)
                || t.StartsWith("TRUNCATE", StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    private static object? Normalize(object? value) => value switch
    {
        DBNull => null,
        byte[] bytes => "0x" + Convert.ToHexString(bytes.Length > 64 ? bytes[..64] : bytes) + (bytes.Length > 64 ? "…" : ""),
        DateTime dt => dt.ToString("yyyy-MM-dd HH:mm:ss.fff"),
        DateTimeOffset dto => dto.ToString("yyyy-MM-dd HH:mm:ss.fff zzz"),
        TimeSpan ts => ts.ToString(),
        Guid g => g.ToString(),
        decimal or double or float or int or long or short or byte or bool or string => value,
        _ => value?.ToString()
    };

    private static AuditLog NewAudit(Actor actor, ExecutionOptions options, ManagedDatabase? database, GateAnalysis? analysis, string outcome, string? details) => new()
    {
        UserId = actor.UserId,
        UserName = actor.UserName,
        ClientIp = actor.Ip,
        UserAgent = AuditService.Truncate(actor.UserAgent, 512),
        DatabaseId = database?.Id ?? options.DatabaseId,
        DatabaseName = database?.Name,
        Category = options.Export ? "Export" : "Query",
        Action = options.DryRun ? "DryRun" : "Execute",
        SqlText = options.SqlText,
        StatementTypes = analysis is null ? null : AuditService.Truncate(string.Join(",", analysis.StatementTypes), 512),
        Outcome = outcome,
        Details = details,
        LinkedRequestId = options.LinkedRequestId,
        Executor = options.Executor
    };
}




