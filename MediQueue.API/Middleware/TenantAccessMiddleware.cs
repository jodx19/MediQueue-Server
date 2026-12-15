using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using MediQueue.Application.Interfaces;
using MediQueue.Domain.Interfaces;

namespace MediQueue.API.Middleware;

/// <summary>
/// Post-authentication tenant identity &amp; lifecycle access gate.
/// Must run AFTER <c>UseAuthentication()</c> and BEFORE <c>UseAuthorization()</c>.
///
/// Responsibilities:
/// 1. Validates JWT <c>TenantId</c> claim syntax and rejects malformed or unknown tenants with 403.
/// 2. Rejects explicit host-vs-JWT tenant mismatches with 403 before synchronizing context.
/// 3. Enforces consistent 402 responses for suspended, inactive, and expired-past-grace tenants
///    using generation-validated cache snapshots with live database fallback.
/// 4. Applies an explicit, narrow SuperAdmin policy: validated <c>SuperAdmin</c> principals
///    bypass tenant lifecycle checks ONLY on platform-management endpoints and logout
///    (with <see cref="ITenantContext"/> cleared), and receive NO implicit access to clinic data.
/// 5. Synchronizes <see cref="ITenantContext"/> to the authoritative tenant ONLY after
///    validation succeeds.
/// </summary>
public class TenantAccessMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ILogger<TenantAccessMiddleware> _logger;

    public TenantAccessMiddleware(
        RequestDelegate next,
        ILogger<TenantAccessMiddleware> logger)
    {
        _next = next;
        _logger = logger;
    }

    public async Task InvokeAsync(
        HttpContext context,
        ITenantContext tenantContext,
        ITenantContextSetter tenantContextSetter,
        ITenantRepository tenantRepository,
        ICacheService cacheService,
        ITenantCacheInvalidationBarrier? invalidationBarrier = null)
    {
        if (TenantRoutePolicy.IsSystemExcluded(context.Request.Path)
            || TenantRoutePolicy.IsPublicTenantOnboarding(context.Request)
            || TenantRoutePolicy.IsPreAuthCredentialEndpoint(context.Request))
        {
            await _next(context);
            return;
        }

        var isAuthenticated = context.User?.Identity?.IsAuthenticated == true;
        if (!isAuthenticated)
        {
            // Guard against unauthenticated requests supplying a bogus Authorization header
            // on bare loopback while the implicit "dev" tenant is restricted.
            if (tenantContextSetter.Source == TenantResolutionSource.ImplicitDevDefault
                && tenantContext.TenantId != Guid.Empty)
            {
                var devSnap = await TenantSnapshotCache.GetByIdAsync(
                    tenantContext.TenantId,
                    tenantRepository,
                    cacheService,
                    invalidationBarrier,
                    _logger,
                    context.RequestAborted);

                if (devSnap is null || !devSnap.CanAccess())
                {
                    tenantContextSetter.Clear();
                    await TenantErrorResponses.WriteTenantAccessRestrictedAsync(context);
                    return;
                }
            }

            await _next(context);
            return;
        }

        // SuperAdmin identity MUST come exclusively from the validated authentication principal.
        var isSuperAdmin = context.User!.IsInRole("SuperAdmin");

        var rawTenantClaim = context.User.FindFirst("TenantId")?.Value
                             ?? context.User.FindFirst("tenantId")?.Value;
        var hasJwtTenantClaim = !string.IsNullOrWhiteSpace(rawTenantClaim);
        Guid jwtTenantId = Guid.Empty;

        if (hasJwtTenantClaim && (!Guid.TryParse(rawTenantClaim, out jwtTenantId) || jwtTenantId == Guid.Empty))
        {
            tenantContextSetter.Clear();
            await TenantErrorResponses.WriteTenantForbiddenAsync(context);
            return;
        }

        // 1. Explicit SuperAdmin platform-management routes:
        //    Never inherit a clinic TenantContext; prevent lockout if DevTenantId is suspended.
        if (TenantRoutePolicy.IsSuperAdminPlatformEndpoint(context.Request))
        {
            tenantContextSetter.Clear();
            await _next(context);
            return;
        }

        // 2. Session logout (POST /api/auth/logout):
        //    Reachable for suspended/expired tenants on their own host or shared hosting,
        //    while still rejecting cross-subdomain mismatches and unknown tenants with 403.
        if (TenantRoutePolicy.IsLogoutEndpoint(context.Request))
        {
            if (isSuperAdmin)
            {
                if (tenantContextSetter.Source == TenantResolutionSource.ExplicitHost)
                {
                    tenantContextSetter.Clear();
                    await TenantErrorResponses.WriteTenantForbiddenAsync(context);
                    return;
                }

                tenantContextSetter.Clear();
                await _next(context);
                return;
            }

            if (tenantContextSetter.Source == TenantResolutionSource.ExplicitHost
                && tenantContext.TenantId != Guid.Empty
                && (!hasJwtTenantClaim || tenantContext.TenantId != jwtTenantId))
            {
                tenantContextSetter.Clear();
                await TenantErrorResponses.WriteTenantForbiddenAsync(context);
                return;
            }

            if (hasJwtTenantClaim)
            {
                var logoutSnapshot = await TenantSnapshotCache.GetByIdAsync(
                    jwtTenantId,
                    tenantRepository,
                    cacheService,
                    invalidationBarrier,
                    _logger,
                    context.RequestAborted);

                if (logoutSnapshot is null)
                {
                    tenantContextSetter.Clear();
                    await TenantErrorResponses.WriteTenantForbiddenAsync(context);
                    return;
                }

                tenantContextSetter.SetTenant(
                    logoutSnapshot.TenantId,
                    logoutSnapshot.TenantSlug,
                    TenantResolutionSource.AuthenticatedJwt);
            }

            await _next(context);
            return;
        }

        // 3. All clinic-scoped endpoints (including GET /api/auth/me):
        //    SuperAdmin has NO wildcard exemption and NO implicit access to clinic data.
        if (isSuperAdmin && !hasJwtTenantClaim)
        {
            tenantContextSetter.Clear();
            await TenantErrorResponses.WriteTenantForbiddenAsync(context);
            return;
        }

        // Explicit host subdomain MUST match the JWT TenantId (reject cross-tenant subdomain use).
        if (tenantContextSetter.Source == TenantResolutionSource.ExplicitHost
            && tenantContext.TenantId != Guid.Empty
            && hasJwtTenantClaim
            && tenantContext.TenantId != jwtTenantId)
        {
            await TenantErrorResponses.WriteTenantForbiddenAsync(context);
            return;
        }

        Guid effectiveTenantId;
        if (hasJwtTenantClaim)
        {
            effectiveTenantId = jwtTenantId;
        }
        else if (tenantContext.TenantId != Guid.Empty)
        {
            // Claimless tokens in Testing/Development loopback inherit the validated dev host context.
            effectiveTenantId = tenantContext.TenantId;
        }
        else
        {
            tenantContextSetter.Clear();
            await TenantErrorResponses.WriteTenantForbiddenAsync(context);
            return;
        }

        var snapshot = await TenantSnapshotCache.GetByIdAsync(
            effectiveTenantId,
            tenantRepository,
            cacheService,
            invalidationBarrier,
            _logger,
            context.RequestAborted);

        if (snapshot is null)
        {
            // Unknown or deleted tenant in JWT -> fail closed with 403.
            tenantContextSetter.Clear();
            await TenantErrorResponses.WriteTenantForbiddenAsync(context);
            return;
        }

        if (!snapshot.CanAccess())
        {
            tenantContextSetter.Clear();
            await TenantErrorResponses.WriteTenantAccessRestrictedAsync(context);
            return;
        }

        // Synchronize ITenantContext strictly AFTER validation succeeds.
        tenantContextSetter.SetTenant(
            snapshot.TenantId,
            snapshot.TenantSlug,
            TenantResolutionSource.AuthenticatedJwt);

        await _next(context);
    }
}

