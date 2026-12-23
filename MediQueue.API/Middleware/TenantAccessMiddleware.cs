using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using MediQueue.Application.Interfaces;
using MediQueue.Domain.Entities;
using MediQueue.Domain.Interfaces;

namespace MediQueue.API.Middleware;

/// <summary>
/// Post-authentication tenant identity &amp; lifecycle access gate.
/// Must run AFTER <c>UseAuthentication()</c> and BEFORE <c>UseAuthorization()</c>.
///
/// Responsibilities:
/// 1. Validates JWT <c>TenantId</c> claim syntax and rejects malformed or unknown tenants with 403.
/// 2. Rejects explicit host-vs-JWT tenant mismatches with <c>Clear()</c> + 403 before synchronizing context.
/// 3. Enforces consistent 402 responses for suspended, inactive, and expired-past-grace tenants
///    using request-scoped verified tenants or authoritative database reads.
/// 4. Rejects ALL <c>SuperAdmin</c> tokens (including legacy tokens carrying <c>TenantId</c>) on all
///    clinic routes with 403, while allowing platform-management routes and logout with
///    <see cref="ITenantContext"/> cleared.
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
        TimeProvider timeProvider)
    {
        if (TenantRoutePolicy.IsSystemExcluded(context.Request.Path)
            || TenantRoutePolicy.IsPublicTenantOnboarding(context.Request)
            || TenantRoutePolicy.IsPublicAssistantEndpoint(context.Request)
            || TenantRoutePolicy.IsPreAuthCredentialEndpoint(context.Request))
        {
            await _next(context);
            return;
        }

        bool shouldContinue;
        try
        {
            shouldContinue = await ValidateTenantAccessAsync(
                context,
                tenantContext,
                tenantContextSetter,
                tenantRepository,
                timeProvider);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Tenant access validation failed unexpectedly.");
            tenantContextSetter.Clear();
            await TenantErrorResponses.WriteResolutionErrorAsync(context);
            return;
        }

        // Execute downstream pipeline strictly OUTSIDE the tenant-access try/catch
        // so downstream exceptions unwind to GlobalExceptionMiddleware.
        if (shouldContinue)
        {
            await _next(context);
        }
    }

    private static async Task<bool> ValidateTenantAccessAsync(
        HttpContext context,
        ITenantContext tenantContext,
        ITenantContextSetter tenantContextSetter,
        ITenantRepository tenantRepository,
        TimeProvider timeProvider)
    {
        var isAuthenticated = context.User?.Identity?.IsAuthenticated == true;
        if (!isAuthenticated)
        {
            // Guard against unauthenticated requests supplying a bogus Authorization header
            // on bare loopback while the implicit "dev" tenant is restricted.
            if (tenantContextSetter.Source == TenantResolutionSource.ImplicitDevDefault
                && tenantContext.TenantId != Guid.Empty)
            {
                var devTenant = await ResolveTenantByIdAsync(
                    tenantContext.TenantId,
                    tenantContextSetter,
                    tenantRepository,
                    context.RequestAborted);

                var utcNow = timeProvider.GetUtcNow().UtcDateTime;
                if (devTenant is null || devTenant.IsDeleted || !devTenant.CanAccess(utcNow))
                {
                    tenantContextSetter.Clear();
                    await TenantErrorResponses.WriteTenantAccessRestrictedAsync(context);
                    return false;
                }
            }

            return true;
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
            return false;
        }

        // 1. Explicit SuperAdmin platform-management routes:
        //    Never inherit a clinic TenantContext; prevent lockout if DevTenantId is suspended.
        if (TenantRoutePolicy.IsSuperAdminPlatformEndpoint(context.Request))
        {
            tenantContextSetter.Clear();
            return true;
        }

        // 2. Session logout (POST /api/auth/logout):
        //    Reachable for suspended/expired tenants on their own host or shared hosting,
        //    while still rejecting cross-subdomain mismatches and unknown/deleted tenants with 403.
        if (TenantRoutePolicy.IsLogoutEndpoint(context.Request))
        {
            if (isSuperAdmin)
            {
                if (tenantContextSetter.Source == TenantResolutionSource.ExplicitHost)
                {
                    tenantContextSetter.Clear();
                    await TenantErrorResponses.WriteTenantForbiddenAsync(context);
                    return false;
                }

                tenantContextSetter.Clear();
                return true;
            }

            if (tenantContextSetter.Source == TenantResolutionSource.ExplicitHost
                && tenantContext.TenantId != Guid.Empty
                && (!hasJwtTenantClaim || tenantContext.TenantId != jwtTenantId))
            {
                tenantContextSetter.Clear();
                await TenantErrorResponses.WriteTenantForbiddenAsync(context);
                return false;
            }

            if (hasJwtTenantClaim)
            {
                var logoutTenant = await ResolveTenantByIdAsync(
                    jwtTenantId,
                    tenantContextSetter,
                    tenantRepository,
                    context.RequestAborted);

                if (logoutTenant is null || logoutTenant.IsDeleted)
                {
                    tenantContextSetter.Clear();
                    await TenantErrorResponses.WriteTenantForbiddenAsync(context);
                    return false;
                }

                tenantContextSetter.SetTenant(
                    logoutTenant.Id,
                    logoutTenant.Subdomain,
                    TenantResolutionSource.AuthenticatedJwt);
            }

            return true;
        }

        // 3. All clinic-scoped endpoints (including GET /api/auth/me):
        //    Reject ALL SuperAdmin tokens (including legacy tokens carrying TenantId).
        if (isSuperAdmin)
        {
            tenantContextSetter.Clear();
            await TenantErrorResponses.WriteTenantForbiddenAsync(context);
            return false;
        }

        // Explicit host subdomain MUST match the JWT TenantId BEFORE reusing any verified tenant.
        if (tenantContextSetter.Source == TenantResolutionSource.ExplicitHost
            && tenantContext.TenantId != Guid.Empty
            && hasJwtTenantClaim
            && tenantContext.TenantId != jwtTenantId)
        {
            tenantContextSetter.Clear();
            await TenantErrorResponses.WriteTenantForbiddenAsync(context);
            return false;
        }

        Guid effectiveTenantId;
        if (hasJwtTenantClaim)
        {
            effectiveTenantId = jwtTenantId;
        }
        else if (tenantContextSetter.Source == TenantResolutionSource.ImplicitDevDefault
                 && tenantContext.TenantId != Guid.Empty)
        {
            // Claimless tokens in Testing/Development loopback inherit the validated dev host context.
            effectiveTenantId = tenantContext.TenantId;
        }
        else
        {
            tenantContextSetter.Clear();
            await TenantErrorResponses.WriteTenantForbiddenAsync(context);
            return false;
        }

        var tenant = await ResolveTenantByIdAsync(
            effectiveTenantId,
            tenantContextSetter,
            tenantRepository,
            context.RequestAborted);

        if (tenant is null || tenant.IsDeleted)
        {
            // Unknown or deleted tenant in JWT -> fail closed with 403.
            tenantContextSetter.Clear();
            await TenantErrorResponses.WriteTenantForbiddenAsync(context);
            return false;
        }

        var now = timeProvider.GetUtcNow().UtcDateTime;
        if (!tenant.CanAccess(now))
        {
            tenantContextSetter.Clear();
            await TenantErrorResponses.WriteTenantAccessRestrictedAsync(context);
            return false;
        }

        // Synchronize ITenantContext strictly AFTER validation succeeds.
        tenantContextSetter.SetTenant(
            tenant.Id,
            tenant.Subdomain,
            TenantResolutionSource.AuthenticatedJwt);

        return true;
    }

    private static async Task<Tenant?> ResolveTenantByIdAsync(
        Guid tenantId,
        ITenantContextSetter tenantContextSetter,
        ITenantRepository tenantRepository,
        CancellationToken ct)
    {
        if (tenantContextSetter.VerifiedTenant is not null
            && tenantContextSetter.VerifiedTenant.Id == tenantId)
        {
            return tenantContextSetter.VerifiedTenant;
        }

        return await tenantRepository.GetByIdAsync(tenantId, ct);
    }
}

