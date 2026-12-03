using DbAccessManager.Security;

namespace DbAccessManager.Components.Shared;

public sealed class AccessGrantSelection
{
    public HashSet<Guid> DatabaseIds { get; } = [];
    public HashSet<string> CustomCodes { get; } = [Perm.Select];
    public string PresetKey { get; set; } = "read";
    public DateTime? Expires { get; set; }

    public IReadOnlyList<string> Codes() => PresetKey == "custom"
        ? CustomCodes.ToList()
        : Perm.AccessPresets.FirstOrDefault(p => p.Key == PresetKey)?.Codes ?? [];

    public bool HasAccessToGrant => DatabaseIds.Count > 0;

    public void Reset()
    {
        DatabaseIds.Clear();
        CustomCodes.Clear();
        CustomCodes.Add(Perm.Select);
        PresetKey = "read";
        Expires = null;
    }
}
