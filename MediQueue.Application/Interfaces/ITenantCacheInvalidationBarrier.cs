using System;

namespace MediQueue.Application.Interfaces;

/// <summary>
/// In-process fail-safe barrier activated only when post-commit generation
/// invalidation fails during tenant lifecycle mutations (e.g., transient cache
/// store outage during Suspend/Activate). While a tenant is marked bypassed,
/// middleware skips cached snapshots and reads the authoritative database.
/// </summary>
public interface ITenantCacheInvalidationBarrier
{
    bool IsBypassed(Guid tenantId);
    bool IsBypassed(string subdomain);
    void MarkBypassed(Guid tenantId, string subdomain, TimeSpan duration);
    void ClearBypass(Guid tenantId, string subdomain);
}

