using System;
using System.Diagnostics;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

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

    /// <summary>
    /// Best-effort post-commit invalidation of both subdomain and tenant-id
    /// access snapshots. Failure on one key does not prevent attempting the
    /// other and does not turn a committed tenant mutation into a visible error.
    /// </summary>
    public static async Task InvalidateAsync(
        this ICacheService cache,
        Guid tenantId,
        string subdomain,
        ILogger? logger = null)
    {
        await RemoveBestEffortAsync(cache, Snapshot(subdomain), logger);
        await RemoveBestEffortAsync(cache, Access(tenantId), logger);
    }

    /// <summary>Invalidates both access snapshots for the tenant entity.</summary>
    public static Task InvalidateTenantAsync(
        this ICacheService cache,
        Domain.Entities.Tenant tenant,
        ILogger? logger = null)
        => cache.InvalidateAsync(tenant.Id, tenant.Subdomain, logger);

    private static async Task RemoveBestEffortAsync(ICacheService cache, string key, ILogger? logger)
    {
        try
        {
            await cache.RemoveAsync(key);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (logger is not null)
            {
                logger.LogWarning(ex, "Post-commit tenant cache invalidation failed for key '{CacheKey}'.", key);
            }
            else
            {
                Trace.TraceWarning($"[MediQueue.Cache] Post-commit tenant cache invalidation failed for key '{key}'. Exception: {ex.GetType().Name}: {ex.Message}");
            }
        }
    }
}

