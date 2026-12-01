namespace DbAccessManager.Services;

public static class UserAvatarPresets
{
    public sealed record Preset(string Key, string Label, string Category, string? SvgMarkup = null);

    public const string DefaultKey = "";
    public const string CategoryFaces = "Faces";
    public const string CategoryCharacters = "Characters";
    public const string CategoryAnimals = "Animals";
    public const string CategoryColors = "Colors";

    public static readonly IReadOnlyList<string> Categories =
    [
        CategoryFaces,
        CategoryCharacters,
        CategoryAnimals,
        CategoryColors,
    ];

    public static readonly IReadOnlyList<Preset> All =
    [
        // Faces
        new("face-alex", "Alex", CategoryFaces, SvgWrap("#38bdf8", "#0284c7",
            "<path d='M16 62c1-11 8-17 16-17s15 6 16 17' fill='#1e293b'/>" +
            "<circle cx='32' cy='28' r='12' fill='#fed7aa'/>" +
            "<path d='M20 26c0-8 5-13 12-13s12 5 12 13c-3-4-7-5-12-5s-9 1-12 5z' fill='#1e293b'/>" +
            "<circle cx='27.5' cy='28.5' r='1.6' fill='#0f172a'/>" +
            "<circle cx='36.5' cy='28.5' r='1.6' fill='#0f172a'/>" +
            "<path d='M28 33.5c2 2 6 2 8 0' stroke='#9a3412' stroke-width='1.8' stroke-linecap='round' fill='none'/>")),
        new("face-maya", "Maya", CategoryFaces, SvgWrap("#a78bfa", "#7c3aed",
            "<path d='M17 40c0-14 6-24 15-24s15 10 15 24' fill='#312e81'/>" +
            "<path d='M16 62c1-10 7-16 16-16s15 6 16 16' fill='#f43f5e'/>" +
            "<circle cx='32' cy='29' r='11.5' fill='#f5cba7'/>" +
            "<path d='M20 26c2-7 8-10 12-10s10 3 12 10c-4-3-8-4-12-4s-8 1-12 4z' fill='#312e81'/>" +
            "<rect x='23.5' y='26.5' width='6.5' height='5' rx='1.8' fill='none' stroke='#1e1b4b' stroke-width='1.5'/>" +
            "<rect x='34' y='26.5' width='6.5' height='5' rx='1.8' fill='none' stroke='#1e1b4b' stroke-width='1.5'/>" +
            "<path d='M30 29h4' stroke='#1e1b4b' stroke-width='1.5'/>" +
            "<circle cx='26.8' cy='29' r='1.2' fill='#1e1b4b'/>" +
            "<circle cx='37.2' cy='29' r='1.2' fill='#1e1b4b'/>" +
            "<path d='M28.5 34.5c1.8 1.6 5.2 1.6 7 0' stroke='#7c2d12' stroke-width='1.7' stroke-linecap='round' fill='none'/>")),
        new("face-liam", "Liam", CategoryFaces, SvgWrap("#4ade80", "#15803d",
            "<path d='M16 62c1-11 8-17 16-17s15 6 16 17' fill='#0f766e'/>" +
            "<circle cx='32' cy='28' r='12' fill='#fde68a'/>" +
            "<path d='M20 25c1-8 6-12 12-12s11 4 12 12c-3-3-7-4-12-4s-9 1-12 4z' fill='#78350f'/>" +
            "<path d='M21 31c1 6 5 9 11 9s10-3 11-9c-2 2-5 3-11 3s-9-1-11-3z' fill='#78350f'/>" +
            "<circle cx='27.5' cy='27.5' r='1.5' fill='#1e293b'/>" +
            "<circle cx='36.5' cy='27.5' r='1.5' fill='#1e293b'/>" +
            "<path d='M28.5 32.5c2 1.6 5 1.6 7 0' stroke='#fde68a' stroke-width='1.6' stroke-linecap='round' fill='none'/>")),
        new("face-zara", "Zara", CategoryFaces, SvgWrap("#fb923c", "#c2410c",
            "<circle cx='32' cy='15' r='7.5' fill='#1c1917'/>" +
            "<path d='M16 62c1-11 8-17 16-17s15 6 16 17' fill='#fbbf24'/>" +
            "<circle cx='32' cy='29' r='12' fill='#8d5524'/>" +
            "<path d='M20 26c1-7 6-11 12-11s11 4 12 11c-3-3-7-4-12-4s-9 1-12 4z' fill='#1c1917'/>" +
            "<circle cx='20' cy='32' r='2' fill='#fbbf24'/>" +
            "<circle cx='44' cy='32' r='2' fill='#fbbf24'/>" +
            "<circle cx='27.5' cy='28.5' r='1.5' fill='#0f172a'/>" +
            "<circle cx='36.5' cy='28.5' r='1.5' fill='#0f172a'/>" +
            "<path d='M27.5 34c2.3 2.2 6.7 2.2 9 0' stroke='#fef3c7' stroke-width='1.8' stroke-linecap='round' fill='none'/>")),
        new("face-noah", "Noah", CategoryFaces, SvgWrap("#2dd4bf", "#0f766e",
            "<path d='M16 62c1-11 8-17 16-17s15 6 16 17' fill='#334155'/>" +
            "<path d='M19 29a13 13 0 0 1 26 0' stroke='#0f172a' stroke-width='3' fill='none'/>" +
            "<rect x='16.5' y='26' width='4.5' height='8' rx='2' fill='#0f172a'/>" +
            "<rect x='43' y='26' width='4.5' height='8' rx='2' fill='#0f172a'/>" +
            "<circle cx='32' cy='29' r='11.5' fill='#e0ac69'/>" +
            "<path d='M21 25c2-6 7-8 11-8s9 2 11 8c-4-2-8-3-11-3s-7 1-11 3z' fill='#292524'/>" +
            "<circle cx='27.5' cy='29' r='1.5' fill='#0f172a'/>" +
            "<circle cx='36.5' cy='29' r='1.5' fill='#0f172a'/>" +
            "<path d='M28.5 34c2 1.6 5 1.6 7 0' stroke='#7c2d12' stroke-width='1.7' stroke-linecap='round' fill='none'/>")),
        new("face-aria", "Aria", CategoryFaces, SvgWrap("#fb7185", "#be123c",
            "<circle cx='22' cy='25' r='7' fill='#9a3412'/>" +
            "<circle cx='42' cy='25' r='7' fill='#9a3412'/>" +
            "<circle cx='32' cy='18' r='8' fill='#9a3412'/>" +
            "<path d='M16 62c1-10 8-16 16-16s15 6 16 16' fill='#6366f1'/>" +
            "<circle cx='32' cy='29' r='11.5' fill='#ffedd5'/>" +
            "<path d='M21 26c2-5 6-8 11-8s9 3 11 8c-4-2-7-3-11-3s-7 1-11 3z' fill='#9a3412'/>" +
            "<circle cx='27.5' cy='29' r='1.5' fill='#1e293b'/>" +
            "<circle cx='36.5' cy='29' r='1.5' fill='#1e293b'/>" +
            "<circle cx='24.5' cy='32' r='1.4' fill='#fda4af'/>" +
            "<circle cx='39.5' cy='32' r='1.4' fill='#fda4af'/>" +
            "<path d='M28.5 34.5c2 1.6 5 1.6 7 0' stroke='#9a3412' stroke-width='1.7' stroke-linecap='round' fill='none'/>")),
        new("face-kai", "Kai", CategoryFaces, SvgWrap("#818cf8", "#4338ca",
            "<path d='M16 62c1-11 8-17 16-17s15 6 16 17' fill='#0284c7'/>" +
            "<circle cx='32' cy='29' r='11.5' fill='#fde0b2'/>" +
            "<path d='M20 27c0-9 5-14 12-14s12 5 12 14c-3-4-6-6-12-6s-9 2-12 6z' fill='#0f172a'/>" +
            "<circle cx='27' cy='29' r='3.6' fill='none' stroke='#1e293b' stroke-width='1.4'/>" +
            "<circle cx='37' cy='29' r='3.6' fill='none' stroke='#1e293b' stroke-width='1.4'/>" +
            "<path d='M30.6 29h2.8' stroke='#1e293b' stroke-width='1.4'/>" +
            "<circle cx='27' cy='29' r='1.2' fill='#0f172a'/>" +
            "<circle cx='37' cy='29' r='1.2' fill='#0f172a'/>" +
            "<path d='M29 34.5c1.8 1.3 4.2 1.3 6 0' stroke='#9a3412' stroke-width='1.6' stroke-linecap='round' fill='none'/>")),
        new("face-sam", "Sam", CategoryFaces, SvgWrap("#34d399", "#047857",
            "<path d='M16 62c1-11 8-17 16-17s15 6 16 17' fill='#ea580c'/>" +
            "<circle cx='32' cy='28' r='12' fill='#c68642'/>" +
            "<circle cx='24' cy='19' r='4.5' fill='#1c1917'/>" +
            "<circle cx='32' cy='17' r='5' fill='#1c1917'/>" +
            "<circle cx='40' cy='19' r='4.5' fill='#1c1917'/>" +
            "<circle cx='27.5' cy='28.5' r='1.5' fill='#0f172a'/>" +
            "<circle cx='36.5' cy='28.5' r='1.5' fill='#0f172a'/>" +
            "<path d='M28 33.5c2.2 1.8 5.8 1.8 8 0' stroke='#431407' stroke-width='1.7' stroke-linecap='round' fill='none'/>")),

        // Characters
        new("char-astronaut", "Astronaut", CategoryCharacters, SvgWrap("#1e293b", "#0f172a",
            "<circle cx='15' cy='16' r='1.2' fill='#fef08a'/>" +
            "<circle cx='49' cy='19' r='1.5' fill='#fef08a'/>" +
            "<circle cx='50' cy='40' r='1' fill='#e2e8f0'/>" +
            "<path d='M16 62c1-10 8-15 16-15s15 5 16 15' fill='#f8fafc'/>" +
            "<circle cx='32' cy='30' r='15' fill='#f8fafc'/>" +
            "<rect x='21' y='21' width='22' height='16' rx='8' fill='#0284c7'/>" +
            "<path d='M24 25c2-1.5 5-2 8-2' stroke='#bae6fd' stroke-width='2' stroke-linecap='round' fill='none'/>" +
            "<rect x='26' y='50' width='12' height='5' rx='1.5' fill='#38bdf8'/>")),
        new("char-robot", "Robot", CategoryCharacters, SvgWrap("#60a5fa", "#1d4ed8",
            "<line x1='32' y1='11' x2='32' y2='18' stroke='#e2e8f0' stroke-width='2.5'/>" +
            "<circle cx='32' cy='10' r='3' fill='#fbbf24'/>" +
            "<rect x='17' y='18' width='30' height='25' rx='7' fill='#e2e8f0'/>" +
            "<rect x='13' y='26' width='4' height='9' rx='2' fill='#94a3b8'/>" +
            "<rect x='47' y='26' width='4' height='9' rx='2' fill='#94a3b8'/>" +
            "<circle cx='25.5' cy='28.5' r='3.2' fill='#0f172a'/>" +
            "<circle cx='38.5' cy='28.5' r='3.2' fill='#0f172a'/>" +
            "<circle cx='25.5' cy='28.5' r='1.4' fill='#38bdf8'/>" +
            "<circle cx='38.5' cy='28.5' r='1.4' fill='#38bdf8'/>" +
            "<rect x='24' y='35.5' width='16' height='3.5' rx='1.7' fill='#475569'/>" +
            "<path d='M19 62c1-8 6-13 13-13s12 5 13 13' fill='#cbd5e1'/>")),
        new("char-coder", "Developer", CategoryCharacters, SvgWrap("#334155", "#0f172a",
            "<path d='M14 62c2-12 9-19 18-19s16 7 18 19' fill='#6366f1'/>" +
            "<circle cx='32' cy='29' r='13' fill='#4f46e5'/>" +
            "<circle cx='32' cy='30' r='10' fill='#fed7aa'/>" +
            "<rect x='23' y='26' width='18' height='7' rx='3' fill='#0f172a'/>" +
            "<path d='M27 28.5l-2 1.5 2 1.5M37 28.5l2 1.5-2 1.5M33 27.5l-2 4' stroke='#38bdf8' stroke-width='1.4' stroke-linecap='round' stroke-linejoin='round' fill='none'/>")),
        new("char-wizard", "Wizard", CategoryCharacters, SvgWrap("#7c3aed", "#4c1d95",
            "<path d='M16 62c1-10 8-16 16-16s15 6 16 16' fill='#312e81'/>" +
            "<circle cx='32' cy='33' r='10.5' fill='#fde68a'/>" +
            "<path d='M23 36c2 7 6 11 9 11s7-4 9-11c-3 2-6 3-9 3s-6-1-9-3z' fill='#f8fafc'/>" +
            "<path d='M16 26h32L35 9z' fill='#1e1b4b'/>" +
            "<ellipse cx='32' cy='26' rx='18' ry='3.5' fill='#312e81'/>" +
            "<circle cx='32' cy='18' r='2.3' fill='#fbbf24'/>" +
            "<circle cx='28' cy='31.5' r='1.4' fill='#1e1b4b'/>" +
            "<circle cx='36' cy='31.5' r='1.4' fill='#1e1b4b'/>")),
        new("char-detective", "Detective", CategoryCharacters, SvgWrap("#f59e0b", "#b45309",
            "<path d='M16 62c1-10 8-16 16-16s15 6 16 16' fill='#451a03'/>" +
            "<circle cx='32' cy='31' r='11' fill='#fed7aa'/>" +
            "<path d='M18 24h28l-4-9H22z' fill='#292524'/>" +
            "<ellipse cx='32' cy='24' rx='17' ry='3' fill='#44403c'/>" +
            "<circle cx='37' cy='33' r='5.5' fill='#bae6fd' stroke='#0f172a' stroke-width='2'/>" +
            "<line x1='41' y1='37' x2='46' y2='42' stroke='#0f172a' stroke-width='2.4' stroke-linecap='round'/>" +
            "<circle cx='27' cy='31' r='1.4' fill='#0f172a'/>")),
        new("char-ninja", "Ninja", CategoryCharacters, SvgWrap("#ef4444", "#991b1b",
            "<path d='M16 62c1-10 8-16 16-16s15 6 16 16' fill='#0f172a'/>" +
            "<circle cx='32' cy='29' r='13' fill='#0f172a'/>" +
            "<rect x='21' y='24' width='22' height='8' rx='4' fill='#fed7aa'/>" +
            "<rect x='19' y='19' width='26' height='4' rx='2' fill='#ef4444'/>" +
            "<circle cx='27.5' cy='28' r='1.6' fill='#0f172a'/>" +
            "<circle cx='36.5' cy='28' r='1.6' fill='#0f172a'/>")),

        // Animals
        new("animal-fox", "Fox", CategoryAnimals, SvgWrap("#38bdf8", "#0369a1",
            "<polygon points='17,15 27,24 18,32' fill='#ea580c'/>" +
            "<polygon points='47,15 37,24 46,32' fill='#ea580c'/>" +
            "<circle cx='32' cy='34' r='14' fill='#f97316'/>" +
            "<path d='M18 35c4 0 8 4 14 13 6-9 10-13 14-13 0 8-6 14-14 14s-14-6-14-14z' fill='#fff7ed'/>" +
            "<circle cx='26.5' cy='32' r='1.8' fill='#0f172a'/>" +
            "<circle cx='37.5' cy='32' r='1.8' fill='#0f172a'/>" +
            "<circle cx='32' cy='39.5' r='2.5' fill='#0f172a'/>")),
        new("animal-cat", "Cat", CategoryAnimals, SvgWrap("#f472b6", "#be185d",
            "<polygon points='18,16 28,25 19,33' fill='#334155'/>" +
            "<polygon points='46,16 36,25 45,33' fill='#334155'/>" +
            "<circle cx='32' cy='35' r='14' fill='#475569'/>" +
            "<ellipse cx='32' cy='39' rx='8' ry='6' fill='#f1f5f9'/>" +
            "<circle cx='26.5' cy='33' r='2' fill='#fde047'/>" +
            "<circle cx='37.5' cy='33' r='2' fill='#fde047'/>" +
            "<circle cx='26.5' cy='33' r='1' fill='#0f172a'/>" +
            "<circle cx='37.5' cy='33' r='1' fill='#0f172a'/>" +
            "<polygon points='30,37.5 34,37.5 32,40' fill='#fb7185'/>")),
        new("animal-owl", "Owl", CategoryAnimals, SvgWrap("#a855f7", "#6b21a8",
            "<circle cx='32' cy='34' r='15' fill='#78350f'/>" +
            "<polygon points='20,21 26,25 20,29' fill='#92400e'/>" +
            "<polygon points='44,21 38,25 44,29' fill='#92400e'/>" +
            "<circle cx='26' cy='32' r='6' fill='#fef3c7'/>" +
            "<circle cx='38' cy='32' r='6' fill='#fef3c7'/>" +
            "<circle cx='26' cy='32' r='2.5' fill='#0f172a'/>" +
            "<circle cx='38' cy='32' r='2.5' fill='#0f172a'/>" +
            "<polygon points='29.5,36 34.5,36 32,41' fill='#f59e0b'/>")),
        new("animal-panda", "Panda", CategoryAnimals, SvgWrap("#4ade80", "#15803d",
            "<circle cx='20' cy='21' r='5.5' fill='#0f172a'/>" +
            "<circle cx='44' cy='21' r='5.5' fill='#0f172a'/>" +
            "<circle cx='32' cy='35' r='14.5' fill='#f8fafc'/>" +
            "<ellipse cx='26' cy='33' rx='4.2' ry='5' transform='rotate(-15 26 33)' fill='#0f172a'/>" +
            "<ellipse cx='38' cy='33' rx='4.2' ry='5' transform='rotate(15 38 33)' fill='#0f172a'/>" +
            "<circle cx='26' cy='32.5' r='1.4' fill='#ffffff'/>" +
            "<circle cx='38' cy='32.5' r='1.4' fill='#ffffff'/>" +
            "<ellipse cx='32' cy='39' rx='2.6' ry='1.8' fill='#0f172a'/>")),
        new("animal-bear", "Bear", CategoryAnimals, SvgWrap("#fbbf24", "#b45309",
            "<circle cx='20' cy='21' r='5.5' fill='#78350f'/>" +
            "<circle cx='44' cy='21' r='5.5' fill='#78350f'/>" +
            "<circle cx='32' cy='35' r='14.5' fill='#92400e'/>" +
            "<ellipse cx='32' cy='39' rx='7' ry='5.5' fill='#fde68a'/>" +
            "<circle cx='26.5' cy='32.5' r='1.8' fill='#0f172a'/>" +
            "<circle cx='37.5' cy='32.5' r='1.8' fill='#0f172a'/>" +
            "<ellipse cx='32' cy='37.5' rx='2.6' ry='1.8' fill='#451a03'/>")),
        new("animal-penguin", "Penguin", CategoryAnimals, SvgWrap("#22d3ee", "#0e7490",
            "<circle cx='32' cy='34' r='15' fill='#0f172a'/>" +
            "<path d='M21 35c0-7 4-11 11-11s11 4 11 11c0 8-5 13-11 13s-11-5-11-13z' fill='#f8fafc'/>" +
            "<circle cx='27' cy='31.5' r='1.8' fill='#0f172a'/>" +
            "<circle cx='37' cy='31.5' r='1.8' fill='#0f172a'/>" +
            "<polygon points='28.5,35 35.5,35 32,39.5' fill='#f97316'/>")),

        // Colors (Initials)
        new(DefaultKey, "Default", CategoryColors),
        new("ocean", "Ocean", CategoryColors),
        new("forest", "Forest", CategoryColors),
        new("sunset", "Sunset", CategoryColors),
        new("rose", "Rose", CategoryColors),
        new("violet", "Violet", CategoryColors),
        new("amber", "Amber", CategoryColors),
        new("slate", "Slate", CategoryColors),
        new("teal", "Teal", CategoryColors),
        new("crimson", "Crimson", CategoryColors),
        new("indigo", "Indigo", CategoryColors),
        new("mint", "Mint", CategoryColors),
    ];

    private static string SvgWrap(string bgLight, string bgDark, string inner) =>
        $"<svg viewBox='0 0 64 64' aria-hidden='true' focusable='false'>" +
        $"<circle cx='32' cy='32' r='32' fill='{bgDark}'/>" +
        $"<circle cx='32' cy='32' r='32' fill='{bgLight}' opacity='0.45'/>" +
        inner +
        "</svg>";

    private static readonly Dictionary<string, Preset> ByKey = All.ToDictionary(p => p.Key, StringComparer.Ordinal);

    public static IReadOnlyList<Preset> ByCategory(string category) =>
        All.Where(p => string.Equals(p.Category, category, StringComparison.Ordinal)).ToList();

    public static bool IsValid(string? key) => key is null || ByKey.ContainsKey(key);

    public static string Normalize(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return DefaultKey;
        var trimmed = key.Trim().ToLowerInvariant();
        return ByKey.ContainsKey(trimmed) ? trimmed : DefaultKey;
    }

    public static string CssClass(string? key)
    {
        var norm = Normalize(key);
        return string.IsNullOrEmpty(norm) ? "" : $"avatar-preset-{norm}";
    }

    public static string? GetSvg(string? key)
    {
        var norm = Normalize(key);
        return ByKey.TryGetValue(norm, out var preset) ? preset.SvgMarkup : null;
    }
}
