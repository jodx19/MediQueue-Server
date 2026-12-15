using System;
using MediQueue.Application.Interfaces;

namespace MediQueue.API.Services;

public class TenantContext : ITenantContext, ITenantContextSetter
{
    public Guid TenantId { get; private set; } = Guid.Empty;
    public string Subdomain { get; private set; } = string.Empty;
    public TenantResolutionSource Source { get; private set; } = TenantResolutionSource.Unresolved;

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
    }

    public void Clear()
    {
        TenantId = Guid.Empty;
        Subdomain = string.Empty;
        Source = TenantResolutionSource.Unresolved;
    }
}
