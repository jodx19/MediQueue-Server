using System;
using MediQueue.Domain.Common;
using MediQueue.Domain.Enums;
using MediQueue.Domain.Exceptions;

namespace MediQueue.Domain.Entities;

public class Tenant : BaseEntity
{
    public string Name { get; private set; } = string.Empty;
    public string Subdomain { get; private set; } = string.Empty;
    public string AdminEmail { get; private set; } = string.Empty;
    public bool IsActive { get; private set; } = true;
    public TenantPlan Plan { get; private set; } = TenantPlan.Basic;
    public DateTime TrialEndsAt { get; private set; }
    public DateTime? SubscriptionEndsAt { get; private set; }

    private Tenant() { }

    public static Tenant Create(
        string name,
        string subdomain,
        string adminEmail,
        TenantPlan plan = TenantPlan.Basic,
        int trialDays = 14)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(subdomain);

        var tenant = new Tenant
        {
            Name = name,
            Subdomain = subdomain.ToLowerInvariant().Trim(),
            AdminEmail = adminEmail,
            Plan = plan,
            TrialEndsAt = DateTime.UtcNow.AddDays(trialDays)
        };
        
        // Tenant owns itself
        tenant.TenantId = Guid.Empty;

        return tenant;
    }

    public void Activate() => IsActive = true;
    public void Suspend() => IsActive = false;

    /// <summary>
    /// Change the subscription plan (upgrade/downgrade). Quota checks read
    /// this value live, so the new limits apply on the next request.
    /// </summary>
    public void ChangePlan(TenantPlan plan)
    {
        if (!Enum.IsDefined(typeof(TenantPlan), plan))
            throw new DomainException("Unknown subscription plan.", "INVALID_PLAN");
        Plan = plan;
    }

    /// <summary>
    /// Extend the paid subscription by the given number of months. If a paid
    /// subscription is still running, the new period stacks on top of it;
    /// otherwise it starts now. This is the exit path from the 14-day trial.
    /// </summary>
    public void Subscribe(int months)
    {
        if (months <= 0)
            throw new DomainException("Subscription must be at least one month.", "INVALID_SUBSCRIPTION");
        var start = SubscriptionEndsAt.HasValue && SubscriptionEndsAt.Value > DateTime.UtcNow
            ? SubscriptionEndsAt.Value
            : DateTime.UtcNow;
        SubscriptionEndsAt = start.AddMonths(months);
    }

    public bool IsTrialActive()
        => TrialEndsAt > DateTime.UtcNow;

    public bool IsSubscriptionActive()
        => SubscriptionEndsAt.HasValue &&
           SubscriptionEndsAt.Value > DateTime.UtcNow;

    /// <summary>
    /// Grace window granted AFTER the trial/subscription has lapsed: the clinic
    /// keeps read/write access for 3 extra days before hard cutoff.
    /// </summary>
    public static readonly TimeSpan GracePeriod = TimeSpan.FromDays(3);

    /// <summary>
    /// True when neither trial nor subscription is currently active, but
    /// <see cref="CanAccess"/> is still allowed because at least one of them
    /// lapsed less than <see cref="GracePeriod"/> ago.
    /// </summary>
    public bool IsInGracePeriod()
    {
        if (IsTrialActive() || IsSubscriptionActive())
            return false;

        var now = DateTime.UtcNow;
        var trialInGrace = now <= TrialEndsAt + GracePeriod;
        var subscriptionInGrace = SubscriptionEndsAt.HasValue &&
                                  now <= SubscriptionEndsAt.Value + GracePeriod;
        return trialInGrace || subscriptionInGrace;
    }

    /// <summary>
    /// When the grace window ends (null while trial/subscription is still running).
    /// </summary>
    public DateTime? GracePeriodEndsAt()
    {
        if (!IsInGracePeriod())
            return null;

        var trialEnd = TrialEndsAt + GracePeriod;
        var subEnd = SubscriptionEndsAt.HasValue
            ? SubscriptionEndsAt.Value + GracePeriod
            : DateTime.MinValue;
        return trialEnd > subEnd ? trialEnd : subEnd;
    }

    public bool CanAccess()
        => IsActive && (IsTrialActive() || IsSubscriptionActive() || IsInGracePeriod());
}
