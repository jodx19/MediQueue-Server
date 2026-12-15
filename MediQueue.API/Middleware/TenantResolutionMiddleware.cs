using System;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MediQueue.Application.Interfaces;
using MediQueue.Domain.Interfaces;

namespace MediQueue.API.Middleware;

/// <summary>
/// Pre-authentication host-based tenant resolution middleware.
/// Must run BEFORE <c>UseAuthentication()</c> in the HTTP pipeline.
///
/// Trust boundaries:
/// - Trusted custom subdomains (e.g., <c>clinic1.mediqueue.com</c>) resolve the clinic
///   strictly from the Host header; <c>X-Subdomain</c> is unconditionally ignored.
/// - Shared-hosting domains (<c>*.runasp.net</c>, <c>*.databaseasp.net</c>) are NEVER
///   treated as dev mode, never parse the app hostname as a clinic slug, never trust
///   <c>X-Subdomain</c>, and leave <see cref="ITenantContext"/> unresolved so
///   post-authentication <see cref="TenantAccessMiddleware"/> resolves strictly from
///   the validated JWT while anonymous clinic-scoped routes fail closed.
/// - Loopback dev fallback (<c>localhost</c>, <c>127.0.0.1</c>, <c>::1</c>) is gated
///   strictly to <c>Development</c> and <c>Testing</c> environments and resolves only
///   the explicit <c>"dev"</c> subdomain (never falling back to an arbitrary active tenant).
/// </summary>
public class TenantResolutionMiddleware
{
    public static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(5);

    private static readonly Regex SubdomainSlugRegex = new(
        @"^[a-z0-9](?:[a-z0-9-]{0,48}[a-z0-9])?$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly string[] ReservedHostLabels =
    [
        "www",
        "api",
        "app",
        "admin",
        "mail",
        "ftp"
    ];

    private readonly RequestDelegate _next;
    private readonly ILogger<TenantResolutionMiddleware> _logger;
    private readonly IHostEnvironment _environment;

    public TenantResolutionMiddleware(
        RequestDelegate next,
        ILogger<TenantResolutionMiddleware> logger,
        IHostEnvironment environment)
    {
        _next = next;
        _logger = logger;
        _environment = environment;
    }

    public async Task InvokeAsync(
        HttpContext context,
        ITenantContextSetter tenantContextSetter,
        ITenantRepository tenantRepository,
        ICacheService cacheService,
        ITenantCacheInvalidationBarrier? invalidationBarrier = null)
    {
        // Always begin the request scope in a clean Unresolved state.
        tenantContextSetter.Clear();

        if (TenantRoutePolicy.IsSystemExcluded(context.Request.Path)
            || TenantRoutePolicy.IsPublicTenantOnboarding(context.Request)
            || TenantRoutePolicy.IsSuperAdminPlatformEndpoint(context.Request))
        {
            await _next(context);
            return;
        }

        var host = (context.Request.Host.Host ?? string.Empty)
            .Trim()
            .TrimEnd('.')
            .ToLowerInvariant();

        if (string.IsNullOrEmpty(host))
        {
            await TenantErrorResponses.WriteInvalidHostAsync(context);
            return;
        }

        bool shouldContinue;
        try
        {
            shouldContinue = await TryResolveRequestTenantAsync(
                context,
                host,
                tenantContextSetter,
                tenantRepository,
                cacheService,
                invalidationBarrier);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Tenant resolution failed unexpectedly.");
            tenantContextSetter.Clear();
            await TenantErrorResponses.WriteResolutionErrorAsync(context);
            return;
        }

        // Execute downstream pipeline strictly OUTSIDE the tenant-resolution try/catch
        // so downstream ValidationException / DomainException unwind to GlobalExceptionMiddleware.
        if (shouldContinue)
        {
            await _next(context);
        }
    }

    private async Task<bool> TryResolveRequestTenantAsync(
        HttpContext context,
        string host,
        ITenantContextSetter tenantContextSetter,
        ITenantRepository tenantRepository,
        ICacheService cacheService,
        ITenantCacheInvalidationBarrier? invalidationBarrier)
    {
        // 1. Shared-hosting domains (.runasp.net, .databaseasp.net):
        //    Single-app hostname carries no clinic subdomain. Never trust X-Subdomain
        //    and never fall back to an arbitrary tenant.
        if (IsSharedHostingDomain(host))
        {
            if (TenantRoutePolicy.IsAnonymousClinicScopedEndpoint(context.Request))
            {
                await TenantErrorResponses.WriteInvalidHostAsync(context);
                return false;
            }

            return true;
        }

        // 2. Loopback hosts (localhost, 127.0.0.1, ::1):
        //    Permitted ONLY in Development or Testing environments.
        if (IsLoopbackHost(host))
        {
            var isLocalDevOrTest = _environment.IsDevelopment()
                                   || _environment.IsEnvironment("Testing");
            if (!isLocalDevOrTest)
            {
                // Production/Staging: spoofed Host: localhost is rejected fail-closed.
                await TenantErrorResponses.WriteInvalidHostAsync(context);
                return false;
            }

            // Dev/Testing loopback-only X-Subdomain support (never honored on real hosts).
            var headerSubdomain = context.Request.Headers["X-Subdomain"]
                .FirstOrDefault()?
                .Trim()
                .ToLowerInvariant();

            if (!string.IsNullOrEmpty(headerSubdomain))
            {
                if (!IsValidSubdomainSlug(headerSubdomain))
                {
                    await TenantErrorResponses.WriteInvalidHostAsync(context);
                    return false;
                }

                return await ResolveExplicitSubdomainAsync(
                    context,
                    headerSubdomain,
                    tenantContextSetter,
                    tenantRepository,
                    cacheService,
                    invalidationBarrier);
            }

            // Bare loopback without X-Subdomain: allow pre-auth credential/logout routes
            // to discover tenant membership authoritatively from DB without constraining to "dev".
            if (TenantRoutePolicy.IsPreAuthCredentialEndpoint(context.Request)
                || TenantRoutePolicy.IsLogoutEndpoint(context.Request))
            {
                return true;
            }

            return await ResolveImplicitDevLoopbackAsync(
                context,
                tenantContextSetter,
                tenantRepository,
                cacheService,
                invalidationBarrier);
        }

        // 3. Reject non-loopback raw IPv4/IPv6 literals (never split octets as subdomains).
        if (IPAddress.TryParse(host, out _))
        {
            await TenantErrorResponses.WriteInvalidHostAsync(context);
            return false;
        }

        // 4. Custom multi-tenant domain parsing (X-Subdomain is unconditionally ignored).
        var parts = host.Split('.');

        // Bare 2-label root domain (e.g., mediqueue.com): only pre-auth credential/logout allowed.
        if (parts.Length == 2)
        {
            if (TenantRoutePolicy.IsPreAuthCredentialEndpoint(context.Request)
                || TenantRoutePolicy.IsLogoutEndpoint(context.Request))
            {
                return true;
            }

            await TenantErrorResponses.WriteInvalidHostAsync(context);
            return false;
        }

        if (parts.Length != 3)
        {
            await TenantErrorResponses.WriteInvalidHostAsync(context);
            return false;
        }

        var candidate = parts[0];
        if (ReservedHostLabels.Contains(candidate, StringComparer.OrdinalIgnoreCase))
        {
            if ((candidate.Equals("www", StringComparison.OrdinalIgnoreCase)
                 || candidate.Equals("api", StringComparison.OrdinalIgnoreCase))
                && (TenantRoutePolicy.IsPreAuthCredentialEndpoint(context.Request)
                    || TenantRoutePolicy.IsLogoutEndpoint(context.Request)))
            {
                return true;
            }

            await TenantErrorResponses.WriteInvalidHostAsync(context);
            return false;
        }

        if (!IsValidSubdomainSlug(candidate))
        {
            await TenantErrorResponses.WriteInvalidHostAsync(context);
            return false;
        }

        return await ResolveExplicitSubdomainAsync(
            context,
            candidate,
            tenantContextSetter,
            tenantRepository,
            cacheService,
            invalidationBarrier);
    }

    private async Task<bool> ResolveExplicitSubdomainAsync(
        HttpContext context,
        string subdomain,
        ITenantContextSetter tenantContextSetter,
        ITenantRepository tenantRepository,
        ICacheService cacheService,
        ITenantCacheInvalidationBarrier? invalidationBarrier)
    {
        var snapshot = await TenantSnapshotCache.GetBySubdomainAsync(
            subdomain,
            tenantRepository,
            cacheService,
            invalidationBarrier,
            _logger,
            context.RequestAborted);

        if (snapshot is null)
        {
            await TenantErrorResponses.WriteClinicNotFoundAsync(context);
            return false;
        }

        if (!snapshot.CanAccess())
        {
            // Allow POST /api/auth/logout to proceed to authentication + TenantAccessMiddleware
            // so a suspended clinic user on their own subdomain can still revoke their refresh token,
            // while cross-subdomain mismatches are still rejected with 403.
            if (TenantRoutePolicy.IsLogoutEndpoint(context.Request))
            {
                tenantContextSetter.SetTenant(
                    snapshot.TenantId,
                    snapshot.TenantSlug,
                    TenantResolutionSource.ExplicitHost);
                return true;
            }

            await TenantErrorResponses.WriteTenantAccessRestrictedAsync(context);
            return false;
        }

        tenantContextSetter.SetTenant(
            snapshot.TenantId,
            snapshot.TenantSlug,
            TenantResolutionSource.ExplicitHost);
        return true;
    }

    private async Task<bool> ResolveImplicitDevLoopbackAsync(
        HttpContext context,
        ITenantContextSetter tenantContextSetter,
        ITenantRepository tenantRepository,
        ICacheService cacheService,
        ITenantCacheInvalidationBarrier? invalidationBarrier)
    {
        // Strictly resolve only the explicit "dev" tenant — NEVER fall back to
        // GetAllAsync().FirstOrDefault(...) or any other clinic in the database.
        var devSnapshot = await TenantSnapshotCache.GetBySubdomainAsync(
            "dev",
            tenantRepository,
            cacheService,
            invalidationBarrier,
            _logger,
            context.RequestAborted);

        if (devSnapshot is null)
        {
            // No "dev" tenant exists: stay Unresolved (Guid.Empty), never pick another tenant.
            return true;
        }

        if (!devSnapshot.CanAccess())
        {
            // Anonymous requests on bare loopback when "dev" is suspended fail closed with 402.
            if (TenantRoutePolicy.IsAnonymousClinicScopedEndpoint(context.Request)
                || string.IsNullOrWhiteSpace(context.Request.Headers.Authorization))
            {
                await TenantErrorResponses.WriteTenantAccessRestrictedAsync(context);
                return false;
            }

            // An Authorization header is present: record ImplicitDevDefault so claimless dev/test
            // tokens are still rejected with 402 in TenantAccessMiddleware, while valid tokens
            // carrying another active clinic's TenantId are evaluated against their own tenant.
            tenantContextSetter.SetTenant(
                devSnapshot.TenantId,
                devSnapshot.TenantSlug,
                TenantResolutionSource.ImplicitDevDefault);
            return true;
        }

        tenantContextSetter.SetTenant(
            devSnapshot.TenantId,
            devSnapshot.TenantSlug,
            TenantResolutionSource.ImplicitDevDefault);
        return true;
    }

    private static bool IsSharedHostingDomain(string host)
        => host.Equals("runasp.net", StringComparison.Ordinal)
           || host.EndsWith(".runasp.net", StringComparison.Ordinal)
           || host.Equals("databaseasp.net", StringComparison.Ordinal)
           || host.EndsWith(".databaseasp.net", StringComparison.Ordinal);

    private static bool IsLoopbackHost(string host)
        => host is "localhost" or "127.0.0.1" or "::1";

    private static bool IsValidSubdomainSlug(string value)
        => !string.IsNullOrWhiteSpace(value)
           && value.Length <= 50
           && SubdomainSlugRegex.IsMatch(value);
}
