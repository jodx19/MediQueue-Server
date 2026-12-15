using System;
using System.Diagnostics;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MediQueue.Application.Common.Caching;

namespace MediQueue.Application.Interfaces;

/// <summary>
/// Central cache-key format and invalidation for tenant access-relevant
/// snapshots. Both host-based tenant resolution (<see cref="Snapshot"/> /
/// <see cref="TryVersionedSnapshot"/>) and JWT access gating (<see cref="Access"/> /
/// <see cref="TryVersionedAccess"/>) rely on these entries staying fresh:
/// any command that mutates tenant access state MUST invalidate via
/// <see cref="AdvanceTenantGenerationsAsync"/> (which advances generation tokens
/// AND clears legacy unversioned keys via <see cref="InvalidateAsync"/>).
/// </summary>
public static class TenantCacheKeys
{
    /// <summary>Legacy/unversioned host-resolution snapshot key: tenant:{subdomain}.</summary>
    public static string Snapshot(string subdomain)
        => $"tenant:{subdomain.Trim().ToLowerInvariant()}";

    /// <summary>Legacy/unversioned JWT access-gate snapshot key: tenant-access:{tenantId}.</summary>
    public static string Access(Guid tenantId)
        => $"tenant-access:{tenantId}";

    /// <summary>Generation key governing host-resolution snapshots for <paramref name="subdomain"/>.</summary>
    public static string SnapshotGeneration(string subdomain)
        => $"mq:gen:tenant-snapshot:{subdomain.Trim().ToLowerInvariant()}";

    /// <summary>Generation key governing JWT access-gate snapshots for <paramref name="tenantId"/>.</summary>
    public static string AccessGeneration(Guid tenantId)
        => $"mq:gen:tenant-access:{tenantId:D}";

    /// <summary>Builds a generation-versioned host-resolution snapshot key.</summary>
    public static bool TryVersionedSnapshot(string subdomain, string generation, out string cacheKey)
    {
        if (string.IsNullOrWhiteSpace(subdomain) || !TenantScopedCacheKeys.IsValidGenerationToken(generation))
        {
            cacheKey = string.Empty;
            return false;
        }

        cacheKey = $"tenant:{subdomain.Trim().ToLowerInvariant()}:g:{generation}";
        return true;
    }

    /// <summary>Builds a generation-versioned JWT access-gate snapshot key.</summary>
    public static bool TryVersionedAccess(Guid tenantId, string generation, out string cacheKey)
    {
        if (tenantId == Guid.Empty || !TenantScopedCacheKeys.IsValidGenerationToken(generation))
        {
            cacheKey = string.Empty;
            return false;
        }

        cacheKey = $"tenant-access:{tenantId:D}:g:{generation}";
        return true;
    }

    /// <summary>
    /// Advances BOTH the subdomain snapshot generation and the tenant-id access
    /// generation (with a single retry per key), and also clears legacy unversioned
    /// keys via <see cref="InvalidateAsync"/>. Returns <c>true</c> only when both
    /// generation advances succeeded; returns <c>false</c> if either generation
    /// store operation failed so callers can activate fail-safe DB bypasses.
    /// </summary>
    public static async Task<bool> AdvanceTenantGenerationsAsync(
        this ICacheService cache,
        Guid tenantId,
        string subdomain,
        ILogger? logger = null)
    {
        var snapshotAdvanced = string.IsNullOrWhiteSpace(subdomain)
            || await TryAdvanceGenerationWithRetryAsync(cache, SnapshotGeneration(subdomain), logger);

        var accessAdvanced = tenantId == Guid.Empty
            || await TryAdvanceGenerationWithRetryAsync(cache, AccessGeneration(tenantId), logger);

        // Best-effort removal of legacy/unversioned keys as well. Even if RemoveAsync
        // swallows a transient Redis delete failure, the versioned entries under prior
        // generations are unreachable once generation advance succeeds.
        if (!string.IsNullOrWhiteSpace(subdomain) && tenantId != Guid.Empty)
        {
            await cache.InvalidateAsync(tenantId, subdomain, logger);
        }

        return snapshotAdvanced && accessAdvanced;
    }

    private static async Task<bool> TryAdvanceGenerationWithRetryAsync(
        ICacheService cache,
        string generationKey,
        ILogger? logger)
    {
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            try
            {
                var nextToken = await cache.AdvanceGenerationAsync(generationKey);
                if (TenantScopedCacheKeys.IsValidGenerationToken(nextToken))
                    return true;

                logger?.LogError(
                    "Tenant cache generation advance returned an invalid token for '{GenerationKey}' (attempt {Attempt}).",
                    generationKey,
                    attempt);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (attempt == 2)
                {
                    if (logger is not null)
                    {
                        logger.LogError(
                            ex,
                            "Post-commit tenant cache generation advance failed after {Attempts} attempts for '{GenerationKey}'; activating fail-safe DB fallback.",
                            attempt,
                            generationKey);
                    }
                    else
                    {
                        Trace.TraceError($"[MediQueue.Cache] Tenant cache generation advance failed for '{generationKey}': {ex.GetType().Name}: {ex.Message}");
                    }
                }
            }
        }

        return false;
    }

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

