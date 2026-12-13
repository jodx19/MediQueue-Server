using System;

namespace MediQueue.Application.Interfaces;

/// <summary>
/// Cached snapshot of the tenant fields needed by
/// <c>TenantResolutionMiddleware</c> to authorize a request WITHOUT a DB hit.
///
/// IMPORTANT: On every cache hit, callers MUST re-validate <see cref="CanAccess"/>
/// before trusting this entry — the cached value can be up to
/// <c>TenantResolutionMiddleware.CacheTtl</c> minutes old and the tenant may
/// have been suspended or its subscription expired in that window.
/// </summary>
public sealed class TenantCacheEntry
{
    public Guid TenantId { get; set; }
    public string TenantSlug { get; set; } = string.Empty;

    /// <summary>Mirrors <see cref="Domain.Entities.Tenant.IsActive"/>.</summary>
    public bool IsActive { get; set; }

    /// <summary>Mirrors <see cref="Domain.Entities.Tenant.SubscriptionEndsAt"/>.</summary>
    public DateTime? SubscriptionEndsAt { get; set; }

    /// <summary>Mirrors <see cref="Domain.Entities.Tenant.TrialEndsAt"/>.</summary>
    public DateTime TrialEndsAt { get; set; }

    /// <summary>Mirrors <see cref="Domain.Entities.Tenant.IsTrialActive"/>.</summary>
    public bool IsTrialActive()
        => TrialEndsAt > DateTime.UtcNow;

    /// <summary>Mirrors <see cref="Domain.Entities.Tenant.IsSubscriptionActive"/>.</summary>
    public bool IsSubscriptionActive()
        => SubscriptionEndsAt.HasValue &&
           SubscriptionEndsAt.Value > DateTime.UtcNow;

    /// <summary>Mirrors <see cref="Domain.Entities.Tenant.IsInGracePeriod"/>.</summary>
    public bool IsInGracePeriod()
    {
        if (IsTrialActive() || IsSubscriptionActive())
            return false;

        var now = DateTime.UtcNow;
        var trialInGrace = now <= TrialEndsAt + Domain.Entities.Tenant.GracePeriod;
        var subscriptionInGrace = SubscriptionEndsAt.HasValue &&
                                  now <= SubscriptionEndsAt.Value + Domain.Entities.Tenant.GracePeriod;
        return trialInGrace || subscriptionInGrace;
    }

    /// <summary>Mirrors <see cref="Domain.Entities.Tenant.GracePeriodEndsAt"/>.</summary>
    public DateTime? GracePeriodEndsAt()
    {
        if (!IsInGracePeriod())
            return null;

        var trialEnd = TrialEndsAt + Domain.Entities.Tenant.GracePeriod;
        var subEnd = SubscriptionEndsAt.HasValue
            ? SubscriptionEndsAt.Value + Domain.Entities.Tenant.GracePeriod
            : DateTime.MinValue;
        return trialEnd > subEnd ? trialEnd : subEnd;
    }

    /// <summary>
    /// Same semantics as <see cref="Domain.Entities.Tenant.CanAccess"/>:
    /// active AND (trial still running OR subscription still running OR within the 3-day grace window).
    /// Computed at request time from cached values so a recently-suspended or lapsed
    /// tenant is rejected even before the cache entry has been refreshed.
    /// </summary>
    public bool CanAccess()
        => IsActive && (IsTrialActive() || IsSubscriptionActive() || IsInGracePeriod());
}
