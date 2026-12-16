using System;
using MediQueue.Application.Interfaces;
using MediQueue.Domain.Entities;

namespace MediQueue.API.Services;

public class TenantContext : ITenantContext, ITenantContextSetter
{
    public Guid TenantId { get; private set; } = Guid.Empty;
    public string Subdomain { get; private set; } = string.Empty;
    public TenantResolutionSource Source { get; private set; } = TenantResolutionSource.Unresolved;
    public Tenant? VerifiedTenant { get; private set; }

    public void SetVerifiedTenant(Tenant tenant, TenantResolutionSource source)
    {
        ArgumentNullException.ThrowIfNull(tenant);

        if (tenant.Id == Guid.Empty)
        {
            Clear();
            return;
        }

        TenantId = tenant.Id;
        Subdomain = (tenant.Subdomain ?? string.Empty).Trim().ToLowerInvariant();
        Source = source;
        VerifiedTenant = tenant;
    }

    public void SetTenant(Guid tenantId, string subdomain, TenantResolutionSource source)
    {
        if (tenantId == Guid.Empty)
        {
            Clear();
            return;
        }

        TenantId = tenantId;
        Subdomain = (subdomain ?? string.Empty).Trim().ToLowerInvariant();
        Source = source;
        if (VerifiedTenant is not null && VerifiedTenant.Id != tenantId)
        {
            VerifiedTenant = null;
        }
    }

    public void Clear()
    {
        TenantId = Guid.Empty;
        Subdomain = string.Empty;
        Source = TenantResolutionSource.Unresolved;
        VerifiedTenant = null;
    }
}
