namespace DbAccessManager.Services;

public static class UserAvatarPresets
{
    public sealed record Preset(string Key, string Label);

    public const string DefaultKey = "";

    public static readonly IReadOnlyList<Preset> All =
    [
        new(DefaultKey, "Default"),
        new("ocean", "Ocean"),
        new("forest", "Forest"),
        new("sunset", "Sunset"),
        new("rose", "Rose"),
        new("violet", "Violet"),
        new("amber", "Amber"),
        new("slate", "Slate"),
        new("teal", "Teal"),
        new("crimson", "Crimson"),
        new("indigo", "Indigo"),
        new("mint", "Mint"),
    ];

    private static readonly HashSet<string> ValidKeys = new(All.Select(p => p.Key), StringComparer.Ordinal);

    public static bool IsValid(string? key) => key is null || ValidKeys.Contains(key);

    public static string Normalize(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return DefaultKey;
        var trimmed = key.Trim().ToLowerInvariant();
        return ValidKeys.Contains(trimmed) ? trimmed : DefaultKey;
    }

    public static string CssClass(string? key)
    {
        var norm = Normalize(key);
        return string.IsNullOrEmpty(norm) ? "" : $"avatar-preset-{norm}";
    }
}