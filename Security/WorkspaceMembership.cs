using System.Security.Claims;
using DbAccessManager.Data;
using Microsoft.EntityFrameworkCore;

namespace DbAccessManager.Security;

public static class WorkspaceMembership
{
    public static bool IsSuperAdmin(ClaimsPrincipal? user) =>
        user?.IsInRole(Roles.SuperAdmin) == true;

    public static Task<bool> IsMemberAsync(ApplicationDbContext db, string userId, Guid tenantId, CancellationToken ct = default) =>
        db.UserTenantMemberships.IgnoreQueryFilters()
            .AsNoTracking()
            .AnyAsync(m => m.UserId == userId && m.TenantId == tenantId, ct);

    public static async Task<bool> CanAccessWorkspaceAsync(
        ApplicationDbContext db,
        ClaimsPrincipal? user,
        string userId,
        Guid tenantId,
        CancellationToken ct = default)
    {
        if (IsSuperAdmin(user)) return true;
        return await IsMemberAsync(db, userId, tenantId, ct);
    }
}