using System;
using System.Collections.Concurrent;
using MediQueue.Application.Interfaces;

namespace MediQueue.Application.Common.Caching;

/// <summary>
/// Thread-safe in-process barrier that forces live database reads for a tenant
/// whose cache generation invalidation failed transiently, ensuring this server
/// instance never authorizes against a stale tenant snapshot if the cache backend
/// recovers before the entry TTL expires.
/// </summary>
public sealed class TenantCacheInvalidationBarrier : ITenantCacheInvalidationBarrier
{
    private readonly ConcurrentDictionary<Guid, DateTimeOffset> _bypassedIds = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _bypassedSubdomains = new(StringComparer.Ordinal);
    private readonly TimeProvider _timeProvider;

    public TenantCacheInvalidationBarrier()
        : this(TimeProvider.System)
    {
    }

    public TenantCacheInvalidationBarrier(TimeProvider timeProvider)
    {
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    }

    public bool IsBypassed(Guid tenantId)
    {
        if (tenantId == Guid.Empty)
            return false;

        if (!_bypassedIds.TryGetValue(tenantId, out var expiresAt))
            return false;

        if (expiresAt > _timeProvider.GetUtcNow())
            return true;

        _bypassedIds.TryRemove(new System.Collections.Generic.KeyValuePair<Guid, DateTimeOffset>(tenantId, expiresAt));
        return false;
    }

    public bool IsBypassed(string subdomain)
    {
        if (string.IsNullOrWhiteSpace(subdomain))
            return false;

        var normalized = subdomain.Trim().ToLowerInvariant();
        if (!_bypassedSubdomains.TryGetValue(normalized, out var expiresAt))
            return false;

        if (expiresAt > _timeProvider.GetUtcNow())
            return true;

        _bypassedSubdomains.TryRemove(new System.Collections.Generic.KeyValuePair<string, DateTimeOffset>(normalized, expiresAt));
        return false;
    }

    public void MarkBypassed(Guid tenantId, string subdomain, TimeSpan duration)
    {
        if (duration <= TimeSpan.Zero)
            return;

        var expiresAt = _timeProvider.GetUtcNow() + duration;

        if (tenantId != Guid.Empty)
        {
            _bypassedIds.AddOrUpdate(
                tenantId,
                expiresAt,
                (_, existing) => existing > expiresAt ? existing : expiresAt);
        }

        if (!string.IsNullOrWhiteSpace(subdomain))
        {
            var normalized = subdomain.Trim().ToLowerInvariant();
            _bypassedSubdomains.AddOrUpdate(
                normalized,
                expiresAt,
                (_, existing) => existing > expiresAt ? existing : expiresAt);
        }
    }

    public void ClearBypass(Guid tenantId, string subdomain)
    {
        if (tenantId != Guid.Empty)
            _bypassedIds.TryRemove(tenantId, out _);

        if (!string.IsNullOrWhiteSpace(subdomain))
            _bypassedSubdomains.TryRemove(subdomain.Trim().ToLowerInvariant(), out _);
    }
}

