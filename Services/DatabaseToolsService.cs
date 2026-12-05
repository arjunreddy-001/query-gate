using DbAccessManager.Data;
using DbAccessManager.Security;
using DbAccessManager.Services.Providers;
using Microsoft.EntityFrameworkCore;

namespace DbAccessManager.Services;

public sealed class DatabaseToolsService(
    IDbContextFactory<ApplicationDbContext> factory,
    CryptoService crypto,
    DatabaseProviderFactory providers,
    PermissionService permissions,
    AuditService audit,
    IDatabaseCache? databaseCache = null)
{
    public async Task<(DatabaseEngine Engine, List<TableIndexInfo> Indexes)> GetIndexesAsync(
        Actor actor,
        Guid databaseId,
        string? schema = null,
        string? tableName = null,
        CancellationToken ct = default)
    {
        var (database, connStr, roleRules) = await AuthorizeAndLoadAsync(actor, databaseId, isAdminStorageCall: false, ct);
        if (!string.IsNullOrWhiteSpace(tableName) && !IsObjectAllowed(database, roleRules, schema, tableName))
        {
            throw new UnauthorizedAccessException($"Access to '{ObjectScope.Format(schema, tableName)}' is restricted by object policy.");
        }

        var provider = providers.GetProvider(database.Engine);
        var indexes = await provider.GetIndexesAsync(connStr, schema, tableName, ct);
        var filtered = indexes.Where(ix => IsObjectAllowed(database, roleRules, ix.Schema, ix.TableName)).ToList();

        await audit.TryWriteAsync(actor, "Metadata", "InspectIndexes", "Success",
            string.IsNullOrWhiteSpace(tableName) ? $"All tables ({filtered.Count} indexes)" : $"{ObjectScope.Format(schema, tableName)} ({filtered.Count} indexes)",
            database.Id, database.Name);

        return (database.Engine, filtered);
    }

    public async Task<(DatabaseEngine Engine, List<MissingIndexRecommendation> Recommendations)> FindMissingIndexesAsync(
        Actor actor,
        Guid databaseId,
        string? schema = null,
        string? tableName = null,
        CancellationToken ct = default)
    {
        var (database, connStr, roleRules) = await AuthorizeAndLoadAsync(actor, databaseId, isAdminStorageCall: false, ct);
        if (!string.IsNullOrWhiteSpace(tableName) && !IsObjectAllowed(database, roleRules, schema, tableName))
        {
            throw new UnauthorizedAccessException($"Access to '{ObjectScope.Format(schema, tableName)}' is restricted by object policy.");
        }

        var provider = providers.GetProvider(database.Engine);
        var recs = await provider.FindMissingIndexesAsync(connStr, schema, tableName, ct);
        var filtered = recs.Where(r => IsObjectAllowed(database, roleRules, r.Schema, r.TableName)).ToList();

        await audit.TryWriteAsync(actor, "Metadata", "FindMissingIndexes", "Success",
            string.IsNullOrWhiteSpace(tableName) ? $"Database scan ({filtered.Count} recommendations)" : $"{ObjectScope.Format(schema, tableName)} ({filtered.Count} recommendations)",
            database.Id, database.Name);

        return (database.Engine, filtered);
    }

    public async Task<string?> GetGuardedObjectScriptAsync(
        Actor actor,
        Guid databaseId,
        string schema,
        string objectName,
        string objectType,
        ScriptMode mode,
        string? columnName = null,
        CancellationToken ct = default)
    {
        var (database, connStr, roleRules) = await AuthorizeAndLoadAsync(actor, databaseId, isAdminStorageCall: false, ct);
        if (!IsObjectAllowed(database, roleRules, schema, objectName))
        {
            throw new UnauthorizedAccessException($"Access to '{ObjectScope.Format(schema, objectName)}' is restricted by object policy.");
        }

        var provider = providers.GetProvider(database.Engine);
        var script = await provider.GetGuardedObjectScriptAsync(connStr, schema, objectName, objectType, mode, columnName, ct);

        await audit.TryWriteAsync(actor, "Metadata", "FetchGuardedScript", script is null ? "NotFound" : "Success",
            $"{objectType} {ObjectScope.Format(schema, objectName)}" + (string.IsNullOrEmpty(columnName) ? "" : $".{columnName}") + $" ({mode})",
            database.Id, database.Name);

        return script;
    }

    public async Task<(DatabaseEngine Engine, List<TableStorageInfo> Tables)> GetTableStorageAsync(
        Actor actor,
        Guid databaseId,
        CancellationToken ct = default)
    {
        var (database, connStr, _) = await AuthorizeAndLoadAsync(actor, databaseId, isAdminStorageCall: true, ct);
        var provider = providers.GetProvider(database.Engine);
        var tables = await provider.GetTableStorageAsync(connStr, ct);

        await audit.TryWriteAsync(actor, "Metadata", "InspectTableStorage", "Success",
            $"{tables.Count} tables inspected", database.Id, database.Name);

        return (database.Engine, tables);
    }

    public async Task<List<TableIndexInfo>> GetTableIndexesForStorageAsync(
        Actor actor,
        Guid databaseId,
        string schema,
        string tableName,
        CancellationToken ct = default)
    {
        var (database, connStr, _) = await AuthorizeAndLoadAsync(actor, databaseId, isAdminStorageCall: true, ct);
        var provider = providers.GetProvider(database.Engine);
        return await provider.GetIndexesAsync(connStr, schema, tableName, ct);
    }

    private async Task<(ManagedDatabase Database, string ConnStr, List<DatabaseRoleScopeRule> RoleRules)> AuthorizeAndLoadAsync(
        Actor actor,
        Guid databaseId,
        bool isAdminStorageCall,
        CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        ManagedDatabase? database = null;
        string connStr;

        CachedDatabaseDescriptor? dbDesc = databaseCache != null ? await databaseCache.GetAsync(databaseId) : null;
        if (dbDesc is not null)
        {
            var tenantMatch = db.CurrentTenantId is null || dbDesc.TenantId == db.CurrentTenantId || dbDesc.IsSystemDatabase;
            if (!tenantMatch || !dbDesc.IsActive)
            {
                throw new InvalidOperationException("Database not found or disabled.");
            }
            database = new ManagedDatabase
            {
                Id = dbDesc.Id,
                TenantId = dbDesc.TenantId,
                Name = dbDesc.Name,
                Environment = dbDesc.Environment,
                Engine = dbDesc.Engine,
                IsActive = dbDesc.IsActive,
                IsSystemDatabase = dbDesc.IsSystemDatabase,
                IncludedObjects = dbDesc.IncludedObjects,
                ExcludedObjects = dbDesc.ExcludedObjects,
                EncryptedConnectionString = ""
            };
            connStr = dbDesc.DecryptedConnectionString;
        }
        else
        {
            database = await db.ManagedDatabases.IgnoreQueryFilters().AsNoTracking()
                .FirstOrDefaultAsync(d => d.Id == databaseId && d.IsActive && (db.CurrentTenantId == null || d.TenantId == db.CurrentTenantId || d.IsSystemDatabase), ct)
                ?? throw new InvalidOperationException("Database not found or disabled.");
            connStr = crypto.Decrypt(database.EncryptedConnectionString);
        }

        if (isAdminStorageCall)
        {
            return (database, connStr, []);
        }

        var accessible = await permissions.GetAccessibleDatabasesAsync(actor.UserId, includeDisabled: false);
        if (!accessible.Any(d => d.Id == databaseId))
        {
            throw new UnauthorizedAccessException("You do not have access to this database.");
        }

        var (roleIds, _) = await permissions.GetUserRolesAsync(db, actor.UserId);
        var roleRules = await permissions.GetRoleScopeRulesAsync(db, database.Id, roleIds);
        return (database, connStr, roleRules);
    }

    private static bool IsObjectAllowed(ManagedDatabase database, List<DatabaseRoleScopeRule> roleRules, string? schema, string objectName)
    {
        if (string.IsNullOrWhiteSpace(objectName)) return true;

        if (!string.IsNullOrWhiteSpace(database.ExcludedObjects))
        {
            var dbExcluded = ObjectScope.ParseList(database.ExcludedObjects);
            if (ObjectScope.MatchesAny(dbExcluded, schema, objectName)) return false;
        }

        if (!string.IsNullOrWhiteSpace(database.IncludedObjects))
        {
            var dbIncluded = ObjectScope.ParseList(database.IncludedObjects);
            if (!dbIncluded.Contains("*") && !ObjectScope.MatchesAny(dbIncluded, schema, objectName)) return false;
        }

        if (roleRules.Count > 0)
        {
            foreach (var rr in roleRules.Where(r => !string.IsNullOrWhiteSpace(r.ExcludedObjects)))
            {
                if (ObjectScope.MatchesAny(ObjectScope.ParseList(rr.ExcludedObjects), schema, objectName))
                    return false;
            }

            var rulesWithInc = roleRules
                .Where(r => !string.IsNullOrWhiteSpace(r.IncludedObjects) && !ObjectScope.ParseList(r.IncludedObjects).Contains("*"))
                .ToList();
            if (rulesWithInc.Count > 0 && rulesWithInc.Count == roleRules.Count)
            {
                var anyInc = rulesWithInc.Any(rr => ObjectScope.MatchesAny(ObjectScope.ParseList(rr.IncludedObjects), schema, objectName));
                if (!anyInc) return false;
            }
        }

        return true;
    }
}
