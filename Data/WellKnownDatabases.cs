namespace DbAccessManager.Data;

/// <summary>
/// Reserved identifiers and metadata for built-in system databases.
/// </summary>
public static class WellKnownDatabases
{
    public static readonly Guid QueryGate = new("00000000-0000-0000-0000-000000000010");
    public const string QueryGateName = "Query Gate";
    public const string QueryGateEnvironment = "System";
    public const string QueryGateDescription = "Query Gate internal platform database (read-only transparency target).";
}
