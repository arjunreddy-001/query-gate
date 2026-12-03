using Microsoft.Extensions.Caching.Memory;

namespace DbAccessManager.Services;

public static class LayoutUserCache
{
    public static string Key(string? userId, bool isSuperAdmin) => $"layout:user:{userId}:{isSuperAdmin}";

    public static void Invalidate(IMemoryCache cache, string userId)
    {
        cache.Remove(Key(userId, true));
        cache.Remove(Key(userId, false));
    }
}
