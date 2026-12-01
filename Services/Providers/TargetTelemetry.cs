using System.Globalization;

namespace DbAccessManager.Services.Providers;

public sealed record TargetTelemetry(
    int? ActiveConnections = null,
    int? MaxConnections = null,
    string? DatabaseSize = null,
    double? CacheHitRatio = null,
    int? BlockedQueriesCount = null,
    int? InFlightQueries = null,
    int? AuditTotal24h = null,
    double? AuditErrorRate24h = null,
    long? AuditP95Ms24h = null,
    long? DatabaseSizeBytes = null)
{
    public static string FormatSizeFromBytes(long bytes)
    {
        var safeBytes = Math.Max(0, bytes);
        var mb = safeBytes / (1024.0 * 1024.0);
        var gb = safeBytes / (1024.0 * 1024.0 * 1024.0);
        return string.Create(CultureInfo.InvariantCulture, $"{mb:N2} MB ({gb:N2} GB)");
    }

    public static string FormatGbFromBytes(long bytes)
    {
        var safeBytes = Math.Max(0, bytes);
        var gb = safeBytes / (1024.0 * 1024.0 * 1024.0);
        return string.Create(CultureInfo.InvariantCulture, $"{gb:N2} GB");
    }

    public string? GetTableSizeDisplay()
    {
        if (DatabaseSizeBytes.HasValue)
        {
            return FormatGbFromBytes(DatabaseSizeBytes.Value);
        }
        return DatabaseSize;
    }
}
