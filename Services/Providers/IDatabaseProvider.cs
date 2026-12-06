using System.Data.Common;
using DbAccessManager.Data;

namespace DbAccessManager.Services.Providers;

public interface IDatabaseProvider
{
    DatabaseEngine Engine { get; }
    string DisplayName { get; }
    DbConnection CreateConnection(string connectionString);
    (bool Valid, string? Error) ValidateConnectionString(string connectionString);
    Task<(bool Ok, string Message)> TestAsync(string connectionString);
    Task<TargetTelemetry> CollectTelemetryAsync(string connectionString, CancellationToken ct = default);
    Task<List<DbObjectInfo>> LoadMetadataAsync(string connectionString, CancellationToken ct = default);
    Task<ExecutionPlanDto?> ExplainPlanAsync(string connectionString, string sql, int timeoutSeconds, CancellationToken ct = default);
    (string Outcome, string ErrorMessage, int? ErrorLine) TranslateException(Exception ex, int timeoutSeconds);
    (string Outcome, string ErrorMessage, int? ErrorLine) TranslateException(Exception ex, int timeoutSeconds, string? sqlText) =>
        TranslateException(ex, timeoutSeconds);
    void RegisterMessageListener(DbConnection connection, Action<string> onMessage);
    string FormatParameterName(string cleanName) => "@" + cleanName;

    Task<List<TableIndexInfo>> GetIndexesAsync(string connectionString, string? schema = null, string? tableName = null, CancellationToken ct = default)
        => Task.FromResult<List<TableIndexInfo>>([]);

    Task<List<MissingIndexRecommendation>> FindMissingIndexesAsync(string connectionString, string? schema = null, string? tableName = null, CancellationToken ct = default)
        => Task.FromResult<List<MissingIndexRecommendation>>([]);

    Task<List<TableStorageInfo>> GetTableStorageAsync(string connectionString, CancellationToken ct = default)
        => Task.FromResult<List<TableStorageInfo>>([]);

    Task<string?> GetGuardedObjectScriptAsync(string connectionString, string schema, string objectName, string objectType, ScriptMode mode, string? columnName = null, CancellationToken ct = default)
        => Task.FromResult<string?>(null);
}
