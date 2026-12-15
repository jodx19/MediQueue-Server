using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MediQueue.Application.Common.Caching;
using MediQueue.Application.Interfaces;
using MediQueue.Domain.Entities;
using MediQueue.Domain.Interfaces;

namespace MediQueue.API.Middleware;

/// <summary>
/// Generation-validated read-through cache for <see cref="TenantCacheEntry"/> snapshots.
///
/// Security invariants:
/// 1. Every cached snapshot key embeds an active generation token from
///    <see cref="ICacheService.GetGenerationAsync"/>.
/// 2. If the generation store is unavailable, throws, or returns an invalid token,
///    the cache is bypassed completely and the authoritative database is queried.
/// 3. If a prior Suspend/Activate generation advance failed on this instance,
///    <see cref="ITenantCacheInvalidationBarrier"/> forces direct database reads.
/// 4. Cache population uses <see cref="TenantScopedCacheKeys.SetIfGenerationMatchesAsync"/>
///    so an in-flight reader holding an older generation cannot poison a newer generation.
/// 5. Missing tenants (null) are never cached.
/// </summary>
internal static class TenantSnapshotCache
{
    public static async Task<TenantCacheEntry?> GetBySubdomainAsync(
        string subdomain,
        ITenantRepository repository,
        ICacheService cache,
        ITenantCacheInvalidationBarrier? barrier,
        ILogger logger,
        CancellationToken ct = default)
    {
        var normalized = subdomain.Trim().ToLowerInvariant();

        if (barrier?.IsBypassed(normalized) == true)
        {
            var live = await repository.GetBySubdomainAsync(normalized, ct);
            return live is null ? null : ToEntry(live);
        }

        var generationKey = TenantCacheKeys.SnapshotGeneration(normalized);
        var generation = await TryReadGenerationAsync(cache, generationKey, logger);

        if (generation is null ||
            !TenantCacheKeys.TryVersionedSnapshot(normalized, generation, out var versionedKey))
        {
            var live = await repository.GetBySubdomainAsync(normalized, ct);
            return live is null ? null : ToEntry(live);
        }

        var cached = await TryReadSnapshotAsync(cache, versionedKey, logger);
        if (cached is not null
            && cached.TenantId != Guid.Empty
            && string.Equals(cached.TenantSlug, normalized, StringComparison.OrdinalIgnoreCase)
            && barrier?.IsBypassed(cached.TenantId) != true)
        {
            return cached;
        }

        var tenant = await repository.GetBySubdomainAsync(normalized, ct);
        if (tenant is null)
            return null;

        var entry = ToEntry(tenant);
        if (barrier?.IsBypassed(normalized) != true && barrier?.IsBypassed(tenant.Id) != true)
        {
            await cache.SetIfGenerationMatchesAsync(
                generationKey,
                generation,
                versionedKey,
                entry,
                TenantResolutionMiddleware.CacheTtl,
                logger);
        }

        return entry;
    }

    public static async Task<TenantCacheEntry?> GetByIdAsync(
        Guid tenantId,
        ITenantRepository repository,
        ICacheService cache,
        ITenantCacheInvalidationBarrier? barrier,
        ILogger logger,
        CancellationToken ct = default)
    {
        if (tenantId == Guid.Empty)
            return null;

        if (barrier?.IsBypassed(tenantId) == true)
        {
            var live = await repository.GetByIdAsync(tenantId, ct);
            return live is null ? null : ToEntry(live);
        }

        var generationKey = TenantCacheKeys.AccessGeneration(tenantId);
        var generation = await TryReadGenerationAsync(cache, generationKey, logger);

        if (generation is null ||
            !TenantCacheKeys.TryVersionedAccess(tenantId, generation, out var versionedKey))
        {
            var live = await repository.GetByIdAsync(tenantId, ct);
            return live is null ? null : ToEntry(live);
        }

        var cached = await TryReadSnapshotAsync(cache, versionedKey, logger);
        if (cached is not null
            && cached.TenantId == tenantId
            && barrier?.IsBypassed(cached.TenantSlug) != true)
        {
            return cached;
        }

        var tenant = await repository.GetByIdAsync(tenantId, ct);
        if (tenant is null)
            return null;

        var entry = ToEntry(tenant);
        if (barrier?.IsBypassed(tenantId) != true && barrier?.IsBypassed(tenant.Subdomain) != true)
        {
            await cache.SetIfGenerationMatchesAsync(
                generationKey,
                generation,
                versionedKey,
                entry,
                TenantResolutionMiddleware.CacheTtl,
                logger);
        }

        return entry;
    }

    private static async Task<string?> TryReadGenerationAsync(
        ICacheService cache,
        string generationKey,
        ILogger logger)
    {
        try
        {
            var token = await cache.GetGenerationAsync(generationKey);
            if (TenantScopedCacheKeys.IsValidGenerationToken(token))
                return token;

            logger.LogWarning(
                "Tenant cache generation store returned invalid token for '{GenerationKey}'; bypassing cache to authoritative database.",
                generationKey);
            return null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Tenant cache generation read failed for '{GenerationKey}'; bypassing cache to authoritative database.",
                generationKey);
            return null;
        }
    }

    private static async Task<TenantCacheEntry?> TryReadSnapshotAsync(
        ICacheService cache,
        string cacheKey,
        ILogger logger)
    {
        try
        {
            return await cache.GetAsync<TenantCacheEntry?>(cacheKey);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Tenant cache snapshot read failed for '{CacheKey}'; falling back to authoritative database.",
                cacheKey);
            return null;
        }
    }

    private static TenantCacheEntry ToEntry(Tenant tenant)
        => new()
        {
            TenantId = tenant.Id,
            TenantSlug = tenant.Subdomain.Trim().ToLowerInvariant(),
            IsActive = tenant.IsActive,
            SubscriptionEndsAt = tenant.SubscriptionEndsAt,
            TrialEndsAt = tenant.TrialEndsAt
        };
}

