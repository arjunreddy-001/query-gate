using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using DbAccessManager.Data;
using DbAccessManager.Security;
using DbAccessManager.Services.Email;
using DbAccessManager.Services.Providers;
using Microsoft.AspNetCore.Components.Server.Circuits;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.IdentityModel.Tokens;

namespace DbAccessManager.Services;

public sealed class DatabaseAdminService(
    IDbContextFactory<ApplicationDbContext> factory,
    CryptoService crypto,
    AuditService audit,
    DatabaseProviderFactory providers,
    IDatabaseCache? databaseCache = null,
    PermissionService? permissions = null,
    IConfiguration? configuration = null,
    NotificationService? notifications = null)
{
    public async Task<(bool Ok, string Message)> TestAsync(string connectionString, DatabaseEngine engine = DatabaseEngine.SqlServer)
    {
        var provider = providers.GetProvider(engine);
        return await provider.TestAsync(connectionString);
    }

    public async Task<(bool Ok, string Message)> TestRegisteredAsync(Guid id)
    {
        await using var db = await factory.CreateDbContextAsync();
        var database = await db.ManagedDatabases.IgnoreQueryFilters().AsNoTracking()
            .FirstOrDefaultAsync(d => d.Id == id && (db.CurrentTenantId == null || d.TenantId == db.CurrentTenantId || d.IsSystemDatabase));
        if (database is null) return (false, "Database not found.");
        return await TestAsync(crypto.Decrypt(database.EncryptedConnectionString), database.Engine);
    }

    private bool IsInternalQueryGateConnection(string connectionString, DatabaseEngine engine)
    {
        if (engine != DatabaseEngine.PostgreSql) return false;
        var internalConn = configuration?.GetConnectionString("DefaultConnection");
        if (string.IsNullOrWhiteSpace(internalConn)) return false;

        try
        {
            var candidate = new Npgsql.NpgsqlConnectionStringBuilder(connectionString);
            var target = new Npgsql.NpgsqlConnectionStringBuilder(internalConn);
            static string NormHost(string? h) => string.Equals(h?.Trim(), "127.0.0.1", StringComparison.OrdinalIgnoreCase) ? "localhost" : (h ?? "").Trim();
            return string.Equals(NormHost(candidate.Host), NormHost(target.Host), StringComparison.OrdinalIgnoreCase) &&
                   candidate.Port == target.Port &&
                   string.Equals((candidate.Database ?? "").Trim(), (target.Database ?? "").Trim(), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public async Task<OpResult> RegisterAsync(Actor actor, string name, string environment, string? description, string connectionString, int timeout, int maxRows, DatabaseEngine engine = DatabaseEngine.SqlServer, string? includedObjects = null, string? excludedObjects = null)
    {
        if (string.Equals(environment?.Trim(), WellKnownDatabases.QueryGateEnvironment, StringComparison.OrdinalIgnoreCase))
            return OpResult.Fail("The 'System' environment is reserved for Query Gate internal databases.");

        var provider = providers.GetProvider(engine);
        var (valid, error) = provider.ValidateConnectionString(connectionString);
        if (!valid) return OpResult.Fail(error ?? "The connection string is not valid.");
        if (IsInternalQueryGateConnection(connectionString, engine))
            return OpResult.Fail("Query Gate's internal database is already built in as a read-only system target and cannot be registered separately.");

        await using var db = await factory.CreateDbContextAsync();
        var strategy = db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
            var env = await db.DatabaseEnvironments.FirstOrDefaultAsync(e => e.Name == environment);
            if (env is null) return OpResult.Fail("Environment not found.");
            environment = env.Name;
            var trimmedName = name.Trim();
            if (string.IsNullOrWhiteSpace(trimmedName)) return OpResult.Fail("Name is required.");
            if (await db.ManagedDatabases.AnyAsync(d => d.Name == trimmedName && d.Environment == environment))
                return OpResult.Fail("A database with that name and environment is already registered.");
            if (db.CurrentTenantId.HasValue && db.CurrentTenantId.Value != Guid.Empty)
            {
                var tenant = await db.Tenants.IgnoreQueryFilters().AsNoTracking()
                    .FirstOrDefaultAsync(t => t.Id == db.CurrentTenantId.Value);
                if (tenant?.MaxDatabases is int maxDbs && maxDbs > 0)
                {
                    var currentCount = await db.ManagedDatabases.CountAsync();
                    if (currentCount >= maxDbs)
                        return OpResult.Fail($"Workspace database limit ({maxDbs}) reached. Contact a platform SuperAdmin to increase the quota.");
                }
            }
            var cleanInc = string.IsNullOrWhiteSpace(includedObjects) ? null : string.Join(", ", DbAccessManager.Security.ObjectScope.ParseList(includedObjects));
            var cleanExc = string.IsNullOrWhiteSpace(excludedObjects) ? null : string.Join(", ", DbAccessManager.Security.ObjectScope.ParseList(excludedObjects, defaultToAll: false));
            if (DbAccessManager.Security.ObjectScope.HasConflict(cleanInc, cleanExc, out var conflict))
                return OpResult.Fail($"Conflict detected: '{conflict}' cannot be simultaneously included and excluded.");

            var entity = new ManagedDatabase
            {
                Name = trimmedName, Environment = environment, Engine = engine, Description = description,
                EncryptedConnectionString = crypto.Encrypt(connectionString), DefaultTimeoutSeconds = timeout, MaxRows = maxRows,
                IncludedObjects = cleanInc,
                ExcludedObjects = cleanExc
            };
            db.ManagedDatabases.Add(entity);
            var defaults = await db.EnvironmentDefaultGrants.Where(g => g.EnvironmentId == env.Id).ToListAsync();
            foreach (var grant in defaults)
                db.PermissionGrants.Add(new PermissionGrant { RoleId = grant.RoleId, DatabaseId = entity.Id, PermissionCode = grant.PermissionCode, Effect = PermissionEffect.Allow });
            await db.SaveChangesAsync();
            await tx.CommitAsync();
            databaseCache?.Invalidate(entity.Id);
            permissions?.Invalidate(databaseId: entity.Id);
            await audit.TryWriteAsync(actor, "DatabaseAdmin", "Register", "Success", $"{name} ({environment}) [{engine}]", entity.Id, name);

            if (notifications is not null && db.CurrentTenantId.HasValue && db.CurrentTenantId.Value != Guid.Empty)
            {
                var tenant = await db.Tenants.IgnoreQueryFilters().AsNoTracking()
                    .FirstOrDefaultAsync(t => t.Id == db.CurrentTenantId.Value);
                if (tenant?.MaxDatabases is int maxDbs && maxDbs > 0)
                {
                    var dbCount = await db.ManagedDatabases.CountAsync();
                    if (dbCount >= Math.Max(1, (int)Math.Ceiling(maxDbs * 0.9)))
                    {
                        var pct = (int)Math.Round(dbCount * 100.0 / maxDbs);
                        var eventTitle = dbCount >= maxDbs ? $"Database Quota Reached ({dbCount} / {maxDbs})" : $"Database Quota Warning ({pct}%)";
                        var quotaTokens = new Dictionary<string, string>
                        {
                            ["WorkspaceName"] = tenant.Name,
                            ["WorkspaceSlug"] = tenant.Slug,
                            ["EventTitle"] = eventTitle,
                            ["EventSummary"] = $"Workspace '{tenant.Name}' has {dbCount} of {maxDbs} databases registered ({pct}%).",
                            ["ActorEmail"] = actor.UserName,
                            ["ActionUrl"] = "/admin/databases"
                        };
                        await notifications.NotifyRoleTemplatedAsync(
                            Roles.Admin,
                            eventTitle,
                            quotaTokens["EventSummary"],
                            EmailTemplateKeys.WorkspaceLifecycleAlert,
                            quotaTokens,
                            "/admin/databases",
                            explicitTenantId: tenant.Id,
                            broadcastWebhook: false,
                            cooldownKey: $"quota:dbs:{tenant.Id}:{dbCount >= maxDbs}",
                            cooldown: TimeSpan.FromHours(6));
                        if (!string.IsNullOrWhiteSpace(tenant.ContactEmail))
                        {
                            _ = notifications.SendTemplateEmailAsync(tenant.ContactEmail, EmailTemplateKeys.WorkspaceLifecycleAlert, quotaTokens);
                        }
                    }
                }
            }

            return OpResult.Success();
        });
    }

    public async Task<OpResult> UpdateAsync(Actor actor, Guid id, string name, string environment, string? description, string? newConnectionString, int timeout, int maxRows, bool active, DatabaseEngine? engine = null, string? includedObjects = null, string? excludedObjects = null)
    {
        await using var db = await factory.CreateDbContextAsync();
        var strategy = db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
            var d = await db.ManagedDatabases.IgnoreQueryFilters()
                .FirstOrDefaultAsync(x => x.Id == id && (db.CurrentTenantId == null || x.TenantId == db.CurrentTenantId || x.IsSystemDatabase));
            if (d is null) return OpResult.Fail("Not found.");
            if (d.IsSystemDatabase) return OpResult.Fail("Query Gate's internal database is system-managed and cannot be modified or disabled.");

            var env = await db.DatabaseEnvironments.FirstOrDefaultAsync(e => e.Name == environment);
            if (env is null) return OpResult.Fail("Environment not found.");
            environment = env.Name;

            var trimmedName = name.Trim();
            if (string.IsNullOrWhiteSpace(trimmedName)) return OpResult.Fail("Name is required.");
            if (await db.ManagedDatabases.AnyAsync(x => x.Id != id && x.Name == trimmedName && x.Environment == environment))
                return OpResult.Fail("A database with that name and environment is already registered.");

            d.Name = trimmedName;
            d.Environment = environment;
            if (engine.HasValue) d.Engine = engine.Value;
            d.Description = description;
            d.DefaultTimeoutSeconds = timeout;
            d.MaxRows = maxRows;
            d.IsActive = active;
            var cleanInc = string.IsNullOrWhiteSpace(includedObjects) ? null : string.Join(", ", DbAccessManager.Security.ObjectScope.ParseList(includedObjects));
            var cleanExc = string.IsNullOrWhiteSpace(excludedObjects) ? null : string.Join(", ", DbAccessManager.Security.ObjectScope.ParseList(excludedObjects, defaultToAll: false));
            if (DbAccessManager.Security.ObjectScope.HasConflict(cleanInc, cleanExc, out var conflict))
                return OpResult.Fail($"Conflict detected: '{conflict}' cannot be simultaneously included and excluded.");

            d.IncludedObjects = cleanInc;
            d.ExcludedObjects = cleanExc;

            if (!string.IsNullOrWhiteSpace(newConnectionString))
            {
                var provider = providers.GetProvider(d.Engine);
                var (valid, error) = provider.ValidateConnectionString(newConnectionString);
                if (!valid) return OpResult.Fail(error ?? "The connection string is not valid.");
                if (IsInternalQueryGateConnection(newConnectionString, d.Engine))
                    return OpResult.Fail("Query Gate's internal database is already built in as a read-only system target and cannot be registered separately.");
                d.EncryptedConnectionString = crypto.Encrypt(newConnectionString);
            }
            await db.SaveChangesAsync();
            await tx.CommitAsync();
            databaseCache?.Invalidate(d.Id);
            permissions?.Invalidate(databaseId: d.Id);
            await audit.TryWriteAsync(actor, "DatabaseAdmin", "Update", "Success", $"{d.Name} ({d.Environment}) [{d.Engine}] active={active}", d.Id, d.Name);
            return OpResult.Success();
        });
    }

    public async Task<List<DatabaseRoleScopeRule>> GetRoleScopeRulesAsync(Guid databaseId)
    {
        await using var db = await factory.CreateDbContextAsync();
        return await db.DatabaseRoleScopeRules.AsNoTracking()
            .Where(r => r.DatabaseId == databaseId)
            .ToListAsync();
    }

    public async Task<OpResult> SaveRoleScopeRuleAsync(Actor actor, Guid databaseId, string roleId, string? includedObjects, string? excludedObjects)
    {
        await using var db = await factory.CreateDbContextAsync();
        var strategy = db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
            var database = await db.ManagedDatabases.IgnoreQueryFilters()
                .FirstOrDefaultAsync(x => x.Id == databaseId && (db.CurrentTenantId == null || x.TenantId == db.CurrentTenantId || x.IsSystemDatabase));
            if (database is null) return OpResult.Fail("Database not found.");
            if (database.IsSystemDatabase) return OpResult.Fail("Object rules on Query Gate's internal database cannot be modified.");
            var role = await db.Roles.FindAsync(roleId);
            if (role is null) return OpResult.Fail("Role not found.");

            var cleanInc = string.IsNullOrWhiteSpace(includedObjects) ? null : string.Join(", ", DbAccessManager.Security.ObjectScope.ParseList(includedObjects));
            var cleanExc = string.IsNullOrWhiteSpace(excludedObjects) ? null : string.Join(", ", DbAccessManager.Security.ObjectScope.ParseList(excludedObjects, defaultToAll: false));
            if (DbAccessManager.Security.ObjectScope.HasConflict(cleanInc, cleanExc, out var conflict))
                return OpResult.Fail($"Conflict detected: '{conflict}' cannot be simultaneously included and excluded.");

            var rule = await db.DatabaseRoleScopeRules.FirstOrDefaultAsync(r => r.DatabaseId == databaseId && r.RoleId == roleId);
            if (rule is null)
            {
                rule = new DatabaseRoleScopeRule
                {
                    DatabaseId = databaseId,
                    RoleId = roleId,
                    IncludedObjects = cleanInc,
                    ExcludedObjects = cleanExc,
                    CreatedAt = DateTimeOffset.UtcNow
                };
                db.DatabaseRoleScopeRules.Add(rule);
            }
            else
            {
                rule.IncludedObjects = cleanInc;
                rule.ExcludedObjects = cleanExc;
                rule.UpdatedAt = DateTimeOffset.UtcNow;
            }
            await db.SaveChangesAsync();
            await tx.CommitAsync();
            permissions?.Invalidate(databaseId: databaseId);
            await audit.TryWriteAsync(actor, "DatabaseAdmin", "RoleScopeRuleSaved", "Success", $"db={database.Name}; role={role.Name}; inc={rule.IncludedObjects}; exc={rule.ExcludedObjects}", databaseId, database.Name);
            return OpResult.Success();
        });
    }

    public async Task<OpResult> DeleteRoleScopeRuleAsync(Actor actor, Guid databaseId, string roleId)
    {
        await using var db = await factory.CreateDbContextAsync();
        var strategy = db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
            var database = await db.ManagedDatabases.IgnoreQueryFilters()
                .FirstOrDefaultAsync(x => x.Id == databaseId && (db.CurrentTenantId == null || x.TenantId == db.CurrentTenantId || x.IsSystemDatabase));
            if (database?.IsSystemDatabase == true) return OpResult.Fail("Object rules on Query Gate's internal database cannot be modified.");
            var rule = await db.DatabaseRoleScopeRules.FirstOrDefaultAsync(r => r.DatabaseId == databaseId && r.RoleId == roleId);
            if (rule is null) return OpResult.Success();
            db.DatabaseRoleScopeRules.Remove(rule);
            await db.SaveChangesAsync();
            await tx.CommitAsync();
            permissions?.Invalidate(databaseId: databaseId);
            await audit.TryWriteAsync(actor, "DatabaseAdmin", "RoleScopeRuleDeleted", "Success", $"db={databaseId}; role={roleId}", databaseId);
            return OpResult.Success();
        });
    }

    public async Task<OpResult> UpdateDatabaseObjectRulesAsync(Actor actor, Guid databaseId, string? includedObjects, string? excludedObjects)
    {
        await using var db = await factory.CreateDbContextAsync();
        var strategy = db.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
            var database = await db.ManagedDatabases.IgnoreQueryFilters()
                .FirstOrDefaultAsync(x => x.Id == databaseId && (db.CurrentTenantId == null || x.TenantId == db.CurrentTenantId || x.IsSystemDatabase));
            if (database is null) return OpResult.Fail("Database not found.");
            if (database.IsSystemDatabase) return OpResult.Fail("Object rules on Query Gate's internal database cannot be modified.");

            var cleanInc = string.IsNullOrWhiteSpace(includedObjects) ? null : string.Join(", ", DbAccessManager.Security.ObjectScope.ParseList(includedObjects));
            var cleanExc = string.IsNullOrWhiteSpace(excludedObjects) ? null : string.Join(", ", DbAccessManager.Security.ObjectScope.ParseList(excludedObjects, defaultToAll: false));
            if (DbAccessManager.Security.ObjectScope.HasConflict(cleanInc, cleanExc, out var conflict))
                return OpResult.Fail($"Conflict detected: '{conflict}' cannot be simultaneously included and excluded.");

            database.IncludedObjects = cleanInc;
            database.ExcludedObjects = cleanExc;
            await db.SaveChangesAsync();
            await tx.CommitAsync();
            databaseCache?.Invalidate(databaseId);
            permissions?.Invalidate(databaseId: databaseId);
            await audit.TryWriteAsync(actor, "DatabaseAdmin", "DatabaseObjectRulesUpdated", "Success", $"db={database.Name}; inc={database.IncludedObjects}; exc={database.ExcludedObjects}", databaseId, database.Name);
            return OpResult.Success();
        });
    }
}

public sealed record DbColumnInfo(
    string Name,
    string DataType,
    bool Nullable,
    bool IsIdentity = false,
    bool HasDefault = false,
    bool IsComputed = false);
public sealed record DbForeignKeyColumn(string Column, string ReferencedColumn);
public sealed record DbForeignKeyInfo(string Name, string ReferencedSchema, string ReferencedTable, List<DbForeignKeyColumn> Columns);
public sealed record DbObjectInfo(string Schema, string Name, string Type, List<string> Columns)
{
    public bool IsTableValuedFunction { get; init; }
    public List<DbColumnInfo> ColumnDetails { get; } = [];
    public List<DbForeignKeyInfo> ForeignKeys { get; } = [];
}

public sealed record MetadataCacheEntry(Guid DatabaseId, int ObjectCount, DateTimeOffset LoadedAt);

public sealed class MetadataService(
    IDbContextFactory<ApplicationDbContext> factory,
    CryptoService crypto,
    IMemoryCache cache,
    SettingsService settings,
    DatabaseProviderFactory providers,
    IDatabaseCache? databaseCache = null)
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, MetadataCacheEntry> entries = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, SemaphoreSlim> _loadLocks = new();
    private CancellationTokenSource resetToken = new();

    private static string Key(Guid id) => "meta:" + id;

    public Task<bool> IsEnabledAsync() => settings.GetBoolAsync("MetadataCacheEnabled");

    // Entries that are still alive in the cache (expired ones are ignored).
    public IReadOnlyList<MetadataCacheEntry> Status() =>
        entries.Values.Where(e => cache.TryGetValue(Key(e.DatabaseId), out _)).OrderBy(e => e.LoadedAt).ToList();

    public void Clear(Guid? databaseId = null)
    {
        if (databaseId is { } id) { cache.Remove(Key(id)); entries.TryRemove(id, out _); return; }
        var old = Interlocked.Exchange(ref resetToken, new CancellationTokenSource());
        old.Cancel();
        old.Dispose();
        entries.Clear();
    }

    public async Task<List<DbObjectInfo>> GetAsync(Guid databaseId, bool refresh = false)
    {
        var enabled = await IsEnabledAsync();
        var key = Key(databaseId);
        if (enabled && !refresh && cache.TryGetValue(key, out List<DbObjectInfo>? cached) && cached is not null) return cached;

        var gate = _loadLocks.GetOrAdd(databaseId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync();
        try
        {
            if (enabled && !refresh && cache.TryGetValue(key, out cached) && cached is not null) return cached;

            DatabaseEngine engine;
            string connStr;
            CachedDatabaseDescriptor? dbDesc = databaseCache != null ? await databaseCache.GetAsync(databaseId) : null;
            if (dbDesc is not null)
            {
                if (!dbDesc.IsActive) throw new InvalidOperationException("Database not found.");
                engine = dbDesc.Engine;
                connStr = dbDesc.DecryptedConnectionString;
            }
            else
            {
                await using var db = await factory.CreateDbContextAsync();
                var database = await db.ManagedDatabases.IgnoreQueryFilters().AsNoTracking()
                    .FirstOrDefaultAsync(d => d.Id == databaseId && d.IsActive && (db.CurrentTenantId == null || d.TenantId == db.CurrentTenantId || d.IsSystemDatabase))
                    ?? throw new InvalidOperationException("Database not found.");
                engine = database.Engine;
                connStr = crypto.Decrypt(database.EncryptedConnectionString);
            }

            var provider = providers.GetProvider(engine);
            var list = await provider.LoadMetadataAsync(connStr);

            if (enabled)
            {
                var options = new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(Math.Max(1, await settings.GetIntAsync("MetadataTtlMinutes"))) }
                    .AddExpirationToken(new Microsoft.Extensions.Primitives.CancellationChangeToken(resetToken.Token))
                    .RegisterPostEvictionCallback((_, _, _, state) =>
                    {
                        if (state is Guid evictedId)
                        {
                            entries.TryRemove(evictedId, out _);
                        }
                    }, databaseId);
                cache.Set(key, list, options);
                entries[databaseId] = new MetadataCacheEntry(databaseId, list.Count, DateTimeOffset.UtcNow);
            }
            else entries.TryRemove(databaseId, out _);
            return list;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<ErDiagramData> GetErDiagramDataAsync(Guid databaseId, string? focusTable = null, int hops = 1, bool fullSchema = false)
    {
        var allObjects = await GetAsync(databaseId);
        var tables = allObjects
            .Where(o => string.Equals(o.Type, "TABLE", StringComparison.OrdinalIgnoreCase)
                     || string.Equals(o.Type, "BASE TABLE", StringComparison.OrdinalIgnoreCase)
                     || string.IsNullOrEmpty(o.Type))
            .ToList();

        string Normalize(string schema, string name) =>
            string.IsNullOrWhiteSpace(schema) ? name : $"{schema}.{name}";

        var tableLookup = new Dictionary<string, DbObjectInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in tables)
        {
            var key = Normalize(t.Schema, t.Name);
            tableLookup[key] = t;
            if (!tableLookup.ContainsKey(t.Name))
            {
                tableLookup[t.Name] = t;
            }
        }

        // Build all edges
        var allEdges = new List<ErRelationshipEdge>();
        foreach (var t in tables)
        {
            var fromFull = Normalize(t.Schema, t.Name);
            foreach (var fk in t.ForeignKeys)
            {
                var toFull = Normalize(fk.ReferencedSchema, fk.ReferencedTable);
                foreach (var col in fk.Columns)
                {
                    allEdges.Add(new ErRelationshipEdge(
                        FromTable: fromFull,
                        FromColumn: col.Column,
                        ToTable: toFull,
                        ToColumn: col.ReferencedColumn,
                        ConstraintName: fk.Name ?? "FK"));
                }
            }
        }

        // Determine included tables
        HashSet<string> includedTableNames;
        string? resolvedFocus = focusTable;

        if (fullSchema || tables.Count == 0)
        {
            includedTableNames = tables.Select(t => Normalize(t.Schema, t.Name)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        else
        {
            // Pick a focus table if not provided
            if (string.IsNullOrWhiteSpace(resolvedFocus) || !tableLookup.ContainsKey(resolvedFocus))
            {
                var candidate = tables.FirstOrDefault(t => t.ForeignKeys.Count > 0) ?? tables.FirstOrDefault();
                resolvedFocus = candidate is not null ? Normalize(candidate.Schema, candidate.Name) : null;
            }

            includedTableNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(resolvedFocus) && tableLookup.TryGetValue(resolvedFocus, out var initialTable))
            {
                var canonicalFocus = Normalize(initialTable.Schema, initialTable.Name);
                includedTableNames.Add(canonicalFocus);

                var queue = new Queue<(string Table, int CurrentHop)>();
                queue.Enqueue((canonicalFocus, 0));

                while (queue.Count > 0)
                {
                    var (curr, currentHop) = queue.Dequeue();
                    if (currentHop < hops)
                    {
                        var neighbors = allEdges
                            .Where(e => e.FromTable.Equals(curr, StringComparison.OrdinalIgnoreCase))
                            .Select(e => e.ToTable)
                            .Concat(allEdges.Where(e => e.ToTable.Equals(curr, StringComparison.OrdinalIgnoreCase)).Select(e => e.FromTable));

                        foreach (var n in neighbors)
                        {
                            if (tableLookup.TryGetValue(n, out var neighborObj))
                            {
                                var neighborCanon = Normalize(neighborObj.Schema, neighborObj.Name);
                                if (includedTableNames.Add(neighborCanon))
                                {
                                    queue.Enqueue((neighborCanon, currentHop + 1));
                                }
                            }
                        }
                    }
                }
            }
            else
            {
                includedTableNames = tables.Select(t => Normalize(t.Schema, t.Name)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            }
        }

        // Filter nodes
        var filteredTables = tables.Where(t => includedTableNames.Contains(Normalize(t.Schema, t.Name))).ToList();
        var nodes = new List<ErTableNode>();

        foreach (var t in filteredTables)
        {
            var full = Normalize(t.Schema, t.Name);
            var fkCols = t.ForeignKeys.SelectMany(f => f.Columns.Select(c => c.Column)).ToHashSet(StringComparer.OrdinalIgnoreCase);

            var columns = new List<ErColumnDto>();
            if (t.ColumnDetails.Count > 0)
            {
                foreach (var c in t.ColumnDetails)
                {
                    var isPk = c.IsIdentity || c.Name.Equals("Id", StringComparison.OrdinalIgnoreCase) || c.Name.Equals($"{t.Name}Id", StringComparison.OrdinalIgnoreCase);
                    var isFk = fkCols.Contains(c.Name);
                    columns.Add(new ErColumnDto(c.Name, c.DataType ?? "varchar", isPk, isFk, c.Nullable));
                }
            }
            else
            {
                foreach (var cName in t.Columns)
                {
                    var isPk = cName.Equals("Id", StringComparison.OrdinalIgnoreCase) || cName.Equals($"{t.Name}Id", StringComparison.OrdinalIgnoreCase);
                    var isFk = fkCols.Contains(cName);
                    columns.Add(new ErColumnDto(cName, "text", isPk, isFk, false));
                }
            }

            nodes.Add(new ErTableNode(t.Schema, t.Name, full, columns));
        }

        var edges = allEdges
            .Where(e => includedTableNames.Contains(e.FromTable) && includedTableNames.Contains(e.ToTable))
            .ToList();

        return new ErDiagramData(nodes, edges, resolvedFocus, hops, fullSchema);
    }
}

public sealed class TokenService(SymmetricSecurityKey key, IDbContextFactory<ApplicationDbContext> factory)
{
    public static readonly TimeSpan AccessLifetime = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan RefreshLifetime = TimeSpan.FromHours(8);
    private readonly SymmetricSecurityKey _key = key;

    public static SymmetricSecurityKey BuildKey(IConfiguration config, IHostEnvironment? environment = null)
    {
        var configured = config["Jwt:Key"];
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return new SymmetricSecurityKey(SHA512.HashData(Encoding.UTF8.GetBytes(configured)));
        }

        var keyDirectory = config["DataProtection:KeyPath"];
        var directory = !string.IsNullOrWhiteSpace(keyDirectory)
            ? keyDirectory
            : (environment is not null ? Path.Combine(environment.ContentRootPath, "App_Data") : null);

        if (!string.IsNullOrWhiteSpace(directory))
        {
            try
            {
                Directory.CreateDirectory(directory);
                var keyFileName = (environment?.IsDevelopment() ?? false) ? "dev-jwt.key" : "jwt.key";
                var path = Path.Combine(directory, keyFileName);
                if (!File.Exists(path))
                {
                    File.WriteAllText(path, Convert.ToBase64String(RandomNumberGenerator.GetBytes(64)));
                }
                var bytes = Convert.FromBase64String(File.ReadAllText(path).Trim());
                if (bytes.Length >= 32)
                {
                    return new SymmetricSecurityKey(bytes);
                }
            }
            catch
            {
                // Fall back to ephemeral bytes if storage is not accessible
            }
        }

        return new SymmetricSecurityKey(RandomNumberGenerator.GetBytes(64));
    }

    public SymmetricSecurityKey Key => _key;
    public const string Issuer = "DbAccessManager";

    public string CreateAccessToken(ApplicationUser user, IEnumerable<string> roles, string? tenantSlug = null, Guid? tenantId = null)
    {
        var claims = new List<Claim>
        {
            new(JwtRegisteredClaimNames.Sub, user.Id),
            new(ClaimTypes.NameIdentifier, user.Id),
            new(ClaimTypes.Name, user.UserName ?? user.Email ?? user.Id)
        };
        if (!string.IsNullOrEmpty(tenantSlug)) claims.Add(new Claim("tenant_slug", tenantSlug));
        if (tenantId.HasValue && tenantId.Value != Guid.Empty) claims.Add(new Claim("tenant_id", tenantId.Value.ToString()));
        claims.AddRange(roles.Select(r => new Claim(ClaimTypes.Role, r)));
        var token = new JwtSecurityToken(Issuer, Issuer, claims, expires: DateTime.UtcNow.Add(AccessLifetime),
            signingCredentials: new SigningCredentials(_key, SecurityAlgorithms.HmacSha256));
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    public async Task<string> CreateRefreshTokenAsync(string userId)
    {
        var raw = Convert.ToBase64String(RandomNumberGenerator.GetBytes(48));
        await using var db = await factory.CreateDbContextAsync();
        db.RefreshTokens.Add(new RefreshToken { UserId = userId, TokenHash = CryptoService.Sha256(raw), ExpiresAt = DateTimeOffset.UtcNow.Add(RefreshLifetime) });
        await db.SaveChangesAsync();
        return raw;
    }

    // Rotates a refresh token; reuse of a revoked token revokes the user's whole token family.
    public async Task<(string UserId, string NewRefresh)?> RotateAsync(string raw)
    {
        var hash = CryptoService.Sha256(raw);
        await using var db = await factory.CreateDbContextAsync();
        var token = await db.RefreshTokens.FirstOrDefaultAsync(t => t.TokenHash == hash);
        if (token is null) return null;
        if (token.RevokedAt is not null)
        {
            await db.RefreshTokens.Where(t => t.UserId == token.UserId && t.RevokedAt == null)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.RevokedAt, DateTimeOffset.UtcNow));
            return null;
        }
        if (token.ExpiresAt < DateTimeOffset.UtcNow) return null;
        var next = Convert.ToBase64String(RandomNumberGenerator.GetBytes(48));
        var nextHash = CryptoService.Sha256(next);
        token.RevokedAt = DateTimeOffset.UtcNow;
        token.ReplacedByHash = nextHash;
        db.RefreshTokens.Add(new RefreshToken { UserId = token.UserId, TokenHash = nextHash, ExpiresAt = token.ExpiresAt });
        await db.SaveChangesAsync();
        return (token.UserId, next);
    }

    public async Task RevokeAsync(string raw)
    {
        var hash = CryptoService.Sha256(raw);
        await using var db = await factory.CreateDbContextAsync();
        await db.RefreshTokens.Where(t => t.TokenHash == hash && t.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.RevokedAt, DateTimeOffset.UtcNow));
    }
}

public sealed class ClientInfoCircuitHandler(IHttpContextAccessor accessor, ClientInfo info) : CircuitHandler
{
    public override Task OnCircuitOpenedAsync(Circuit circuit, CancellationToken cancellationToken)
    {
        var ctx = accessor.HttpContext;
        if (ctx is not null)
        {
            info.Ip = ctx.Connection.RemoteIpAddress?.ToString();
            info.UserAgent = ctx.Request.Headers.UserAgent.ToString();
        }
        return Task.CompletedTask;
    }
}

public sealed class MaintenanceSignal
{
    private readonly System.Threading.Channels.Channel<bool> _channel =
        System.Threading.Channels.Channel.CreateBounded<bool>(new System.Threading.Channels.BoundedChannelOptions(1)
        {
            FullMode = System.Threading.Channels.BoundedChannelFullMode.DropWrite
        });

    public void TriggerAutoRun() => _channel.Writer.TryWrite(true);

    public async Task<bool> WaitAsync(TimeSpan timeout, CancellationToken ct)
    {
        using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        delayCts.CancelAfter(timeout);
        try
        {
            if (await _channel.Reader.WaitToReadAsync(delayCts.Token))
            {
                while (_channel.Reader.TryRead(out _)) { }
                return true;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return false;
        }
        return false;
    }
}

public sealed class MaintenanceWorker(
    IServiceScopeFactory scopes,
    ILogger<MaintenanceWorker> logger,
    MaintenanceSignal? signal = null) : BackgroundService
{
    private static readonly TimeSpan PeriodicMaintenanceInterval = TimeSpan.FromMinutes(60);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken);
        try { await TickAsync(runMaintenance: true, runAutoScripts: true, stoppingToken); }
        catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogError(ex, "Maintenance tick failed"); }

        while (!stoppingToken.IsCancellationRequested)
        {
            var autoRunTriggered = false;
            try
            {
                if (signal is not null)
                {
                    autoRunTriggered = await signal.WaitAsync(PeriodicMaintenanceInterval, stoppingToken);
                }
                else
                {
                    await Task.Delay(PeriodicMaintenanceInterval, stoppingToken);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }

            try
            {
                await TickAsync(runMaintenance: !autoRunTriggered, runAutoScripts: true, stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Maintenance tick failed");
            }
        }
    }

    internal async Task TickAsync(bool runMaintenance, bool runAutoScripts, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<ApplicationDbContext>>();
        var notifications = scope.ServiceProvider.GetRequiredService<NotificationService>();
        var settings = scope.ServiceProvider.GetRequiredService<SettingsService>();
        var requests = scope.ServiceProvider.GetRequiredService<RequestService>();
        var audit = scope.ServiceProvider.GetRequiredService<AuditService>();
        var now = DateTimeOffset.UtcNow;
        await using var db = await factory.CreateDbContextAsync(ct);

        if (runMaintenance)
        {
            var isRelational = db.Database.IsRelational();
            var isSqlite = db.Database.ProviderName?.Contains("Sqlite", StringComparison.OrdinalIgnoreCase) == true;
            var reminderWindow = now.AddHours(await settings.GetIntAsync("ExpiryReminderHours"));

            if (isRelational && !isSqlite)
            {
                var soon = await db.PermissionGrants.AsNoTracking()
                    .Where(g => g.UserId != null && g.EndsAt != null && g.EndsAt > now && g.EndsAt <= reminderWindow && g.ReminderSentAt == null)
                    .Select(g => new { g.Id, g.TenantId, UserId = g.UserId!, EndsAt = g.EndsAt!.Value })
                    .ToListAsync(ct);

                if (soon.Count > 0)
                {
                    foreach (var group in soon.GroupBy(g => new { g.UserId, g.TenantId }))
                    {
                        var earliest = group.Min(x => x.EndsAt);
                        await notifications.NotifyTemplatedAsync(
                            group.Key.UserId,
                            "Access expiring soon",
                            $"{group.Count()} permission(s) expire by {earliest:u}. Request an extension if needed.",
                            EmailTemplateKeys.AccessExpiringSoon,
                            new Dictionary<string, string>
                            {
                                ["GrantCount"] = group.Count().ToString(),
                                ["EarliestExpiry"] = earliest.ToString("yyyy-MM-dd HH:mm:ss'Z'")
                            },
                            "/access",
                            explicitTenantId: group.Key.TenantId);
                    }
                    var soonIds = soon.Select(s => s.Id).ToList();
                    await db.PermissionGrants.Where(g => soonIds.Contains(g.Id))
                        .ExecuteUpdateAsync(s => s.SetProperty(g => g.ReminderSentAt, now), ct);
                }

                var purgedCount = await db.PermissionGrants
                    .Where(g => g.EndsAt != null && g.EndsAt <= now.AddDays(-1))
                    .ExecuteDeleteAsync(ct);
                if (purgedCount > 0)
                {
                    await audit.TryWriteAsync(null, "System", "PurgeExpiredGrants", "Success", $"{purgedCount} grants removed");
                }

                var staleRequests = await db.AccessRequests.IgnoreQueryFilters().AsNoTracking()
                    .Where(r => r.Status == RequestStatus.Pending && r.CreatedAt < now.AddDays(-14))
                    .Select(r => new { r.Id, r.TenantId, r.RequesterId, r.DatabaseId, r.Permissions, r.Schema, r.ObjectName, r.CreatedAt })
                    .ToListAsync(ct);

                if (staleRequests.Count > 0)
                {
                    var staleIds = staleRequests.Select(s => s.Id).ToList();
                    await db.AccessRequests.IgnoreQueryFilters()
                        .Where(r => staleIds.Contains(r.Id))
                        .ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, RequestStatus.Expired), ct);

                    var dbNames = await db.ManagedDatabases.IgnoreQueryFilters().AsNoTracking()
                        .Where(d => staleRequests.Select(s => s.DatabaseId).Contains(d.Id))
                        .ToDictionaryAsync(d => d.Id, d => d.Name, ct);

                    foreach (var stale in staleRequests)
                    {
                        var dbName = dbNames.GetValueOrDefault(stale.DatabaseId, stale.DatabaseId.ToString());
                        await notifications.NotifyTemplatedAsync(
                            stale.RequesterId,
                            "Access request expired",
                            $"Your pending access request on {dbName} expired after 14 days without review.",
                            EmailTemplateKeys.AccessRequestExpired,
                            new Dictionary<string, string>
                            {
                                ["DatabaseName"] = dbName,
                                ["Permissions"] = stale.Permissions,
                                ["Scope"] = ObjectScope.Format(stale.Schema, stale.ObjectName),
                                ["SubmittedAt"] = stale.CreatedAt.ToString("yyyy-MM-dd HH:mm:ss'Z'")
                            },
                            "/access",
                            broadcastWebhook: false,
                            explicitTenantId: stale.TenantId);
                    }
                }
            }
            else
            {
                var soon = await db.PermissionGrants
                    .Where(g => g.UserId != null && g.EndsAt != null && g.ReminderSentAt == null)
                    .ToListAsync(ct);
                var dueSoon = soon.Where(g => g.EndsAt > now && g.EndsAt <= reminderWindow).ToList();
                foreach (var group in dueSoon.GroupBy(g => new { UserId = g.UserId!, g.TenantId }))
                {
                    var earliest = group.Min(x => x.EndsAt!.Value);
                    await notifications.NotifyTemplatedAsync(
                        group.Key.UserId,
                        "Access expiring soon",
                        $"{group.Count()} permission(s) expire by {earliest:u}. Request an extension if needed.",
                        EmailTemplateKeys.AccessExpiringSoon,
                        new Dictionary<string, string>
                        {
                            ["GrantCount"] = group.Count().ToString(),
                            ["EarliestExpiry"] = earliest.ToString("yyyy-MM-dd HH:mm:ss'Z'")
                        },
                        "/access",
                        explicitTenantId: group.Key.TenantId);
                    foreach (var grant in group) grant.ReminderSentAt = now;
                }

                var expiredCandidates = await db.PermissionGrants.Where(g => g.EndsAt != null).ToListAsync(ct);
                var expired = expiredCandidates.Where(g => g.EndsAt <= now.AddDays(-1)).ToList();
                if (expired.Count > 0)
                {
                    db.PermissionGrants.RemoveRange(expired);
                    await audit.TryWriteAsync(null, "System", "PurgeExpiredGrants", "Success", $"{expired.Count} grants removed");
                }

                var pending = await db.AccessRequests.IgnoreQueryFilters().Where(r => r.Status == RequestStatus.Pending).ToListAsync(ct);
                var expiredReqs = pending.Where(r => r.CreatedAt < now.AddDays(-14)).ToList();
                foreach (var r in expiredReqs)
                {
                    r.Status = RequestStatus.Expired;
                }
                await db.SaveChangesAsync(ct);

                foreach (var r in expiredReqs)
                {
                    var dbName = await db.ManagedDatabases.IgnoreQueryFilters().AsNoTracking()
                        .Where(d => d.Id == r.DatabaseId).Select(d => d.Name).FirstOrDefaultAsync(ct) ?? r.DatabaseId.ToString();
                    await notifications.NotifyTemplatedAsync(
                        r.RequesterId,
                        "Access request expired",
                        $"Your pending access request on {dbName} expired after 14 days without review.",
                        EmailTemplateKeys.AccessRequestExpired,
                        new Dictionary<string, string>
                        {
                            ["DatabaseName"] = dbName,
                            ["Permissions"] = r.Permissions,
                            ["Scope"] = r.TargetScope,
                            ["SubmittedAt"] = r.CreatedAt.ToString("yyyy-MM-dd HH:mm:ss'Z'")
                        },
                        "/access",
                        broadcastWebhook: false,
                        explicitTenantId: r.TenantId);
                }
            }

            // Account expiration reminders (throttled per user+expiry window)
            var expiringUsers = await db.Users.AsNoTracking()
                .Where(u => u.IsActive && u.ExpiresAt != null && u.ExpiresAt > now && u.ExpiresAt <= reminderWindow)
                .Select(u => new { u.Id, u.ExpiresAt })
                .ToListAsync(ct);
            foreach (var u in expiringUsers)
            {
                await notifications.NotifyTemplatedAsync(
                    u.Id,
                    "Account expiring soon",
                    $"Your Query Gate account expires on {u.ExpiresAt:u}. Contact an administrator if you need an extension.",
                    EmailTemplateKeys.AccountExpiringSoon,
                    new Dictionary<string, string>
                    {
                        ["ExpiresAt"] = u.ExpiresAt!.Value.ToString("yyyy-MM-dd HH:mm:ss'Z'")
                    },
                    "/Account/Login",
                    broadcastWebhook: false,
                    cooldownKey: $"acct-exp:{u.Id}:{u.ExpiresAt.Value.UtcDateTime:yyyyMMddHH}",
                    cooldown: TimeSpan.FromHours(24));
            }
        }

        if (runAutoScripts)
        {
            var due = await db.ScriptRequests.AsNoTracking()
                .Where(r => r.Status == RequestStatus.Approved && r.AutoRun)
                .Select(r => new { r.Id, r.RequesterId })
                .ToListAsync(ct);
            foreach (var item in due)
            {
                var actor = new Actor(item.RequesterId, "System", null, "MaintenanceWorker");
                await requests.RunApprovedScriptAsync(actor, item.Id, "System");
            }
        }
    }
}
