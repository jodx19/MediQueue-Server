using System;
using MediQueue.Domain.Entities;

namespace MediQueue.Application.Interfaces;

/// <summary>
/// Tracks how the scoped <see cref="ITenantContext"/> was populated during the
/// current request or background execution scope.
/// </summary>
public enum TenantResolutionSource
{
    /// <summary>No tenant has been resolved (default on new scopes, shared hosting, and background jobs).</summary>
    Unresolved = 0,

    /// <summary>Resolved strictly to the "dev" tenant on Development/Testing loopback without an explicit subdomain.</summary>
    ImplicitDevDefault = 1,

    /// <summary>Resolved from an explicit trusted host subdomain (or Dev/Testing loopback X-Subdomain header).</summary>
    ExplicitHost = 2,

    /// <summary>Synchronized from a validated JWT TenantId claim after TenantAccessMiddleware or AuthService verification.</summary>
    AuthenticatedJwt = 3
}

/// <summary>
/// Scoped mutator paired with <see cref="ITenantContext"/> so middleware and
/// authentication services can initialize, synchronize, or clear tenant state
/// without casting to a concrete presentation-layer type.
/// </summary>
public interface ITenantContextSetter
{
    TenantResolutionSource Source { get; }

    /// <summary>
    /// Request-scoped verified <see cref="Tenant"/> loaded during the current request.
    /// Never stored in static, singleton, or cross-request state.
    /// </summary>
    Tenant? VerifiedTenant { get; }

    /// <summary>
    /// Records the authoritative, request-scoped <see cref="Tenant"/> resolved for the current HTTP request.
    /// Only <c>TenantResolutionMiddleware</c> may call this method.
    /// </summary>
    void SetVerifiedTenant(Tenant tenant, TenantResolutionSource source);

    void SetTenant(Guid tenantId, string subdomain, TenantResolutionSource source);

    void Clear();
}

