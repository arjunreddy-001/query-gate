using DbAccessManager.Data;
using DbAccessManager.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Npgsql;
using NpgsqlTypes;

namespace DbAccessManager.Services;

public sealed record DailyTrendPoint(
    DateOnly Date,
    int SuccessCount,
    int DeniedCount,
    int ErrorCount,
    long AvgLatencyMs)
{
    public int Total => SuccessCount + DeniedCount + ErrorCount;
}

public sealed record BreakdownSegment(
    string Label,
    int Count,
    string Tone);

public sealed record ExecutionMetricsSummary(
    int Total,
    int Last24h,
    int SuccessCount,
    int DeniedCount,
    int ErrorCount,
    double SuccessRate,
    double DenialRate,
    long AvgLatencyMs,
    long P95LatencyMs,
    long TotalRows);

public sealed record UserDatabaseAccessSummary(
    Guid DatabaseId,
    string Name,
    string Environment,
    DatabaseEngine Engine,
    bool CanRead,
    bool CanWrite,
    bool CanExport,
    bool CanUnmask,
    bool? IsOnline,
    long? HealthLatencyMs);

public sealed record UserTopDatabaseRow(
    Guid DatabaseId,
    string Name,
    string Environment,
    DatabaseEngine Engine,
    int QueryCount,
    int DeniedOrErrorCount,
    long AvgLatencyMs);

public sealed record ExpiringGrantInfo(
    Guid DatabaseId,
    string DatabaseName,
    string PermissionCode,
    string Scope,
    DateTimeOffset EndsAt,
    bool ExpiringWithin24h);

public sealed record DeniedQueryHint(
    long AuditId,
    DateTimeOffset Timestamp,
    string DatabaseName,
    string Reason);

public sealed record UserInsightsDto(
    int WindowDays,
    DateTimeOffset GeneratedAt,
    ExecutionMetricsSummary Executions,
    IReadOnlyList<DailyTrendPoint> DailyTrend,
    IReadOnlyList<UserDatabaseAccessSummary> DatabaseAccess,
    IReadOnlyList<UserTopDatabaseRow> TopDatabases,
    IReadOnlyList<ExpiringGrantInfo> ExpiringGrants,
    IReadOnlyList<DeniedQueryHint> RecentDenials,
    int ActiveGrantCount,
    int ExpiringWithin24hCount,
    int PendingAccessRequests,
    int PendingScriptRequests,
    int PersonalSavedQueries,
    int SharedSavedQueries);

public sealed record AdminUserActivityRow(
    string UserId,
    string UserDisplay,
    int TotalQueries,
    int SuccessCount,
    int DeniedCount,
    int ErrorCount,
    double SuccessRate,
    long AvgLatencyMs,
    DateTimeOffset? LastExecutedAt);

public sealed record AdminDatabaseHotspotRow(
    Guid DatabaseId,
    string Name,
    string Environment,
    DatabaseEngine Engine,
    bool IsActive,
    bool? IsOnline,
    long HealthLatencyMs,
    int? ActiveConnections,
    int? MaxConnections,
    int? BlockedQueries,
    int? InFlightQueries,
    int QueryCount,
    int DeniedCount,
    int ErrorCount,
    double ErrorRate,
    long P95LatencyMs);

public sealed record AdminDenialHotspotRow(
    string Subject,
    string Detail,
    int Count);

public sealed record HighRiskExposureSummary(
    int UnmaskGrants,
    int DynamicSqlGrants,
    int LinkedServerGrants,
    int XpCmdShellGrants,
    int DestructiveDdlGrants,
    int ExpiringWithin48hGrants)
{
    public int TotalHighRiskGrants => UnmaskGrants + DynamicSqlGrants + LinkedServerGrants + XpCmdShellGrants + DestructiveDdlGrants;
}

public sealed record UserHygieneSummary(
    int TotalMembers,
    int ActiveUsers,
    int InactiveUsers,
    int LockedUsers,
    int ExpiringWithin7dUsers,
    int MustChangePasswordUsers);

public sealed record ApprovalSlaSummary(
    int PendingAccessRequests,
    int PendingScriptRequests,
    int ApprovedAwaitingRunScripts,
    int TotalPending,
    double? OldestPendingHours);

public sealed record AdminInsightsDto(
    int WindowDays,
    DateTimeOffset GeneratedAt,
    ExecutionMetricsSummary Executions,
    int MaskedQueryCount,
    int ExportCount,
    int AppErrors24h,
    int AppWarnings24h,
    int OnlineDatabases,
    int OfflineDatabases,
    int DisabledDatabases,
    IReadOnlyList<DailyTrendPoint> DailyTrend,
    IReadOnlyList<BreakdownSegment> OutcomeBreakdown,
    IReadOnlyList<AdminUserActivityRow> TopUsers,
    IReadOnlyList<AdminDatabaseHotspotRow> DatabaseHotspots,
    IReadOnlyList<AdminDenialHotspotRow> DenialHotspots,
    HighRiskExposureSummary HighRiskExposure,
    UserHygieneSummary UserHygiene,
    ApprovalSlaSummary ApprovalSla);

public sealed record WorkspaceInsightRow(
    Guid TenantId,
    string Name,
    string Slug,
    string? Plan,
    bool IsActive,
    int TotalDbs,
    int OnlineDbs,
    int OfflineDbs,
    int? MaxDatabases,
    int MemberCount,
    int? MaxUsers,
    int QueryCount,
    int DeniedCount,
    int ErrorCount,
    double DenialRate,
    long AvgLatencyMs,
    long P95LatencyMs,
    int PendingApprovals,
    int Errors24h,
    DateTimeOffset? LastActivityAt);

public sealed record PlatformAlertItem(
    string Severity,
    string TenantName,
    string TenantSlug,
    string Title,
    string Detail,
    string ActionUrl);

public sealed record PlatformInsightsDto(
    int WindowDays,
    DateTimeOffset GeneratedAt,
    int TotalWorkspaces,
    int ActiveWorkspaces,
    int TotalGlobalUsers,
    int ActiveGlobalUsers,
    int LockedGlobalUsers,
    int SuperAdminCount,
    int TotalDatabases,
    int OnlineDatabases,
    int OfflineDatabases,
    int DisabledDatabases,
    int CustomDomainCount,
    bool MaintenanceMode,
    bool DomainAllowlistEnforced,
    int PlatformAuditEventsWindow,
    int GlobalAppErrors24h,
    ExecutionMetricsSummary Executions,
    IReadOnlyList<DailyTrendPoint> DailyTrend,
    IReadOnlyList<BreakdownSegment> EngineBreakdown,
    IReadOnlyList<WorkspaceInsightRow> Workspaces,
    IReadOnlyList<PlatformAlertItem> Alerts);

public sealed class InsightsService(
    IDbContextFactory<ApplicationDbContext> factory,
    HealthMonitorService healthMonitor,
    PermissionService permissions,
    SettingsService settings,
    IMemoryCache? cache = null)
{
    private static readonly TimeSpan CacheDuration = TimeSpan.FromSeconds(30);

    private sealed record ExecutionSample(
        long Id,
        Guid TenantId,
        string? UserId,
        string? UserName,
        Guid? DatabaseId,
        string? DatabaseName,
        string Category,
        string Action,
        string Outcome,
        long DurationMs,
        long RowsReturned,
        long RowsAffected,
        string? Details,
        DateTimeOffset Timestamp);

    public async Task<UserInsightsDto> GetUserInsightsAsync(
        string userId,
        int days = 7,
        bool bypassCache = false,
        CancellationToken ct = default)
    {
        days = Math.Clamp(days, 1, 90);
        await using var db = await factory.CreateDbContextAsync(ct);
        var tenantId = db.CurrentTenantId ?? Guid.Empty;
        var cacheKey = $"insights:user:{tenantId}:{userId}:{days}";

        if (!bypassCache && cache is not null && cache.TryGetValue(cacheKey, out UserInsightsDto? cached) && cached is not null)
        {
            return cached;
        }

        var now = DateTimeOffset.UtcNow;
        var since = now.Date.AddDays(-(days - 1));
        var sinceOffset = new DateTimeOffset(since, TimeSpan.Zero);

        var accessibleDbs = await permissions.GetAccessibleDatabasesAsync(userId);
        var dbAccessList = new List<UserDatabaseAccessSummary>(accessibleDbs.Count);
        foreach (var d in accessibleDbs)
        {
            var rules = await permissions.GetRulesAsync(db, userId, d.Id);
            var canRead = permissions.Resolve(Perm.Select, rules);
            var canWrite = Perm.Writes.Any(w => permissions.Resolve(w, rules));
            var canExport = permissions.Resolve(Perm.Export, rules);
            var canUnmask = permissions.Resolve(Perm.Unmask, rules);
            var health = healthMonitor.Get(d.Id);
            dbAccessList.Add(new UserDatabaseAccessSummary(
                d.Id,
                d.Name,
                d.Environment,
                d.Engine,
                canRead,
                canWrite,
                canExport,
                canUnmask,
                health?.IsOnline,
                health?.LatencyMs));
        }

        var allDbNames = await db.ManagedDatabases.IgnoreQueryFilters().AsNoTracking()
            .Where(d => d.TenantId == tenantId || d.IsSystemDatabase)
            .Select(d => new { d.Id, d.Name, d.Environment, d.Engine })
            .ToDictionaryAsync(d => d.Id, d => (d.Id, d.Name, d.Environment, d.Engine), ct);

        ExecutionMetricsSummary execSummary;
        List<DailyTrendPoint> dailyTrend;
        List<UserTopDatabaseRow> topDatabases;
        List<DeniedQueryHint> recentDenials;

        if (db.Database.IsNpgsql())
        {
            var pg = await LoadUserAuditRollupPostgresAsync(db, userId, sinceOffset, days, now, allDbNames, ct);
            execSummary = pg.Summary;
            dailyTrend = pg.Trend;
            topDatabases = pg.TopDatabases;
            recentDenials = pg.RecentDenials;
        }
        else
        {
            var auditRows = await LoadAuditSamplesAsync(db, userId, sinceOffset, ignoreQueryFilters: false, ct);
            var execSamples = auditRows.Where(a => IsExecutionRecord(a.Category, a.Action)).ToList();
            execSummary = SummarizeExecutions(execSamples, now);
            dailyTrend = BuildDailyTrend(execSamples, days, now);

            topDatabases = execSamples
                .Where(s => s.DatabaseId.HasValue && allDbNames.ContainsKey(s.DatabaseId.Value))
                .GroupBy(s => s.DatabaseId!.Value)
                .Select(g =>
                {
                    var info = allDbNames[g.Key];
                    var count = g.Count();
                    var issues = g.Count(x => IsDenied(x.Outcome) || IsError(x.Outcome));
                    var avgMs = count > 0 ? (long)Math.Round(g.Average(x => x.DurationMs)) : 0;
                    return new UserTopDatabaseRow(info.Id, info.Name, info.Environment, info.Engine, count, issues, avgMs);
                })
                .OrderByDescending(r => r.QueryCount)
                .ThenBy(r => r.Name)
                .Take(5)
                .ToList();

            recentDenials = execSamples
                .Where(s => IsDenied(s.Outcome))
                .Take(5)
                .Select(s => new DeniedQueryHint(
                    s.Id,
                    s.Timestamp,
                    s.DatabaseId.HasValue && allDbNames.TryGetValue(s.DatabaseId.Value, out var dInfo)
                        ? dInfo.Name
                        : (s.DatabaseName ?? "Database"),
                    TruncateReason(s.Details, 120)))
                .ToList();
        }

        var rawGrants = await db.PermissionGrants.AsNoTracking()
            .Where(g => g.UserId == userId && g.EndsAt != null)
            .Select(g => new { g.DatabaseId, g.PermissionCode, g.Schema, g.ObjectName, g.StartsAt, g.EndsAt })
            .ToListAsync(ct);

        var grants = rawGrants
            .Where(g => g.EndsAt!.Value > now && (!g.StartsAt.HasValue || g.StartsAt.Value <= now))
            .ToList();

        var expiringCutoff = now.AddDays(7);
        var expiringGrants = grants
            .Where(g => g.EndsAt!.Value <= expiringCutoff)
            .OrderBy(g => g.EndsAt!.Value)
            .Select(g => new ExpiringGrantInfo(
                g.DatabaseId,
                allDbNames.TryGetValue(g.DatabaseId, out var dInfo) ? dInfo.Name : "Database",
                g.PermissionCode,
                ObjectScope.Format(g.Schema, g.ObjectName),
                g.EndsAt!.Value,
                g.EndsAt!.Value <= now.AddHours(24)))
            .Take(8)
            .ToList();

        var pendingAccess = await db.AccessRequests.CountAsync(r => r.RequesterId == userId && r.Status == RequestStatus.Pending, ct);
        var pendingScripts = await db.ScriptRequests.CountAsync(r => r.RequesterId == userId && r.Status == RequestStatus.Pending, ct);
        var personalSaved = await db.SavedQueries.CountAsync(q => q.UserId == userId, ct);
        var sharedSaved = await db.SavedQueries.CountAsync(q => q.IsShared && q.UserId != userId, ct);

        var dto = new UserInsightsDto(
            days,
            now,
            execSummary,
            dailyTrend,
            dbAccessList,
            topDatabases,
            expiringGrants,
            recentDenials,
            grants.Count,
            grants.Count(g => g.EndsAt!.Value <= now.AddHours(24)),
            pendingAccess,
            pendingScripts,
            personalSaved,
            sharedSaved);

        cache?.Set(cacheKey, dto, CacheDuration);
        return dto;
    }

    public async Task<AdminInsightsDto> GetAdminInsightsAsync(
        int days = 7,
        bool bypassCache = false,
        CancellationToken ct = default)
    {
        days = Math.Clamp(days, 1, 90);
        await using var db = await factory.CreateDbContextAsync(ct);
        var tenantId = db.CurrentTenantId ?? Guid.Empty;
        var cacheKey = $"insights:admin:{tenantId}:{days}";

        if (!bypassCache && cache is not null && cache.TryGetValue(cacheKey, out AdminInsightsDto? cached) && cached is not null)
        {
            return cached;
        }

        var now = DateTimeOffset.UtcNow;
        var since = now.Date.AddDays(-(days - 1));
        var sinceOffset = new DateTimeOffset(since, TimeSpan.Zero);
        var since24h = now.AddHours(-24);

        var databases = await db.ManagedDatabases.AsNoTracking()
            .OrderBy(d => d.Environment)
            .ThenBy(d => d.Name)
            .ToListAsync(ct);

        var memberships = await db.UserTenantMemberships.AsNoTracking().ToListAsync(ct);
        var memberIds = memberships.Select(m => m.UserId).Distinct().ToList();
        var memberUsers = memberIds.Count == 0
            ? []
            : await db.Users.AsNoTracking()
                .Where(u => memberIds.Contains(u.Id))
                .Select(u => new
                {
                    u.Id,
                    u.Email,
                    u.DisplayName,
                    u.IsActive,
                    u.LockoutEnd,
                    u.ExpiresAt,
                    u.MustChangePassword
                })
                .ToListAsync(ct);

        var userDisplayMap = memberUsers.ToDictionary(
            u => u.Id,
            u => !string.IsNullOrWhiteSpace(u.DisplayName) ? u.DisplayName : (u.Email ?? u.Id));

        ExecutionMetricsSummary execSummary;
        List<DailyTrendPoint> dailyTrend;
        int maskedQueryCount;
        int exportCount;
        List<AdminUserActivityRow> topUsers;
        List<AdminDatabaseHotspotRow> hotspots;
        List<AdminDenialHotspotRow> denialHotspots;
        int onlineDbs = 0, offlineDbs = 0, disabledDbs = 0;

        if (db.Database.IsNpgsql())
        {
            var pg = await LoadAdminAuditRollupPostgresAsync(db, sinceOffset, days, now, userDisplayMap, ct);
            execSummary = pg.Summary;
            dailyTrend = pg.Trend;
            maskedQueryCount = pg.MaskedCount;
            exportCount = pg.ExportCount;
            topUsers = pg.TopUsers;
            denialHotspots = pg.DenialHotspots;

            hotspots = new List<AdminDatabaseHotspotRow>(databases.Count);
            foreach (var d in databases)
            {
                var health = d.IsActive ? healthMonitor.Get(d.Id) : null;
                if (!d.IsActive) disabledDbs++;
                else if (health?.IsOnline == true) onlineDbs++;
                else if (health is not null) offlineDbs++;

                pg.ByDatabase.TryGetValue(d.Id, out var dbRollup);
                var qCount = dbRollup?.Total ?? 0;
                var dCount = dbRollup?.Denied ?? 0;
                var eCount = dbRollup?.Errors ?? 0;
                var errRate = qCount > 0 ? Math.Round((dCount + eCount) * 100.0 / qCount, 1) : 0;
                var p95 = dbRollup?.P95Ms ?? 0;

                hotspots.Add(new AdminDatabaseHotspotRow(
                    d.Id, d.Name, d.Environment, d.Engine, d.IsActive,
                    health?.IsOnline, health?.LatencyMs ?? 0,
                    health?.Telemetry?.ActiveConnections, health?.Telemetry?.MaxConnections,
                    health?.Telemetry?.BlockedQueriesCount, health?.Telemetry?.InFlightQueries,
                    qCount, dCount, eCount, errRate, p95));
            }
            hotspots = hotspots
                .OrderByDescending(h => h.QueryCount)
                .ThenByDescending(h => h.ErrorRate)
                .ThenBy(h => h.Name)
                .ToList();
        }
        else
        {
            var auditRows = await LoadAuditSamplesAsync(db, userId: null, sinceOffset, ignoreQueryFilters: false, ct);

            var execSamples = auditRows.Where(a => IsExecutionRecord(a.Category, a.Action)).ToList();
            execSummary = SummarizeExecutions(execSamples, now);
            dailyTrend = BuildDailyTrend(execSamples, days, now);

            maskedQueryCount = execSamples.Count(s => s.Details is not null && s.Details.StartsWith("[Masked:", StringComparison.OrdinalIgnoreCase));
            exportCount = auditRows.Count(a => string.Equals(a.Category, "Export", StringComparison.OrdinalIgnoreCase) && string.Equals(a.Outcome, "Success", StringComparison.OrdinalIgnoreCase));

            topUsers = execSamples
                .Where(s => !string.IsNullOrEmpty(s.UserId))
                .GroupBy(s => s.UserId!)
                .Select(g =>
                {
                    var total = g.Count();
                    var ok = g.Count(x => IsSuccess(x.Outcome));
                    var denied = g.Count(x => IsDenied(x.Outcome));
                    var err = g.Count(x => IsError(x.Outcome));
                    var avgMs = total > 0 ? (long)Math.Round(g.Average(x => x.DurationMs)) : 0;
                    var rate = total > 0 ? Math.Round(ok * 100.0 / total, 1) : 0;
                    var lastAt = g.Max(x => x.Timestamp);
                    var display = userDisplayMap.TryGetValue(g.Key, out var dName)
                        ? dName
                        : (g.FirstOrDefault(x => !string.IsNullOrWhiteSpace(x.UserName))?.UserName ?? g.Key);
                    return new AdminUserActivityRow(g.Key, display, total, ok, denied, err, rate, avgMs, lastAt);
                })
                .OrderByDescending(u => u.TotalQueries)
                .ThenBy(u => u.UserDisplay)
                .Take(8)
                .ToList();

            var execByDb = execSamples
                .Where(s => s.DatabaseId.HasValue)
                .GroupBy(s => s.DatabaseId!.Value)
                .ToDictionary(g => g.Key, g => g.ToList());

            hotspots = new List<AdminDatabaseHotspotRow>(databases.Count);
            foreach (var d in databases)
            {
                var health = d.IsActive ? healthMonitor.Get(d.Id) : null;
                if (!d.IsActive) disabledDbs++;
                else if (health?.IsOnline == true) onlineDbs++;
                else if (health is not null) offlineDbs++;

                var samples = execByDb.GetValueOrDefault(d.Id) ?? [];
                var qCount = samples.Count;
                var dCount = samples.Count(x => IsDenied(x.Outcome));
                var eCount = samples.Count(x => IsError(x.Outcome));
                var errRate = qCount > 0 ? Math.Round((dCount + eCount) * 100.0 / qCount, 1) : 0;
                var p95 = ComputeP95(samples.Where(x => x.DurationMs > 0).Select(x => x.DurationMs).ToList());

                hotspots.Add(new AdminDatabaseHotspotRow(
                    d.Id, d.Name, d.Environment, d.Engine, d.IsActive,
                    health?.IsOnline, health?.LatencyMs ?? 0,
                    health?.Telemetry?.ActiveConnections, health?.Telemetry?.MaxConnections,
                    health?.Telemetry?.BlockedQueriesCount, health?.Telemetry?.InFlightQueries,
                    qCount, dCount, eCount, errRate, p95));
            }

            hotspots = hotspots
                .OrderByDescending(h => h.QueryCount)
                .ThenByDescending(h => h.ErrorRate)
                .ThenBy(h => h.Name)
                .ToList();

            denialHotspots = execSamples
                .Where(s => IsDenied(s.Outcome))
                .GroupBy(s => new
                {
                    Subject = !string.IsNullOrWhiteSpace(s.UserName) ? s.UserName! : (s.UserId ?? "Unknown"),
                    Detail = TruncateReason(s.Details, 90)
                })
                .Select(g => new AdminDenialHotspotRow(g.Key.Subject, g.Key.Detail, g.Count()))
                .OrderByDescending(x => x.Count)
                .Take(6)
                .ToList();
        }

        var outcomeBreakdown = new List<BreakdownSegment>
        {
            new("Success", execSummary.SuccessCount, "ok"),
            new("Denied", execSummary.DeniedCount, "warn"),
            new("Failed / Timeout", execSummary.ErrorCount, "bad")
        };

        var rawActiveGrants = await db.PermissionGrants.AsNoTracking()
            .Where(g => g.Effect == PermissionEffect.Allow)
            .Select(g => new { g.PermissionCode, g.StartsAt, g.EndsAt })
            .ToListAsync(ct);

        var activeGrants = rawActiveGrants
            .Where(g => (!g.EndsAt.HasValue || g.EndsAt.Value > now) && (!g.StartsAt.HasValue || g.StartsAt.Value <= now))
            .ToList();

        var highRisk = new HighRiskExposureSummary(
            activeGrants.Count(g => string.Equals(g.PermissionCode, Perm.Unmask, StringComparison.OrdinalIgnoreCase)),
            activeGrants.Count(g => string.Equals(g.PermissionCode, Perm.DynamicSql, StringComparison.OrdinalIgnoreCase)),
            activeGrants.Count(g => string.Equals(g.PermissionCode, Perm.LinkedServer, StringComparison.OrdinalIgnoreCase)),
            activeGrants.Count(g => string.Equals(g.PermissionCode, Perm.XpCmdShell, StringComparison.OrdinalIgnoreCase)),
            activeGrants.Count(g =>
                string.Equals(g.PermissionCode, Perm.Drop, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(g.PermissionCode, Perm.Truncate, StringComparison.OrdinalIgnoreCase)),
            activeGrants.Count(g => g.EndsAt.HasValue && g.EndsAt.Value <= now.AddHours(48)));

        var userHygiene = new UserHygieneSummary(
            memberUsers.Count,
            memberUsers.Count(u => u.IsActive && (!u.ExpiresAt.HasValue || u.ExpiresAt > now) && (!u.LockoutEnd.HasValue || u.LockoutEnd <= now)),
            memberUsers.Count(u => !u.IsActive),
            memberUsers.Count(u => u.LockoutEnd.HasValue && u.LockoutEnd > now),
            memberUsers.Count(u => u.IsActive && u.ExpiresAt.HasValue && u.ExpiresAt > now && u.ExpiresAt <= now.AddDays(7)),
            memberUsers.Count(u => u.IsActive && u.MustChangePassword));

        var pendingAccessDates = await db.AccessRequests.AsNoTracking()
            .Where(r => r.Status == RequestStatus.Pending)
            .Select(r => r.CreatedAt)
            .ToListAsync(ct);
        var pendingScriptDates = await db.ScriptRequests.AsNoTracking()
            .Where(r => r.Status == RequestStatus.Pending)
            .Select(r => r.CreatedAt)
            .ToListAsync(ct);
        var approvedScriptsAwaitingRun = await db.ScriptRequests.CountAsync(r => r.Status == RequestStatus.Approved, ct);

        var allPendingDates = pendingAccessDates.Concat(pendingScriptDates).ToList();
        double? oldestPendingHours = allPendingDates.Count > 0
            ? Math.Round((now - allPendingDates.Min()).TotalHours, 1)
            : null;

        var approvalSla = new ApprovalSlaSummary(
            pendingAccessDates.Count,
            pendingScriptDates.Count,
            approvedScriptsAwaitingRun,
            allPendingDates.Count,
            oldestPendingHours);

        var (appErrors24h, appWarnings24h) = await LoadAppLogCounts24hAsync(db, tenantId, since24h, ct);

        var dto = new AdminInsightsDto(
            days,
            now,
            execSummary,
            maskedQueryCount,
            exportCount,
            appErrors24h,
            appWarnings24h,
            onlineDbs,
            offlineDbs,
            disabledDbs,
            dailyTrend,
            outcomeBreakdown,
            topUsers,
            hotspots,
            denialHotspots,
            highRisk,
            userHygiene,
            approvalSla);

        cache?.Set(cacheKey, dto, CacheDuration);
        return dto;
    }

    public async Task<PlatformInsightsDto> GetPlatformInsightsAsync(
        int days = 7,
        bool bypassCache = false,
        CancellationToken ct = default)
    {
        days = Math.Clamp(days, 1, 90);
        var cacheKey = $"insights:platform:{days}";
        if (!bypassCache && cache is not null && cache.TryGetValue(cacheKey, out PlatformInsightsDto? cached) && cached is not null)
        {
            return cached;
        }

        await using var db = await factory.CreateDbContextAsync(ct);
        var now = DateTimeOffset.UtcNow;
        var since = now.Date.AddDays(-(days - 1));
        var sinceOffset = new DateTimeOffset(since, TimeSpan.Zero);
        var since24h = now.AddHours(-24);

        var tenants = await db.Tenants.IgnoreQueryFilters().AsNoTracking()
            .OrderBy(t => t.Name)
            .ToListAsync(ct);
        var databases = await db.ManagedDatabases.IgnoreQueryFilters().AsNoTracking()
            .Select(d => new { d.Id, d.TenantId, d.Engine, d.IsActive })
            .ToListAsync(ct);
        var memberships = await db.UserTenantMemberships.IgnoreQueryFilters().AsNoTracking()
            .GroupBy(m => m.TenantId)
            .Select(g => new { TenantId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.TenantId, x => x.Count, ct);

        var users = await db.Users.AsNoTracking()
            .Select(u => new { u.Id, u.IsActive, u.LockoutEnd })
            .ToListAsync(ct);

        var superRoleId = await db.Roles.AsNoTracking()
            .Where(r => r.Name == Roles.SuperAdmin)
            .Select(r => r.Id)
            .FirstOrDefaultAsync(ct);
        var superAdminCount = superRoleId is null
            ? 0
            : await db.UserRoles.CountAsync(ur => ur.RoleId == superRoleId, ct);

        var customDomainCount = await db.TenantDomains.IgnoreQueryFilters().CountAsync(ct);

        ExecutionMetricsSummary execSummary;
        List<DailyTrendPoint> dailyTrend;
        int platformAuditCount;
        Dictionary<Guid, SqlTenantRollup>? pgByTenant = null;
        Dictionary<Guid, List<ExecutionSample>>? execByTenant = null;

        if (db.Database.IsNpgsql())
        {
            var pg = await LoadPlatformAuditRollupPostgresAsync(db, sinceOffset, days, now, ct);
            execSummary = pg.Summary;
            dailyTrend = pg.Trend;
            platformAuditCount = pg.PlatformAuditCount;
            pgByTenant = pg.ByTenant;
        }
        else
        {
            var auditRows = await LoadAuditSamplesAsync(db, userId: null, sinceOffset, ignoreQueryFilters: true, ct);

            var execSamples = auditRows.Where(a => IsExecutionRecord(a.Category, a.Action)).ToList();
            execSummary = SummarizeExecutions(execSamples, now);
            dailyTrend = BuildDailyTrend(execSamples, days, now);
            platformAuditCount = auditRows.Count(a => a.TenantId == WellKnownTenants.Platform || a.Category == "Platform");
            execByTenant = execSamples.GroupBy(s => s.TenantId).ToDictionary(g => g.Key, g => g.ToList());
        }

        var (errorsByTenant, totalErrors24h) = await LoadPlatformErrorCounts24hAsync(db, since24h, ct);

        var pendingAccessByTenant = await db.AccessRequests.IgnoreQueryFilters().AsNoTracking()
            .Where(r => r.Status == RequestStatus.Pending)
            .GroupBy(r => r.TenantId)
            .Select(g => new { TenantId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.TenantId, x => x.Count, ct);
        var pendingScriptsByTenant = await db.ScriptRequests.IgnoreQueryFilters().AsNoTracking()
            .Where(r => r.Status == RequestStatus.Pending)
            .GroupBy(r => r.TenantId)
            .Select(g => new { TenantId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.TenantId, x => x.Count, ct);

        var dbsByTenant = databases.GroupBy(d => d.TenantId).ToDictionary(g => g.Key, g => g.ToList());

        int totalOnlineDbs = 0, totalOfflineDbs = 0, totalDisabledDbs = 0;
        var workspaceRows = new List<WorkspaceInsightRow>(tenants.Count);
        var alerts = new List<PlatformAlertItem>();

        foreach (var t in tenants)
        {
            var tDbs = dbsByTenant.GetValueOrDefault(t.Id) ?? [];
            int online = 0, offline = 0;
            foreach (var d in tDbs)
            {
                if (!d.IsActive)
                {
                    totalDisabledDbs++;
                    continue;
                }
                var health = healthMonitor.Get(d.Id);
                if (health?.IsOnline == true)
                {
                    online++;
                    totalOnlineDbs++;
                }
                else if (health is not null)
                {
                    offline++;
                    totalOfflineDbs++;
                }
            }

            int qCount, dCount, eCount;
            long avgLatency, p95Latency;
            DateTimeOffset? lastActivity;
            if (pgByTenant is not null)
            {
                pgByTenant.TryGetValue(t.Id, out var tRollup);
                qCount = tRollup?.Total ?? 0;
                dCount = tRollup?.Denied ?? 0;
                eCount = tRollup?.Errors ?? 0;
                avgLatency = tRollup?.AvgMs ?? 0;
                p95Latency = tRollup?.P95Ms ?? 0;
                lastActivity = tRollup?.LastActivity;
            }
            else
            {
                var tSamples = execByTenant!.GetValueOrDefault(t.Id) ?? [];
                qCount = tSamples.Count;
                dCount = tSamples.Count(x => IsDenied(x.Outcome));
                eCount = tSamples.Count(x => IsError(x.Outcome));
                avgLatency = qCount > 0 ? (long)Math.Round(tSamples.Average(x => x.DurationMs)) : 0;
                p95Latency = ComputeP95(tSamples.Where(x => x.DurationMs > 0).Select(x => x.DurationMs).ToList());
                lastActivity = tSamples.Count > 0 ? tSamples.Max(x => x.Timestamp) : null;
            }
            var denialRate = qCount > 0 ? Math.Round(dCount * 100.0 / qCount, 1) : 0;
            var memberCount = memberships.GetValueOrDefault(t.Id, 0);
            var pendingApprovals = pendingAccessByTenant.GetValueOrDefault(t.Id, 0) + pendingScriptsByTenant.GetValueOrDefault(t.Id, 0);
            var errs24 = errorsByTenant.GetValueOrDefault(t.Id, 0);

            workspaceRows.Add(new WorkspaceInsightRow(
                t.Id,
                t.Name,
                t.Slug,
                t.Plan,
                t.IsActive,
                tDbs.Count,
                online,
                offline,
                t.MaxDatabases,
                memberCount,
                t.MaxUsers,
                qCount,
                dCount,
                eCount,
                denialRate,
                avgLatency,
                p95Latency,
                pendingApprovals,
                errs24,
                lastActivity));

            if (offline > 0)
            {
                alerts.Add(new PlatformAlertItem(
                    "bad",
                    t.Name,
                    t.Slug,
                    $"{offline} offline database{(offline == 1 ? "" : "s")}",
                    $"Health probe failed for {offline} of {tDbs.Count(d => d.IsActive)} active targets.",
                    $"/t/{t.Slug}/admin/databases"));
            }
            if (errs24 > 0)
            {
                alerts.Add(new PlatformAlertItem(
                    "bad",
                    t.Name,
                    t.Slug,
                    $"{errs24} application error{(errs24 == 1 ? "" : "s")} in 24h",
                    "Inspect application logs inside this workspace.",
                    $"/t/{t.Slug}/admin/logs"));
            }
            if (t.MaxDatabases is > 0 && tDbs.Count * 100.0 / t.MaxDatabases.Value >= 80.0)
            {
                alerts.Add(new PlatformAlertItem(
                    "warn",
                    t.Name,
                    t.Slug,
                    $"Database quota at {tDbs.Count}/{t.MaxDatabases.Value}",
                    "Workspace is approaching or at its configured database limit.",
                    "/platform/tenants"));
            }
            if (t.MaxUsers is > 0 && memberCount * 100.0 / t.MaxUsers.Value >= 80.0)
            {
                alerts.Add(new PlatformAlertItem(
                    "warn",
                    t.Name,
                    t.Slug,
                    $"Member quota at {memberCount}/{t.MaxUsers.Value}",
                    "Workspace is approaching or at its configured user limit.",
                    "/platform/tenants"));
            }
            if (t.IsActive && qCount == 0)
            {
                alerts.Add(new PlatformAlertItem(
                    "info",
                    t.Name,
                    t.Slug,
                    $"No query activity in last {days}d",
                    "Active workspace has zero recorded query executions in the selected window.",
                    $"/t/{t.Slug}/dashboard"));
            }
        }

        workspaceRows = workspaceRows
            .OrderByDescending(w => w.QueryCount)
            .ThenByDescending(w => w.Errors24h)
            .ThenBy(w => w.Name)
            .ToList();

        alerts = alerts
            .OrderBy(a => a.Severity == "bad" ? 0 : a.Severity == "warn" ? 1 : 2)
            .ThenBy(a => a.TenantName)
            .Take(12)
            .ToList();

        var engineBreakdown = databases
            .GroupBy(d => d.Engine)
            .Select(g => new BreakdownSegment(
                DatabaseEngineInfo.GetDisplayName(g.Key),
                g.Count(),
                g.Key switch
                {
                    DatabaseEngine.SqlServer => "brand",
                    DatabaseEngine.PostgreSql => "info",
                    DatabaseEngine.MySql => "ok",
                    _ => "warn"
                }))
            .OrderByDescending(s => s.Count)
            .ToList();

        var maintenanceMode = await settings.GetPlatformBoolAsync("Platform:MaintenanceMode");
        var domainAllowlist = await settings.GetPlatformBoolAsync("Platform:EnforceDomainAllowlist");

        var dto = new PlatformInsightsDto(
            days,
            now,
            tenants.Count,
            tenants.Count(t => t.IsActive),
            users.Count,
            users.Count(u => u.IsActive),
            users.Count(u => u.LockoutEnd.HasValue && u.LockoutEnd > now),
            superAdminCount,
            databases.Count,
            totalOnlineDbs,
            totalOfflineDbs,
            totalDisabledDbs,
            customDomainCount,
            maintenanceMode,
            domainAllowlist,
            platformAuditCount,
            totalErrors24h,
            execSummary,
            dailyTrend,
            engineBreakdown,
            workspaceRows,
            alerts);

        cache?.Set(cacheKey, dto, CacheDuration);
        return dto;
    }

    private static bool IsSqlite(ApplicationDbContext db) =>
        db.Database.ProviderName?.Contains("Sqlite", StringComparison.OrdinalIgnoreCase) == true;

    private static async Task<List<ExecutionSample>> LoadAuditSamplesAsync(
        ApplicationDbContext db,
        string? userId,
        DateTimeOffset sinceOffset,
        bool ignoreQueryFilters,
        CancellationToken ct)
    {
        var query = ignoreQueryFilters
            ? db.AuditLogs.IgnoreQueryFilters().AsNoTracking()
            : db.AuditLogs.AsNoTracking();

        if (!string.IsNullOrEmpty(userId))
        {
            query = query.Where(a => a.UserId == userId);
        }

        var isSqlite = IsSqlite(db);
        if (!isSqlite)
        {
            query = query.Where(a => a.Timestamp >= sinceOffset);
        }

        var rows = await query
            .OrderByDescending(a => a.Id)
            .Select(a => new ExecutionSample(
                a.Id,
                a.TenantId,
                a.UserId,
                a.UserName,
                a.DatabaseId,
                a.DatabaseName,
                a.Category,
                a.Action,
                a.Outcome,
                a.DurationMs ?? 0,
                a.RowsReturned ?? 0,
                a.RowsAffected ?? 0,
                a.Details,
                a.Timestamp))
            .ToListAsync(ct);

        return isSqlite ? rows.Where(r => r.Timestamp >= sinceOffset).ToList() : rows;
    }

    private static async Task<(int Errors, int Warnings)> LoadAppLogCounts24hAsync(
        ApplicationDbContext db,
        Guid tenantId,
        DateTimeOffset since24h,
        CancellationToken ct)
    {
        var query = db.AppLogs.IgnoreQueryFilters().AsNoTracking()
            .Where(l => l.TenantId == tenantId || l.TenantId == Guid.Empty);

        var isSqlite = IsSqlite(db);
        if (!isSqlite)
        {
            var grouped = await query
                .Where(l => l.Timestamp >= since24h && (l.Level == "Error" || l.Level == "Warning"))
                .GroupBy(l => l.Level)
                .Select(g => new { Level = g.Key, Count = g.Count() })
                .ToListAsync(ct);

            var errors = grouped.Where(g => g.Level == "Error").Sum(g => g.Count);
            var warnings = grouped.Where(g => g.Level == "Warning").Sum(g => g.Count);
            return (errors, warnings);
        }

        var rows = await query.Select(l => new { l.Level, l.Timestamp }).ToListAsync(ct);
        var filtered = rows.Where(l => l.Timestamp >= since24h).ToList();
        return (filtered.Count(l => l.Level == "Error"), filtered.Count(l => l.Level == "Warning"));
    }

    private static async Task<(Dictionary<Guid, int> ByTenant, int Total)> LoadPlatformErrorCounts24hAsync(
        ApplicationDbContext db,
        DateTimeOffset since24h,
        CancellationToken ct)
    {
        var query = db.AppLogs.IgnoreQueryFilters().AsNoTracking()
            .Where(l => l.Level == "Error");

        var isSqlite = IsSqlite(db);
        if (!isSqlite)
        {
            var grouped = await query
                .Where(l => l.Timestamp >= since24h)
                .GroupBy(l => l.TenantId)
                .Select(g => new { TenantId = g.Key, Count = g.Count() })
                .ToListAsync(ct);

            var dict = grouped.ToDictionary(x => x.TenantId, x => x.Count);
            return (dict, grouped.Sum(x => x.Count));
        }

        var rows = await query.Select(l => new { l.TenantId, l.Timestamp }).ToListAsync(ct);
        var filtered = rows.Where(l => l.Timestamp >= since24h).ToList();
        return (filtered.GroupBy(r => r.TenantId).ToDictionary(g => g.Key, g => g.Count()), filtered.Count);
    }

    private sealed record SqlExecSummaryRow(
        int Total,
        int Last24h,
        int SuccessCount,
        int DeniedCount,
        int ErrorCount,
        long AvgMs,
        long P95Ms,
        long TotalRows,
        int MaskedCount,
        int ExportCount,
        int PlatformAuditCount);

    private sealed record SqlDailyTrendRow(
        DateTime Day,
        int SuccessCount,
        int DeniedCount,
        int ErrorCount,
        long AvgLatencyMs);

    private sealed record SqlTopDatabaseRow(Guid DatabaseId, int QueryCount, int IssuesCount, long AvgMs);
    private sealed record SqlDeniedRow(long Id, DateTimeOffset Timestamp, Guid? DatabaseId, string? DatabaseName, string? Details);
    private sealed record SqlTopUserRow(string UserId, string? UserName, int Total, int Ok, int Denied, int Errors, long AvgMs, DateTimeOffset LastAt);
    private sealed record SqlDbRollup(Guid DatabaseId, int Total, int Denied, int Errors, long P95Ms);
    private sealed record SqlDenialHotspotRow(string Subject, string? Details, int Count);
    private sealed record SqlTenantRollup(Guid TenantId, int Total, int Denied, int Errors, long AvgMs, long P95Ms, DateTimeOffset LastActivity);

    private const string ExecFilterSql = "(LOWER(\"Category\") IN ('query', 'scriptexecution', 'execution') OR (LOWER(\"Category\") = 'export' AND LOWER(\"Action\") = 'execute'))";
    private const string ErrorOutcomeSql = "LOWER(\"Outcome\") IN ('failed', 'error', 'timeout', 'auditfailure')";

    private static List<DailyTrendPoint> FillDailyTrend(IReadOnlyList<SqlDailyTrendRow> rows, int days, DateTimeOffset now)
    {
        var startDay = DateOnly.FromDateTime(now.UtcDateTime.Date.AddDays(-(days - 1)));
        var map = rows.ToDictionary(r => DateOnly.FromDateTime(r.Day));
        var result = new List<DailyTrendPoint>(days);
        for (var i = 0; i < days; i++)
        {
            var day = startDay.AddDays(i);
            result.Add(map.TryGetValue(day, out var r)
                ? new DailyTrendPoint(day, r.SuccessCount, r.DeniedCount, r.ErrorCount, r.AvgLatencyMs)
                : new DailyTrendPoint(day, 0, 0, 0, 0));
        }
        return result;
    }

    private static ExecutionMetricsSummary ToMetricsSummary(SqlExecSummaryRow? row)
    {
        if (row is null || row.Total == 0)
        {
            return new ExecutionMetricsSummary(0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        }
        return new ExecutionMetricsSummary(
            row.Total,
            row.Last24h,
            row.SuccessCount,
            row.DeniedCount,
            row.ErrorCount,
            Math.Round(row.SuccessCount * 100.0 / row.Total, 1),
            Math.Round(row.DeniedCount * 100.0 / row.Total, 1),
            row.AvgMs,
            row.P95Ms,
            row.TotalRows);
    }

    private static NpgsqlParameter Param(string name, NpgsqlDbType type, object? value) =>
        new(name, type) { Value = value ?? DBNull.Value };

    private static async Task<(
        ExecutionMetricsSummary Summary,
        List<DailyTrendPoint> Trend,
        List<UserTopDatabaseRow> TopDatabases,
        List<DeniedQueryHint> RecentDenials)> LoadUserAuditRollupPostgresAsync(
        ApplicationDbContext db,
        string userId,
        DateTimeOffset sinceOffset,
        int days,
        DateTimeOffset now,
        Dictionary<Guid, (Guid Id, string Name, string Environment, DatabaseEngine Engine)> dbNames,
        CancellationToken ct)
    {
        var tenantFilter = db.CurrentTenantId;
        var since24h = now.AddHours(-24);

        var summaryRow = await db.Database.SqlQueryRaw<SqlExecSummaryRow>(
            $@"SELECT COUNT(*) FILTER (WHERE {ExecFilterSql})::int AS ""Total"",
                      COUNT(*) FILTER (WHERE {ExecFilterSql} AND ""Timestamp"" >= @since24h)::int AS ""Last24h"",
                      COUNT(*) FILTER (WHERE {ExecFilterSql} AND LOWER(""Outcome"") = 'success')::int AS ""SuccessCount"",
                      COUNT(*) FILTER (WHERE {ExecFilterSql} AND LOWER(""Outcome"") = 'denied')::int AS ""DeniedCount"",
                      COUNT(*) FILTER (WHERE {ExecFilterSql} AND {ErrorOutcomeSql})::int AS ""ErrorCount"",
                      COALESCE(ROUND(AVG(COALESCE(""DurationMs"", 0)) FILTER (WHERE {ExecFilterSql} AND COALESCE(""DurationMs"", 0) > 0)), 0)::bigint AS ""AvgMs"",
                      COALESCE(CEIL(percentile_cont(0.95) WITHIN GROUP (ORDER BY ""DurationMs"") FILTER (WHERE {ExecFilterSql} AND COALESCE(""DurationMs"", 0) > 0)), 0)::bigint AS ""P95Ms"",
                      COALESCE(SUM(GREATEST(0, COALESCE(""RowsReturned"", 0)) + GREATEST(0, COALESCE(""RowsAffected"", 0))) FILTER (WHERE {ExecFilterSql}), 0)::bigint AS ""TotalRows"",
                      0::int AS ""MaskedCount"",
                      0::int AS ""ExportCount"",
                      0::int AS ""PlatformAuditCount""
               FROM ""AuditLogs""
               WHERE ""Timestamp"" >= @since
                 AND ""UserId"" = @userId
                 AND (@tenantId IS NULL OR ""TenantId"" = @tenantId)",
            Param("since", NpgsqlDbType.TimestampTz, sinceOffset),
            Param("since24h", NpgsqlDbType.TimestampTz, since24h),
            Param("userId", NpgsqlDbType.Text, userId),
            Param("tenantId", NpgsqlDbType.Uuid, tenantFilter)).FirstOrDefaultAsync(ct);

        var trendRows = await db.Database.SqlQueryRaw<SqlDailyTrendRow>(
            $@"SELECT (""Timestamp"" AT TIME ZONE 'UTC')::date AS ""Day"",
                      COUNT(*) FILTER (WHERE LOWER(""Outcome"") = 'success')::int AS ""SuccessCount"",
                      COUNT(*) FILTER (WHERE LOWER(""Outcome"") = 'denied')::int AS ""DeniedCount"",
                      COUNT(*) FILTER (WHERE {ErrorOutcomeSql})::int AS ""ErrorCount"",
                      COALESCE(ROUND(AVG(COALESCE(""DurationMs"", 0)) FILTER (WHERE COALESCE(""DurationMs"", 0) > 0)), 0)::bigint AS ""AvgLatencyMs""
               FROM ""AuditLogs""
               WHERE ""Timestamp"" >= @since
                 AND ""UserId"" = @userId
                 AND (@tenantId IS NULL OR ""TenantId"" = @tenantId)
                 AND {ExecFilterSql}
               GROUP BY 1",
            Param("since", NpgsqlDbType.TimestampTz, sinceOffset),
            Param("userId", NpgsqlDbType.Text, userId),
            Param("tenantId", NpgsqlDbType.Uuid, tenantFilter)).ToListAsync(ct);

        var topDbRows = await db.Database.SqlQueryRaw<SqlTopDatabaseRow>(
            $@"SELECT ""DatabaseId"" AS ""DatabaseId"",
                      COUNT(*)::int AS ""QueryCount"",
                      COUNT(*) FILTER (WHERE LOWER(""Outcome"") = 'denied' OR {ErrorOutcomeSql})::int AS ""IssuesCount"",
                      COALESCE(ROUND(AVG(COALESCE(""DurationMs"", 0))), 0)::bigint AS ""AvgMs""
               FROM ""AuditLogs""
               WHERE ""Timestamp"" >= @since
                 AND ""UserId"" = @userId
                 AND (@tenantId IS NULL OR ""TenantId"" = @tenantId)
                 AND {ExecFilterSql}
                 AND ""DatabaseId"" IS NOT NULL
               GROUP BY ""DatabaseId""",
            Param("since", NpgsqlDbType.TimestampTz, sinceOffset),
            Param("userId", NpgsqlDbType.Text, userId),
            Param("tenantId", NpgsqlDbType.Uuid, tenantFilter)).ToListAsync(ct);

        var topDatabases = topDbRows
            .Where(r => dbNames.ContainsKey(r.DatabaseId))
            .Select(r =>
            {
                var info = dbNames[r.DatabaseId];
                return new UserTopDatabaseRow(info.Id, info.Name, info.Environment, info.Engine, r.QueryCount, r.IssuesCount, r.AvgMs);
            })
            .OrderByDescending(r => r.QueryCount)
            .ThenBy(r => r.Name)
            .Take(5)
            .ToList();

        var denialRows = await db.Database.SqlQueryRaw<SqlDeniedRow>(
            $@"SELECT ""Id"", ""Timestamp"", ""DatabaseId"", ""DatabaseName"", ""Details""
               FROM ""AuditLogs""
               WHERE ""Timestamp"" >= @since
                 AND ""UserId"" = @userId
                 AND (@tenantId IS NULL OR ""TenantId"" = @tenantId)
                 AND {ExecFilterSql}
                 AND LOWER(""Outcome"") = 'denied'
               ORDER BY ""Id"" DESC
               LIMIT 5",
            Param("since", NpgsqlDbType.TimestampTz, sinceOffset),
            Param("userId", NpgsqlDbType.Text, userId),
            Param("tenantId", NpgsqlDbType.Uuid, tenantFilter)).ToListAsync(ct);

        var recentDenials = denialRows
            .Select(s => new DeniedQueryHint(
                s.Id,
                s.Timestamp,
                s.DatabaseId.HasValue && dbNames.TryGetValue(s.DatabaseId.Value, out var dInfo)
                    ? dInfo.Name
                    : (s.DatabaseName ?? "Database"),
                TruncateReason(s.Details, 120)))
            .ToList();

        return (ToMetricsSummary(summaryRow), FillDailyTrend(trendRows, days, now), topDatabases, recentDenials);
    }

    private static async Task<(
        ExecutionMetricsSummary Summary,
        List<DailyTrendPoint> Trend,
        int MaskedCount,
        int ExportCount,
        List<AdminUserActivityRow> TopUsers,
        Dictionary<Guid, SqlDbRollup> ByDatabase,
        List<AdminDenialHotspotRow> DenialHotspots)> LoadAdminAuditRollupPostgresAsync(
        ApplicationDbContext db,
        DateTimeOffset sinceOffset,
        int days,
        DateTimeOffset now,
        Dictionary<string, string> userDisplayMap,
        CancellationToken ct)
    {
        var tenantFilter = db.CurrentTenantId;
        var since24h = now.AddHours(-24);

        var summaryRow = await db.Database.SqlQueryRaw<SqlExecSummaryRow>(
            $@"SELECT COUNT(*) FILTER (WHERE {ExecFilterSql})::int AS ""Total"",
                      COUNT(*) FILTER (WHERE {ExecFilterSql} AND ""Timestamp"" >= @since24h)::int AS ""Last24h"",
                      COUNT(*) FILTER (WHERE {ExecFilterSql} AND LOWER(""Outcome"") = 'success')::int AS ""SuccessCount"",
                      COUNT(*) FILTER (WHERE {ExecFilterSql} AND LOWER(""Outcome"") = 'denied')::int AS ""DeniedCount"",
                      COUNT(*) FILTER (WHERE {ExecFilterSql} AND {ErrorOutcomeSql})::int AS ""ErrorCount"",
                      COALESCE(ROUND(AVG(COALESCE(""DurationMs"", 0)) FILTER (WHERE {ExecFilterSql} AND COALESCE(""DurationMs"", 0) > 0)), 0)::bigint AS ""AvgMs"",
                      COALESCE(CEIL(percentile_cont(0.95) WITHIN GROUP (ORDER BY ""DurationMs"") FILTER (WHERE {ExecFilterSql} AND COALESCE(""DurationMs"", 0) > 0)), 0)::bigint AS ""P95Ms"",
                      COALESCE(SUM(GREATEST(0, COALESCE(""RowsReturned"", 0)) + GREATEST(0, COALESCE(""RowsAffected"", 0))) FILTER (WHERE {ExecFilterSql}), 0)::bigint AS ""TotalRows"",
                      COUNT(*) FILTER (WHERE {ExecFilterSql} AND ""Details"" ILIKE '[Masked:%')::int AS ""MaskedCount"",
                      COUNT(*) FILTER (WHERE LOWER(""Category"") = 'export' AND LOWER(""Outcome"") = 'success')::int AS ""ExportCount"",
                      0::int AS ""PlatformAuditCount""
               FROM ""AuditLogs""
               WHERE ""Timestamp"" >= @since
                 AND (@tenantId IS NULL OR ""TenantId"" = @tenantId)",
            Param("since", NpgsqlDbType.TimestampTz, sinceOffset),
            Param("since24h", NpgsqlDbType.TimestampTz, since24h),
            Param("tenantId", NpgsqlDbType.Uuid, tenantFilter)).FirstOrDefaultAsync(ct);

        var trendRows = await db.Database.SqlQueryRaw<SqlDailyTrendRow>(
            $@"SELECT (""Timestamp"" AT TIME ZONE 'UTC')::date AS ""Day"",
                      COUNT(*) FILTER (WHERE LOWER(""Outcome"") = 'success')::int AS ""SuccessCount"",
                      COUNT(*) FILTER (WHERE LOWER(""Outcome"") = 'denied')::int AS ""DeniedCount"",
                      COUNT(*) FILTER (WHERE {ErrorOutcomeSql})::int AS ""ErrorCount"",
                      COALESCE(ROUND(AVG(COALESCE(""DurationMs"", 0)) FILTER (WHERE COALESCE(""DurationMs"", 0) > 0)), 0)::bigint AS ""AvgLatencyMs""
               FROM ""AuditLogs""
               WHERE ""Timestamp"" >= @since
                 AND (@tenantId IS NULL OR ""TenantId"" = @tenantId)
                 AND {ExecFilterSql}
               GROUP BY 1",
            Param("since", NpgsqlDbType.TimestampTz, sinceOffset),
            Param("tenantId", NpgsqlDbType.Uuid, tenantFilter)).ToListAsync(ct);

        var topUserRows = await db.Database.SqlQueryRaw<SqlTopUserRow>(
            $@"SELECT ""UserId"" AS ""UserId"",
                      MAX(NULLIF(""UserName"", '')) AS ""UserName"",
                      COUNT(*)::int AS ""Total"",
                      COUNT(*) FILTER (WHERE LOWER(""Outcome"") = 'success')::int AS ""Ok"",
                      COUNT(*) FILTER (WHERE LOWER(""Outcome"") = 'denied')::int AS ""Denied"",
                      COUNT(*) FILTER (WHERE {ErrorOutcomeSql})::int AS ""Errors"",
                      COALESCE(ROUND(AVG(COALESCE(""DurationMs"", 0))), 0)::bigint AS ""AvgMs"",
                      MAX(""Timestamp"") AS ""LastAt""
               FROM ""AuditLogs""
               WHERE ""Timestamp"" >= @since
                 AND (@tenantId IS NULL OR ""TenantId"" = @tenantId)
                 AND {ExecFilterSql}
                 AND ""UserId"" IS NOT NULL AND ""UserId"" <> ''
               GROUP BY ""UserId""
               ORDER BY COUNT(*) DESC
               LIMIT 16",
            Param("since", NpgsqlDbType.TimestampTz, sinceOffset),
            Param("tenantId", NpgsqlDbType.Uuid, tenantFilter)).ToListAsync(ct);

        var topUsers = topUserRows
            .Select(u =>
            {
                var rate = u.Total > 0 ? Math.Round(u.Ok * 100.0 / u.Total, 1) : 0;
                var display = userDisplayMap.TryGetValue(u.UserId, out var dName)
                    ? dName
                    : (!string.IsNullOrWhiteSpace(u.UserName) ? u.UserName! : u.UserId);
                return new AdminUserActivityRow(u.UserId, display, u.Total, u.Ok, u.Denied, u.Errors, rate, u.AvgMs, u.LastAt);
            })
            .OrderByDescending(u => u.TotalQueries)
            .ThenBy(u => u.UserDisplay)
            .Take(8)
            .ToList();

        var dbRollups = await db.Database.SqlQueryRaw<SqlDbRollup>(
            $@"SELECT ""DatabaseId"" AS ""DatabaseId"",
                      COUNT(*)::int AS ""Total"",
                      COUNT(*) FILTER (WHERE LOWER(""Outcome"") = 'denied')::int AS ""Denied"",
                      COUNT(*) FILTER (WHERE {ErrorOutcomeSql})::int AS ""Errors"",
                      COALESCE(CEIL(percentile_cont(0.95) WITHIN GROUP (ORDER BY ""DurationMs"") FILTER (WHERE COALESCE(""DurationMs"", 0) > 0)), 0)::bigint AS ""P95Ms""
               FROM ""AuditLogs""
               WHERE ""Timestamp"" >= @since
                 AND (@tenantId IS NULL OR ""TenantId"" = @tenantId)
                 AND {ExecFilterSql}
                 AND ""DatabaseId"" IS NOT NULL
               GROUP BY ""DatabaseId""",
            Param("since", NpgsqlDbType.TimestampTz, sinceOffset),
            Param("tenantId", NpgsqlDbType.Uuid, tenantFilter)).ToListAsync(ct);

        var denialRows = await db.Database.SqlQueryRaw<SqlDenialHotspotRow>(
            $@"SELECT COALESCE(NULLIF(""UserName"", ''), ""UserId"", 'Unknown') AS ""Subject"",
                      ""Details"" AS ""Details"",
                      COUNT(*)::int AS ""Count""
               FROM ""AuditLogs""
               WHERE ""Timestamp"" >= @since
                 AND (@tenantId IS NULL OR ""TenantId"" = @tenantId)
                 AND {ExecFilterSql}
                 AND LOWER(""Outcome"") = 'denied'
               GROUP BY 1, 2
               ORDER BY COUNT(*) DESC
               LIMIT 24",
            Param("since", NpgsqlDbType.TimestampTz, sinceOffset),
            Param("tenantId", NpgsqlDbType.Uuid, tenantFilter)).ToListAsync(ct);

        var denialHotspots = denialRows
            .GroupBy(r => new { r.Subject, Detail = TruncateReason(r.Details, 90) })
            .Select(g => new AdminDenialHotspotRow(g.Key.Subject, g.Key.Detail, g.Sum(x => x.Count)))
            .OrderByDescending(x => x.Count)
            .Take(6)
            .ToList();

        return (
            ToMetricsSummary(summaryRow),
            FillDailyTrend(trendRows, days, now),
            summaryRow?.MaskedCount ?? 0,
            summaryRow?.ExportCount ?? 0,
            topUsers,
            dbRollups.ToDictionary(r => r.DatabaseId),
            denialHotspots);
    }

    private static async Task<(
        ExecutionMetricsSummary Summary,
        List<DailyTrendPoint> Trend,
        int PlatformAuditCount,
        Dictionary<Guid, SqlTenantRollup> ByTenant)> LoadPlatformAuditRollupPostgresAsync(
        ApplicationDbContext db,
        DateTimeOffset sinceOffset,
        int days,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var since24h = now.AddHours(-24);

        var summaryRow = await db.Database.SqlQueryRaw<SqlExecSummaryRow>(
            $@"SELECT COUNT(*) FILTER (WHERE {ExecFilterSql})::int AS ""Total"",
                      COUNT(*) FILTER (WHERE {ExecFilterSql} AND ""Timestamp"" >= @since24h)::int AS ""Last24h"",
                      COUNT(*) FILTER (WHERE {ExecFilterSql} AND LOWER(""Outcome"") = 'success')::int AS ""SuccessCount"",
                      COUNT(*) FILTER (WHERE {ExecFilterSql} AND LOWER(""Outcome"") = 'denied')::int AS ""DeniedCount"",
                      COUNT(*) FILTER (WHERE {ExecFilterSql} AND {ErrorOutcomeSql})::int AS ""ErrorCount"",
                      COALESCE(ROUND(AVG(COALESCE(""DurationMs"", 0)) FILTER (WHERE {ExecFilterSql} AND COALESCE(""DurationMs"", 0) > 0)), 0)::bigint AS ""AvgMs"",
                      COALESCE(CEIL(percentile_cont(0.95) WITHIN GROUP (ORDER BY ""DurationMs"") FILTER (WHERE {ExecFilterSql} AND COALESCE(""DurationMs"", 0) > 0)), 0)::bigint AS ""P95Ms"",
                      COALESCE(SUM(GREATEST(0, COALESCE(""RowsReturned"", 0)) + GREATEST(0, COALESCE(""RowsAffected"", 0))) FILTER (WHERE {ExecFilterSql}), 0)::bigint AS ""TotalRows"",
                      0::int AS ""MaskedCount"",
                      0::int AS ""ExportCount"",
                      COUNT(*) FILTER (WHERE ""TenantId"" = @platformTenant OR ""Category"" = 'Platform')::int AS ""PlatformAuditCount""
               FROM ""AuditLogs""
               WHERE ""Timestamp"" >= @since",
            Param("since", NpgsqlDbType.TimestampTz, sinceOffset),
            Param("since24h", NpgsqlDbType.TimestampTz, since24h),
            Param("platformTenant", NpgsqlDbType.Uuid, WellKnownTenants.Platform)).FirstOrDefaultAsync(ct);

        var trendRows = await db.Database.SqlQueryRaw<SqlDailyTrendRow>(
            $@"SELECT (""Timestamp"" AT TIME ZONE 'UTC')::date AS ""Day"",
                      COUNT(*) FILTER (WHERE LOWER(""Outcome"") = 'success')::int AS ""SuccessCount"",
                      COUNT(*) FILTER (WHERE LOWER(""Outcome"") = 'denied')::int AS ""DeniedCount"",
                      COUNT(*) FILTER (WHERE {ErrorOutcomeSql})::int AS ""ErrorCount"",
                      COALESCE(ROUND(AVG(COALESCE(""DurationMs"", 0)) FILTER (WHERE COALESCE(""DurationMs"", 0) > 0)), 0)::bigint AS ""AvgLatencyMs""
               FROM ""AuditLogs""
               WHERE ""Timestamp"" >= @since
                 AND {ExecFilterSql}
               GROUP BY 1",
            Param("since", NpgsqlDbType.TimestampTz, sinceOffset)).ToListAsync(ct);

        var tenantRollups = await db.Database.SqlQueryRaw<SqlTenantRollup>(
            $@"SELECT ""TenantId"" AS ""TenantId"",
                      COUNT(*)::int AS ""Total"",
                      COUNT(*) FILTER (WHERE LOWER(""Outcome"") = 'denied')::int AS ""Denied"",
                      COUNT(*) FILTER (WHERE {ErrorOutcomeSql})::int AS ""Errors"",
                      COALESCE(ROUND(AVG(COALESCE(""DurationMs"", 0))), 0)::bigint AS ""AvgMs"",
                      COALESCE(CEIL(percentile_cont(0.95) WITHIN GROUP (ORDER BY ""DurationMs"") FILTER (WHERE COALESCE(""DurationMs"", 0) > 0)), 0)::bigint AS ""P95Ms"",
                      MAX(""Timestamp"") AS ""LastActivity""
               FROM ""AuditLogs""
               WHERE ""Timestamp"" >= @since
                 AND {ExecFilterSql}
               GROUP BY ""TenantId""",
            Param("since", NpgsqlDbType.TimestampTz, sinceOffset)).ToListAsync(ct);

        return (
            ToMetricsSummary(summaryRow),
            FillDailyTrend(trendRows, days, now),
            summaryRow?.PlatformAuditCount ?? 0,
            tenantRollups.ToDictionary(r => r.TenantId));
    }

    private static bool IsExecutionRecord(string category, string action) =>
        string.Equals(category, "Query", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(category, "ScriptExecution", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(category, "Execution", StringComparison.OrdinalIgnoreCase) ||
        (string.Equals(category, "Export", StringComparison.OrdinalIgnoreCase) &&
         string.Equals(action, "Execute", StringComparison.OrdinalIgnoreCase));

    private static bool IsSuccess(string outcome) =>
        string.Equals(outcome, "Success", StringComparison.OrdinalIgnoreCase);

    private static bool IsDenied(string outcome) =>
        string.Equals(outcome, "Denied", StringComparison.OrdinalIgnoreCase);

    private static bool IsError(string outcome) =>
        string.Equals(outcome, "Failed", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(outcome, "Error", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(outcome, "Timeout", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(outcome, "AuditFailure", StringComparison.OrdinalIgnoreCase);

    private static ExecutionMetricsSummary SummarizeExecutions(IReadOnlyList<ExecutionSample> samples, DateTimeOffset now)
    {
        var total = samples.Count;
        if (total == 0)
        {
            return new ExecutionMetricsSummary(0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        }

        var since24h = now.AddHours(-24);
        var last24h = samples.Count(s => s.Timestamp >= since24h);
        var success = samples.Count(s => IsSuccess(s.Outcome));
        var denied = samples.Count(s => IsDenied(s.Outcome));
        var error = samples.Count(s => IsError(s.Outcome));

        var successRate = Math.Round(success * 100.0 / total, 1);
        var denialRate = Math.Round(denied * 100.0 / total, 1);

        var measured = samples.Where(s => s.DurationMs > 0).Select(s => s.DurationMs).ToList();
        var avgMs = measured.Count > 0 ? (long)Math.Round(measured.Average()) : 0;
        var p95Ms = ComputeP95(measured);
        var totalRows = samples.Sum(s => Math.Max(0, s.RowsReturned) + Math.Max(0, s.RowsAffected));

        return new ExecutionMetricsSummary(total, last24h, success, denied, error, successRate, denialRate, avgMs, p95Ms, totalRows);
    }

    private static List<DailyTrendPoint> BuildDailyTrend(IReadOnlyList<ExecutionSample> samples, int days, DateTimeOffset now)
    {
        var startDay = DateOnly.FromDateTime(now.UtcDateTime.Date.AddDays(-(days - 1)));
        var grouped = samples
            .GroupBy(s => DateOnly.FromDateTime(s.Timestamp.UtcDateTime.Date))
            .ToDictionary(g => g.Key, g => g.ToList());

        var result = new List<DailyTrendPoint>(days);
        for (var i = 0; i < days; i++)
        {
            var day = startDay.AddDays(i);
            if (grouped.TryGetValue(day, out var list) && list.Count > 0)
            {
                var ok = list.Count(s => IsSuccess(s.Outcome));
                var denied = list.Count(s => IsDenied(s.Outcome));
                var err = list.Count(s => IsError(s.Outcome));
                var measured = list.Where(s => s.DurationMs > 0).ToList();
                var avg = measured.Count > 0 ? (long)Math.Round(measured.Average(s => s.DurationMs)) : 0;
                result.Add(new DailyTrendPoint(day, ok, denied, err, avg));
            }
            else
            {
                result.Add(new DailyTrendPoint(day, 0, 0, 0, 0));
            }
        }
        return result;
    }

    private static long ComputeP95(IReadOnlyList<long> values)
    {
        if (values.Count == 0) return 0;
        var sorted = values.OrderBy(x => x).ToList();
        var idx = (int)Math.Ceiling(sorted.Count * 0.95) - 1;
        idx = Math.Clamp(idx, 0, sorted.Count - 1);
        return sorted[idx];
    }

    private static string TruncateReason(string? text, int max)
    {
        if (string.IsNullOrWhiteSpace(text)) return "Blocked by security policy";
        var clean = text.Replace("\r", " ").Replace("\n", " ").Trim();
        return clean.Length <= max ? clean : clean[..(max - 1)] + "…";
    }
}
