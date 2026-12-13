using System;
using System.Threading.Tasks;

namespace MediQueue.Application.Interfaces;

/// <summary>
/// Central cache-key format and invalidation for tenant access-relevant
/// snapshots. Both host-based tenant resolution (<see cref="Snapshot"/>)
/// and JWT access gating (<see cref="Access"/>) rely on these entries staying
/// fresh: any command that mutates tenant access state MUST invalidate via
/// <see cref="InvalidateAsync"/> or <see cref="InvalidateTenantAsync"/>.
/// </summary>
public static class TenantCacheKeys
{
    /// <summary>Host-resolution snapshot: tenant:{subdomain}.</summary>
    public static string Snapshot(string subdomain)
        => $"tenant:{subdomain.Trim().ToLowerInvariant()}";

    /// <summary>JWT access-gate snapshot: tenant-access:{tenantId}.</summary>
    public static string Access(Guid tenantId)
        => $"tenant-access:{tenantId}";

    /// <summary>Invalidates both subdomain and tenant-id access snapshots.</summary>
    public static async Task InvalidateAsync(this ICacheService cache, Guid tenantId, string subdomain)
    {
        await cache.RemoveAsync(Snapshot(subdomain));
        await cache.RemoveAsync(Access(tenantId));
    }

    /// <summary>Invalidates both access snapshots for the tenant entity.</summary>
    public static Task InvalidateTenantAsync(this ICacheService cache, Domain.Entities.Tenant tenant)
        => cache.InvalidateAsync(tenant.Id, tenant.Subdomain);
}

