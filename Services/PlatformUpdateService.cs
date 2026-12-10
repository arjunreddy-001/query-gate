using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using DbAccessManager.Data;
using DbAccessManager.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace DbAccessManager.Services;

public sealed class AppVersionInfo
{
    public string Version { get; }
    public string CommitSha { get; }
    public string DisplayVersion { get; }

    public AppVersionInfo(string? informationalVersionOverride = null)
    {
        var raw = informationalVersionOverride
            ?? typeof(AppVersionInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? typeof(AppVersionInfo).Assembly.GetName().Version?.ToString(3)
            ?? "0.1.0";

        var plus = raw.IndexOf('+');
        if (plus >= 0)
        {
            Version = raw[..plus].Trim();
            var sha = raw[(plus + 1)..].Trim();
            CommitSha = sha.Length > 7 ? sha[..7] : sha;
        }
        else
        {
            Version = raw.Trim();
            CommitSha = "";
        }

        if (string.IsNullOrWhiteSpace(Version)) Version = "0.1.0";
        DisplayVersion = string.IsNullOrWhiteSpace(CommitSha) ? $"v{Version}" : $"v{Version} ({CommitSha})";
    }
}

public sealed class PlatformStateEvents
{
    public event Action? Changed;
    public void NotifyChanged() => Changed?.Invoke();
}

public sealed record ReleaseInfo(
    string TagName,
    string Version,
    string Name,
    string Body,
    string HtmlUrl,
    DateTimeOffset? PublishedAt,
    bool IsPrerelease,
    bool IsNewer,
    bool IsCurrent);

public sealed record UpdateCheckResult(
    string CurrentVersion,
    string CommitSha,
    List<ReleaseInfo> Releases,
    ReleaseInfo? LatestRelease,
    DateTimeOffset CheckedAt,
    string? Error = null)
{
    public IReadOnlyList<ReleaseInfo> UpgradeReleases =>
        Releases.Where(r => r.IsNewer).ToList();
}

public sealed record UpdaterStatus(
    bool IsConfigured,
    bool IsConnected,
    bool DockerReady,
    string? CurrentTag,
    string? ActiveJobId,
    string Message);

public sealed record UpdaterJobResponse(
    string JobId,
    string Status,
    string Phase,
    string? Logs,
    string? Error,
    bool RolledBack);

public static partial class SemVerComparer
{
    [GeneratedRegex(@"^v?(?<major>\d+)\.(?<minor>\d+)\.(?<patch>\d+)(?:-(?<pre>[0-9A-Za-z.-]+))?(?:\+.*)?$")]
    private static partial Regex SemVerRegex();

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$")]
    private static partial Regex DockerTagRegex();

    public static bool IsValidDockerTag(string tag) => !string.IsNullOrWhiteSpace(tag) && DockerTagRegex().IsMatch(tag);

    public static string NormalizeTagVersion(string tagOrVersion)
    {
        var trimmed = (tagOrVersion ?? "").Trim();
        return trimmed.StartsWith("v", StringComparison.OrdinalIgnoreCase) && trimmed.Length > 1 && char.IsDigit(trimmed[1])
            ? trimmed[1..]
            : trimmed;
    }

    public static bool TryParse(string? input, out (int Major, int Minor, int Patch, string Pre) parsed)
    {
        parsed = default;
        if (string.IsNullOrWhiteSpace(input)) return false;
        var match = SemVerRegex().Match(input.Trim());
        if (!match.Success) return false;
        if (!int.TryParse(match.Groups["major"].Value, out var major) ||
            !int.TryParse(match.Groups["minor"].Value, out var minor) ||
            !int.TryParse(match.Groups["patch"].Value, out var patch))
        {
            return false;
        }
        parsed = (major, minor, patch, match.Groups["pre"].Value);
        return true;
    }

    public static int Compare(string? a, string? b)
    {
        var okA = TryParse(a, out var va);
        var okB = TryParse(b, out var vb);
        if (!okA && !okB) return string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
        if (!okA) return -1;
        if (!okB) return 1;

        var cmp = va.Major.CompareTo(vb.Major);
        if (cmp != 0) return cmp;
        cmp = va.Minor.CompareTo(vb.Minor);
        if (cmp != 0) return cmp;
        cmp = va.Patch.CompareTo(vb.Patch);
        if (cmp != 0) return cmp;

        if (string.IsNullOrEmpty(va.Pre) && string.IsNullOrEmpty(vb.Pre)) return 0;
        if (string.IsNullOrEmpty(va.Pre)) return 1;
        if (string.IsNullOrEmpty(vb.Pre)) return -1;
        return string.Compare(va.Pre, vb.Pre, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsNewer(string? candidate, string? current) => Compare(candidate, current) > 0;
}

public sealed class PlatformUpdateService(
    IDbContextFactory<ApplicationDbContext> factory,
    SettingsService settings,
    AuditService audit,
    AppVersionInfo versionInfo,
    PlatformStateEvents stateEvents,
    IConfiguration configuration,
    IHttpClientFactory? httpClientFactory = null,
    IMemoryCache? cache = null,
    NotificationService? notifications = null,
    ILogger<PlatformUpdateService>? logger = null)
{
    private const string DefaultReleasesUrl = "https://api.github.com/repos/arjunreddy-001/query-gate/releases?per_page=15";
    private const string ReleasesCacheKey = "platform:github-releases";
    private const string PendingScheduledCacheKey = "platform:pending-scheduled-update";
    private readonly SemaphoreSlim _triggerLock = new(1, 1);

    private sealed class GitHubReleaseDto
    {
        [JsonPropertyName("tag_name")] public string? TagName { get; set; }
        [JsonPropertyName("name")] public string? Name { get; set; }
        [JsonPropertyName("body")] public string? Body { get; set; }
        [JsonPropertyName("html_url")] public string? HtmlUrl { get; set; }
        [JsonPropertyName("published_at")] public DateTimeOffset? PublishedAt { get; set; }
        [JsonPropertyName("prerelease")] public bool Prerelease { get; set; }
        [JsonPropertyName("draft")] public bool Draft { get; set; }
    }

    private sealed class UpdaterHealthDto
    {
        [JsonPropertyName("ok")] public bool Ok { get; set; }
        [JsonPropertyName("dockerReady")] public bool DockerReady { get; set; }
        [JsonPropertyName("currentTag")] public string? CurrentTag { get; set; }
        [JsonPropertyName("activeJobId")] public string? ActiveJobId { get; set; }
    }

    private sealed class UpdaterJobDto
    {
        [JsonPropertyName("jobId")] public string? JobId { get; set; }
        [JsonPropertyName("status")] public string? Status { get; set; }
        [JsonPropertyName("phase")] public string? Phase { get; set; }
        [JsonPropertyName("logs")] public string? Logs { get; set; }
        [JsonPropertyName("error")] public string? Error { get; set; }
        [JsonPropertyName("rolledBack")] public bool RolledBack { get; set; }
    }

    private HttpClient CreateClient(string name) =>
        httpClientFactory?.CreateClient(name) ?? new HttpClient();

    private string ReleasesUrl =>
        string.IsNullOrWhiteSpace(configuration["Updates:ReleasesUrl"])
            ? DefaultReleasesUrl
            : configuration["Updates:ReleasesUrl"]!.Trim();

    private string? UpdaterEndpoint =>
        string.IsNullOrWhiteSpace(configuration["Updater:Endpoint"])
            ? null
            : configuration["Updater:Endpoint"]!.Trim().TrimEnd('/');

    private string? UpdaterToken => configuration["Updater:Token"];

    public async Task<UpdateCheckResult> CheckForUpdatesAsync(
        bool forceRefresh = false,
        bool includePrereleases = false,
        CancellationToken ct = default)
    {
        var cacheKey = $"{ReleasesCacheKey}:{includePrereleases}";
        if (!forceRefresh && cache is not null && cache.TryGetValue(cacheKey, out UpdateCheckResult? hit) && hit is not null)
        {
            return hit;
        }

        try
        {
            using var client = CreateClient("github-releases");
            client.Timeout = TimeSpan.FromSeconds(15);
            using var req = new HttpRequestMessage(HttpMethod.Get, ReleasesUrl);
            req.Headers.UserAgent.ParseAdd("QueryGate-Updater/1.0");
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

            using var resp = await client.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
            {
                return new UpdateCheckResult(
                    versionInfo.Version,
                    versionInfo.CommitSha,
                    [],
                    null,
                    DateTimeOffset.UtcNow,
                    $"GitHub Releases returned HTTP {(int)resp.StatusCode}.");
            }

            var dtos = await resp.Content.ReadFromJsonAsync<List<GitHubReleaseDto>>(cancellationToken: ct) ?? [];
            var releases = dtos
                .Where(d => !d.Draft && !string.IsNullOrWhiteSpace(d.TagName) && (includePrereleases || !d.Prerelease))
                .Select(d =>
                {
                    var tag = d.TagName!.Trim();
                    var normalized = SemVerComparer.NormalizeTagVersion(tag);
                    var isCurrent = SemVerComparer.Compare(normalized, versionInfo.Version) == 0;
                    var isNewer = SemVerComparer.IsNewer(normalized, versionInfo.Version);
                    return new ReleaseInfo(
                        tag,
                        normalized,
                        string.IsNullOrWhiteSpace(d.Name) ? tag : d.Name.Trim(),
                        d.Body ?? "",
                        d.HtmlUrl ?? "",
                        d.PublishedAt,
                        d.Prerelease,
                        isNewer,
                        isCurrent);
                })
                .OrderByDescending(r => r.PublishedAt ?? DateTimeOffset.MinValue)
                .ToList();

            var latest = releases.FirstOrDefault(r => !r.IsPrerelease) ?? releases.FirstOrDefault();
            var result = new UpdateCheckResult(versionInfo.Version, versionInfo.CommitSha, releases, latest, DateTimeOffset.UtcNow);
            cache?.Set(cacheKey, result, TimeSpan.FromMinutes(15));
            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger?.LogWarning(ex, "Failed to check GitHub Releases for updates");
            return new UpdateCheckResult(
                versionInfo.Version,
                versionInfo.CommitSha,
                [],
                null,
                DateTimeOffset.UtcNow,
                $"Could not reach release feed: {ex.Message}");
        }
    }

    public async Task<UpdaterStatus> GetUpdaterStatusAsync(CancellationToken ct = default)
    {
        var endpoint = UpdaterEndpoint;
        var token = UpdaterToken;
        if (string.IsNullOrWhiteSpace(endpoint) || string.IsNullOrWhiteSpace(token))
        {
            return new UpdaterStatus(false, false, false, null, null,
                "Manual deployment mode. Automated in-app updates require the Docker Compose updater sidecar.");
        }

        try
        {
            using var client = CreateClient("querygate-updater");
            client.Timeout = TimeSpan.FromSeconds(5);
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{endpoint}/health");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var resp = await client.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
            {
                return new UpdaterStatus(true, false, false, null, null,
                    $"Updater sidecar returned HTTP {(int)resp.StatusCode}.");
            }

            var dto = await resp.Content.ReadFromJsonAsync<UpdaterHealthDto>(cancellationToken: ct);
            if (dto is null)
            {
                return new UpdaterStatus(true, false, false, null, null, "Updater sidecar returned an empty response.");
            }

            return new UpdaterStatus(
                true,
                true,
                dto.DockerReady,
                dto.CurrentTag,
                dto.ActiveJobId,
                dto.DockerReady ? "Updater sidecar connected and ready." : "Updater sidecar connected, but Docker daemon is unavailable.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new UpdaterStatus(true, false, false, null, null, $"Updater sidecar unreachable: {ex.Message}");
        }
    }

    public async Task<PlatformUpdateJob?> GetPendingScheduledUpdateAsync(CancellationToken ct = default)
    {
        if (cache is not null && cache.TryGetValue(PendingScheduledCacheKey, out PlatformUpdateJob? cached))
        {
            return cached;
        }

        await using var db = await factory.CreateDbContextAsync(ct);
        var scheduled = await db.PlatformUpdateJobs.AsNoTracking()
            .Where(j => j.Status == UpdateJobStatus.Scheduled)
            .ToListAsync(ct);

        var next = scheduled.OrderBy(j => j.ScheduledForUtc ?? DateTimeOffset.MaxValue).FirstOrDefault();
        cache?.Set(PendingScheduledCacheKey, next, TimeSpan.FromMinutes(1));
        return next;
    }

    public async Task<PlatformUpdateJob?> GetActiveInProgressUpdateAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var jobs = await db.PlatformUpdateJobs.AsNoTracking()
            .Where(j => j.Status == UpdateJobStatus.InProgress)
            .ToListAsync(ct);
        return jobs.OrderByDescending(j => j.StartedAt ?? j.CreatedAt).FirstOrDefault();
    }

    public async Task<List<PlatformUpdateJob>> ListJobsAsync(int take = 25, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var all = await db.PlatformUpdateJobs.AsNoTracking().ToListAsync(ct);
        return all.OrderByDescending(j => j.CreatedAt).Take(take).ToList();
    }

    private OpResult ValidateUpgradeTarget(string targetVersion)
    {
        var cleanTarget = SemVerComparer.NormalizeTagVersion(targetVersion);
        if (!SemVerComparer.IsValidDockerTag(cleanTarget))
        {
            return OpResult.Fail("Target version tag contains invalid characters.");
        }
        if (!SemVerComparer.TryParse(cleanTarget, out _))
        {
            return OpResult.Fail("Target version must be a valid semantic version release.");
        }
        if (SemVerComparer.TryParse(versionInfo.Version, out _))
        {
            var cmp = SemVerComparer.Compare(cleanTarget, versionInfo.Version);
            if (cmp == 0)
            {
                return OpResult.Fail($"Version v{cleanTarget} is already running.");
            }
            if (cmp < 0)
            {
                return OpResult.Fail($"Downgrading from v{versionInfo.Version} to v{cleanTarget} is not allowed. Only upgrades to newer releases are supported.");
            }
        }
        return OpResult.Success(cleanTarget);
    }

    public async Task<OpResult> TriggerImmediateUpdateAsync(
        Actor actor,
        string targetVersion,
        string? releaseUrl = null,
        string? releaseNotes = null,
        string? customMaintenanceMessage = null,
        CancellationToken ct = default)
    {
        var validation = ValidateUpgradeTarget(targetVersion);
        if (!validation.Ok)
        {
            return validation;
        }
        var cleanTarget = validation.Value!;

        await _triggerLock.WaitAsync(ct);
        try
        {
            var status = await GetUpdaterStatusAsync(ct);
            if (!status.IsConfigured || !status.IsConnected || !status.DockerReady)
            {
                return OpResult.Fail(status.Message);
            }

            await using var db = await factory.CreateDbContextAsync(ct);
            if (await db.PlatformUpdateJobs.AnyAsync(j => j.Status == UpdateJobStatus.InProgress, ct))
            {
                return OpResult.Fail("An update is already in progress.");
            }

            var prevMode = await settings.GetPlatformBoolAsync("Platform:MaintenanceMode");
            var prevMessage = await settings.GetPlatformAsync("Platform:MaintenanceMessage");
            var activeMaintenanceMsg = string.IsNullOrWhiteSpace(customMaintenanceMessage)
                ? $"Query Gate is currently updating to v{cleanTarget} and will be back online shortly."
                : customMaintenanceMessage.Trim();

            var superseded = await db.PlatformUpdateJobs
                .Where(j => j.Status == UpdateJobStatus.Scheduled)
                .ToListAsync(ct);
            foreach (var s in superseded)
            {
                s.Status = UpdateJobStatus.Cancelled;
                s.CompletedAt = DateTimeOffset.UtcNow;
                s.ErrorMessage = "Superseded by immediate update.";
            }

            var now = DateTimeOffset.UtcNow;
            var job = new PlatformUpdateJob
            {
                FromVersion = versionInfo.Version,
                TargetVersion = cleanTarget,
                ReleaseUrl = releaseUrl,
                ReleaseNotes = releaseNotes,
                Status = UpdateJobStatus.InProgress,
                TriggerMode = "Immediate",
                MaintenanceMessage = activeMaintenanceMsg,
                PreviousMaintenanceMode = prevMode,
                PreviousMaintenanceMessage = prevMessage,
                RequestedByUserId = actor.UserId,
                RequestedByEmail = actor.UserName,
                CreatedAt = now,
                StartedAt = now
            };
            db.PlatformUpdateJobs.Add(job);
            await db.SaveChangesAsync(ct);

            await settings.SetPlatformAsync("Platform:MaintenanceMode", "true");
            await settings.SetPlatformAsync("Platform:MaintenanceMessage", activeMaintenanceMsg);
            InvalidateScheduledCache();
            stateEvents.NotifyChanged();

            await audit.TryWriteAsync(
                actor with { TenantId = WellKnownTenants.Platform },
                "Platform",
                "SystemUpdateStarted",
                "Success",
                $"mode=Immediate; from={versionInfo.Version}; to={cleanTarget}; jobId={job.Id}");

            var (ok, error) = await CallUpdaterTriggerAsync(job.Id, cleanTarget, versionInfo.Version, ct);
            if (!ok)
            {
                await MarkJobFailedAndRestoreAsync(job.Id, error ?? "Failed to contact updater sidecar.", null, actor, ct);
                return OpResult.Fail(error ?? "Failed to start update.");
            }

            return OpResult.Success($"Update to v{cleanTarget} started. Maintenance mode is active until the restart completes.");
        }
        finally
        {
            _triggerLock.Release();
        }
    }

    public async Task<OpResult> ScheduleUpdateAsync(
        Actor actor,
        string targetVersion,
        DateTimeOffset scheduledForUtc,
        string? releaseUrl = null,
        string? releaseNotes = null,
        string? customBannerMessage = null,
        string? customMaintenanceMessage = null,
        CancellationToken ct = default)
    {
        var validation = ValidateUpgradeTarget(targetVersion);
        if (!validation.Ok)
        {
            return validation;
        }
        var cleanTarget = validation.Value!;

        var utcTime = scheduledForUtc.ToUniversalTime();
        if (utcTime <= DateTimeOffset.UtcNow.AddMinutes(1))
        {
            return OpResult.Fail("Scheduled update time must be at least 1 minute in the future.");
        }

        var status = await GetUpdaterStatusAsync(ct);
        if (!status.IsConfigured)
        {
            return OpResult.Fail("Scheduled in-app updates require the Docker Compose updater sidecar.");
        }

        await using var db = await factory.CreateDbContextAsync(ct);
        if (await db.PlatformUpdateJobs.AnyAsync(j => j.Status == UpdateJobStatus.InProgress, ct))
        {
            return OpResult.Fail("An update is currently in progress.");
        }
        if (await db.PlatformUpdateJobs.AnyAsync(j => j.Status == UpdateJobStatus.Scheduled, ct))
        {
            return OpResult.Fail("Another update is already scheduled. Cancel the existing schedule first.");
        }

        var bannerMsg = string.IsNullOrWhiteSpace(customBannerMessage)
            ? $"Scheduled maintenance: Query Gate will update to v{cleanTarget} on {utcTime:MMM d, yyyy 'at' HH:mm 'UTC'}. Brief downtime is expected."
            : customBannerMessage.Trim();
        var maintMsg = string.IsNullOrWhiteSpace(customMaintenanceMessage)
            ? $"Query Gate is currently updating to v{cleanTarget} and will be back online shortly."
            : customMaintenanceMessage.Trim();

        var job = new PlatformUpdateJob
        {
            FromVersion = versionInfo.Version,
            TargetVersion = cleanTarget,
            ReleaseUrl = releaseUrl,
            ReleaseNotes = releaseNotes,
            Status = UpdateJobStatus.Scheduled,
            TriggerMode = "Scheduled",
            ScheduledForUtc = utcTime,
            ScheduledBannerMessage = bannerMsg,
            MaintenanceMessage = maintMsg,
            RequestedByUserId = actor.UserId,
            RequestedByEmail = actor.UserName,
            CreatedAt = DateTimeOffset.UtcNow
        };
        db.PlatformUpdateJobs.Add(job);
        await db.SaveChangesAsync(ct);

        InvalidateScheduledCache();
        stateEvents.NotifyChanged();

        await audit.TryWriteAsync(
            actor with { TenantId = WellKnownTenants.Platform },
            "Platform",
            "SystemUpdateScheduled",
            "Success",
            $"to={cleanTarget}; scheduledForUtc={utcTime:O}; jobId={job.Id}");

        return OpResult.Success($"Update to v{cleanTarget} scheduled for {utcTime:yyyy-MM-dd HH:mm} UTC.");
    }

    public async Task<OpResult> CancelScheduledUpdateAsync(Actor actor, Guid jobId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var job = await db.PlatformUpdateJobs.FirstOrDefaultAsync(j => j.Id == jobId, ct);
        if (job is null) return OpResult.Fail("Update job not found.");
        if (job.Status != UpdateJobStatus.Scheduled) return OpResult.Fail("Only scheduled updates can be cancelled.");

        job.Status = UpdateJobStatus.Cancelled;
        job.CompletedAt = DateTimeOffset.UtcNow;
        job.ErrorMessage = $"Cancelled by {actor.UserName}.";
        await db.SaveChangesAsync(ct);

        InvalidateScheduledCache();
        stateEvents.NotifyChanged();

        await audit.TryWriteAsync(
            actor with { TenantId = WellKnownTenants.Platform },
            "Platform",
            "SystemUpdateCancelled",
            "Success",
            $"to={job.TargetVersion}; jobId={job.Id}");

        return OpResult.Success("Scheduled update cancelled.");
    }

    public async Task ProcessDueUpdatesAsync(CancellationToken ct = default)
    {
        await _triggerLock.WaitAsync(ct);
        try
        {
            await using var db = await factory.CreateDbContextAsync(ct);
            if (await db.PlatformUpdateJobs.AnyAsync(j => j.Status == UpdateJobStatus.InProgress, ct))
            {
                return;
            }

            var scheduled = await db.PlatformUpdateJobs
                .Where(j => j.Status == UpdateJobStatus.Scheduled)
                .ToListAsync(ct);
            var now = DateTimeOffset.UtcNow;
            var due = scheduled
                .Where(j => j.ScheduledForUtc.HasValue && j.ScheduledForUtc.Value <= now)
                .OrderBy(j => j.ScheduledForUtc)
                .FirstOrDefault();
            if (due is null) return;

            var prevMode = await settings.GetPlatformBoolAsync("Platform:MaintenanceMode");
            var prevMessage = await settings.GetPlatformAsync("Platform:MaintenanceMessage");
            var activeMaintenanceMsg = string.IsNullOrWhiteSpace(due.MaintenanceMessage)
                ? $"Query Gate is currently updating to v{due.TargetVersion} and will be back online shortly."
                : due.MaintenanceMessage;

            due.Status = UpdateJobStatus.InProgress;
            due.StartedAt = now;
            due.PreviousMaintenanceMode = prevMode;
            due.PreviousMaintenanceMessage = prevMessage;
            due.MaintenanceMessage = activeMaintenanceMsg;
            await db.SaveChangesAsync(ct);

            await settings.SetPlatformAsync("Platform:MaintenanceMode", "true");
            await settings.SetPlatformAsync("Platform:MaintenanceMessage", activeMaintenanceMsg);
            InvalidateScheduledCache();
            stateEvents.NotifyChanged();

            var systemActor = new Actor(due.RequestedByUserId, due.RequestedByEmail, null, "PlatformUpdateWorker", WellKnownTenants.Platform);
            await audit.TryWriteAsync(
                systemActor,
                "Platform",
                "SystemUpdateStarted",
                "Success",
                $"mode=Scheduled; from={due.FromVersion}; to={due.TargetVersion}; jobId={due.Id}");

            var (ok, error) = await CallUpdaterTriggerAsync(due.Id, due.TargetVersion, versionInfo.Version, ct);
            if (!ok)
            {
                await MarkJobFailedAndRestoreAsync(due.Id, error ?? "Updater sidecar could not start scheduled update.", null, systemActor, ct);
            }
        }
        finally
        {
            _triggerLock.Release();
        }
    }

    public async Task PollInProgressUpdatesAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var active = await db.PlatformUpdateJobs
            .Where(j => j.Status == UpdateJobStatus.InProgress)
            .ToListAsync(ct);

        foreach (var job in active)
        {
            var remote = await GetUpdaterJobAsync(job.Id, ct);
            if (remote is null) continue;

            if (!string.IsNullOrWhiteSpace(remote.Logs) && !string.Equals(job.Logs, remote.Logs, StringComparison.Ordinal))
            {
                job.Logs = remote.Logs;
                await db.SaveChangesAsync(ct);
            }

            if (remote.Status is "failed" or "rolled_back")
            {
                var actor = new Actor(job.RequestedByUserId, job.RequestedByEmail, null, "PlatformUpdateWorker", WellKnownTenants.Platform);
                await MarkJobFailedAndRestoreAsync(
                    job.Id,
                    remote.Error ?? (remote.RolledBack ? "Update failed health check and was rolled back." : "Update failed."),
                    remote.Logs,
                    actor,
                    ct);
            }
        }
    }

    public async Task ReconcileOnStartupAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var inProgress = await db.PlatformUpdateJobs
            .Where(j => j.Status == UpdateJobStatus.InProgress)
            .ToListAsync(ct);

        if (inProgress.Count == 0) return;

        foreach (var job in inProgress)
        {
            UpdaterJobResponse? remote = null;
            try { remote = await GetUpdaterJobAsync(job.Id, ct); } catch { }

            if (!string.IsNullOrWhiteSpace(remote?.Logs))
            {
                job.Logs = remote.Logs;
            }

            var remoteFailed = remote?.Status is "failed" or "rolled_back" || remote?.RolledBack == true;
            var versionMatches = string.Equals(job.TargetVersion, "latest", StringComparison.OrdinalIgnoreCase)
                || SemVerComparer.Compare(versionInfo.Version, job.TargetVersion) == 0;
            var succeeded = !remoteFailed && (versionMatches || remote?.Status == "succeeded");

            job.Status = succeeded ? UpdateJobStatus.Succeeded : UpdateJobStatus.Failed;
            job.CompletedAt = DateTimeOffset.UtcNow;
            if (!succeeded)
            {
                job.ErrorMessage = remote?.Error
                    ?? $"Application started on v{versionInfo.Version} instead of target v{job.TargetVersion}.";
            }

            await db.SaveChangesAsync(ct);

            var restoredMode = job.PreviousMaintenanceMode ? "true" : "false";
            var restoredMsg = string.IsNullOrWhiteSpace(job.PreviousMaintenanceMessage)
                ? SettingsService.Definitions["Platform:MaintenanceMessage"].Default
                : job.PreviousMaintenanceMessage;

            await settings.SetPlatformAsync("Platform:MaintenanceMode", restoredMode);
            await settings.SetPlatformAsync("Platform:MaintenanceMessage", restoredMsg);
            InvalidateScheduledCache();
            stateEvents.NotifyChanged();

            var actor = new Actor(job.RequestedByUserId, job.RequestedByEmail, null, "StartupReconciler", WellKnownTenants.Platform);
            await audit.TryWriteAsync(
                actor,
                "Platform",
                succeeded ? "SystemUpdateCompleted" : "SystemUpdateFailed",
                succeeded ? "Success" : "Failed",
                succeeded
                    ? $"from={job.FromVersion}; to={versionInfo.Version}; jobId={job.Id}"
                    : $"from={job.FromVersion}; target={job.TargetVersion}; error={job.ErrorMessage}; jobId={job.Id}");

            if (notifications is not null)
            {
                try
                {
                    var title = succeeded ? $"Updated to v{versionInfo.Version}" : $"Update to v{job.TargetVersion} failed";
                    var msg = succeeded
                        ? $"Query Gate updated from v{job.FromVersion} to v{versionInfo.Version} and disabled maintenance mode automatically."
                        : $"Query Gate update to v{job.TargetVersion} did not complete: {job.ErrorMessage}";
                    await notifications.NotifyRoleAsync(Roles.SuperAdmin, title, msg, "/platform/settings?tab=updates");
                }
                catch { }
            }
        }
    }

    private async Task MarkJobFailedAndRestoreAsync(
        Guid jobId,
        string errorMessage,
        string? logs,
        Actor actor,
        CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var job = await db.PlatformUpdateJobs.FirstOrDefaultAsync(j => j.Id == jobId, ct);
        if (job is null || job.Status != UpdateJobStatus.InProgress) return;

        job.Status = UpdateJobStatus.Failed;
        job.CompletedAt = DateTimeOffset.UtcNow;
        job.ErrorMessage = errorMessage.Length > 2000 ? errorMessage[..2000] : errorMessage;
        if (!string.IsNullOrWhiteSpace(logs)) job.Logs = logs;
        await db.SaveChangesAsync(ct);

        var restoredMode = job.PreviousMaintenanceMode ? "true" : "false";
        var restoredMsg = string.IsNullOrWhiteSpace(job.PreviousMaintenanceMessage)
            ? SettingsService.Definitions["Platform:MaintenanceMessage"].Default
            : job.PreviousMaintenanceMessage;

        await settings.SetPlatformAsync("Platform:MaintenanceMode", restoredMode);
        await settings.SetPlatformAsync("Platform:MaintenanceMessage", restoredMsg);
        InvalidateScheduledCache();
        stateEvents.NotifyChanged();

        await audit.TryWriteAsync(
            actor with { TenantId = WellKnownTenants.Platform },
            "Platform",
            "SystemUpdateFailed",
            "Failed",
            $"to={job.TargetVersion}; error={job.ErrorMessage}; jobId={job.Id}");

        if (notifications is not null)
        {
            try
            {
                await notifications.NotifyRoleAsync(
                    Roles.SuperAdmin,
                    $"Update to v{job.TargetVersion} failed",
                    job.ErrorMessage,
                    "/platform/settings?tab=updates");
            }
            catch { }
        }
    }

    private async Task<(bool Ok, string? Error)> CallUpdaterTriggerAsync(
        Guid jobId,
        string targetTag,
        string rollbackTag,
        CancellationToken ct)
    {
        var endpoint = UpdaterEndpoint;
        var token = UpdaterToken;
        if (string.IsNullOrWhiteSpace(endpoint) || string.IsNullOrWhiteSpace(token))
        {
            return (false, "Updater sidecar is not configured.");
        }

        try
        {
            using var client = CreateClient("querygate-updater");
            client.Timeout = TimeSpan.FromSeconds(10);
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{endpoint}/update");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            req.Content = JsonContent.Create(new
            {
                jobId = jobId.ToString(),
                targetTag,
                rollbackTag
            });

            using var resp = await client.SendAsync(req, ct);
            if (resp.IsSuccessStatusCode) return (true, null);
            var body = await resp.Content.ReadAsStringAsync(ct);
            return (false, $"Updater rejected request (HTTP {(int)resp.StatusCode}): {body}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (false, $"Failed to contact updater sidecar: {ex.Message}");
        }
    }

    public async Task<UpdaterJobResponse?> GetUpdaterJobAsync(Guid jobId, CancellationToken ct = default)
    {
        var endpoint = UpdaterEndpoint;
        var token = UpdaterToken;
        if (string.IsNullOrWhiteSpace(endpoint) || string.IsNullOrWhiteSpace(token)) return null;

        try
        {
            using var client = CreateClient("querygate-updater");
            client.Timeout = TimeSpan.FromSeconds(4);
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{endpoint}/jobs/{jobId}");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var resp = await client.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return null;
            var dto = await resp.Content.ReadFromJsonAsync<UpdaterJobDto>(cancellationToken: ct);
            if (dto is null) return null;
            return new UpdaterJobResponse(
                dto.JobId ?? jobId.ToString(),
                dto.Status ?? "",
                dto.Phase ?? "",
                dto.Logs,
                dto.Error,
                dto.RolledBack);
        }
        catch
        {
            return null;
        }
    }

    private void InvalidateScheduledCache() => cache?.Remove(PendingScheduledCacheKey);
}
