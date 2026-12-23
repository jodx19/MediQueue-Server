using System;
using Microsoft.AspNetCore.Http;

namespace MediQueue.API.Middleware;

/// <summary>
/// Central, exact HTTP-method + segment-safe route classifier shared between
/// <see cref="TenantResolutionMiddleware"/> and <see cref="TenantAccessMiddleware"/>.
///
/// No wildcard controller prefixes (such as "/api/tenants") are exempted: every
/// exception is explicitly tied to its verified controller route, HTTP verb,
/// and authorization boundary.
/// </summary>
internal static class TenantRoutePolicy
{
    private static string NormalizePath(PathString path)
    {
        var value = path.Value ?? string.Empty;
        return value.Length > 1 ? value.TrimEnd('/') : value;
    }

    private static bool IsSegmentPrefix(string normalizedPath, string prefix)
        => normalizedPath.Equals(prefix, StringComparison.OrdinalIgnoreCase)
           || normalizedPath.StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Infrastructure/system routes that do not participate in HTTP tenant middleware.
    /// NOTE: SignalR hub lifecycle enforcement (/hubs) is explicitly deferred.
    /// </summary>
    public static bool IsSystemExcluded(PathString path)
    {
        var normalized = NormalizePath(path);
        return IsSegmentPrefix(normalized, "/health")
               || IsSegmentPrefix(normalized, "/swagger")
               || IsSegmentPrefix(normalized, "/hubs")
               || IsSegmentPrefix(normalized, "/hangfire");
    }

    /// <summary>
    /// Public onboarding endpoints on TenantsController that must work before a
    /// clinic subdomain exists:
    /// - POST /api/tenants/provision
    /// - GET  /api/tenants/{subdomain}/available
    /// </summary>
    public static bool IsPublicTenantOnboarding(HttpRequest request)
    {
        var normalized = NormalizePath(request.Path);

        if (HttpMethods.IsPost(request.Method) &&
            normalized.Equals("/api/tenants/provision", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (HttpMethods.IsGet(request.Method))
        {
            var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length == 4
                && segments[0].Equals("api", StringComparison.OrdinalIgnoreCase)
                && segments[1].Equals("tenants", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(segments[2])
                && segments[3].Equals("available", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Stateless public Landing Page AI assistant endpoint:
    /// - POST /api/public/assistant/chat
    /// Explicitly matched by HTTP verb and exact path so no broad /api/public exemption exists.
    /// </summary>
    public static bool IsPublicAssistantEndpoint(HttpRequest request)
        => HttpMethods.IsPost(request.Method)
           && NormalizePath(request.Path).Equals("/api/public/assistant/chat", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Explicit SuperAdmin-only platform management endpoints on TenantsController:
    /// - GET /api/tenants
    /// - PUT /api/tenants/{id:guid}/suspend
    /// - PUT /api/tenants/{id:guid}/activate
    /// </summary>
    public static bool IsSuperAdminPlatformEndpoint(HttpRequest request)
    {
        var normalized = NormalizePath(request.Path);

        if (HttpMethods.IsGet(request.Method) &&
            normalized.Equals("/api/tenants", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (HttpMethods.IsPut(request.Method))
        {
            var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length == 4
                && segments[0].Equals("api", StringComparison.OrdinalIgnoreCase)
                && segments[1].Equals("tenants", StringComparison.OrdinalIgnoreCase)
                && Guid.TryParse(segments[2], out _)
                && (segments[3].Equals("suspend", StringComparison.OrdinalIgnoreCase)
                    || segments[3].Equals("activate", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Pre-authentication credential/recovery endpoints whose user lookup uses a
    /// globally unique Email or refresh token. These are NOT blindly skipped on
    /// explicit clinic subdomains, but are allowed to proceed with an Unresolved
    /// host context on shared hosting or root platform domains so AuthService can
    /// perform authoritative DB-backed tenant discovery and lifecycle checks.
    /// </summary>
    public static bool IsPreAuthCredentialEndpoint(HttpRequest request)
    {
        if (!HttpMethods.IsPost(request.Method))
            return false;

        var normalized = NormalizePath(request.Path);
        return normalized.Equals("/api/auth/login", StringComparison.OrdinalIgnoreCase)
               || normalized.Equals("/api/auth/refresh-token", StringComparison.OrdinalIgnoreCase)
               || normalized.Equals("/api/auth/forgot-password", StringComparison.OrdinalIgnoreCase)
               || normalized.Equals("/api/auth/reset-password", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Authenticated session revocation endpoint (POST /api/auth/logout).
    /// Remains reachable for suspended/expired clinics so users can revoke their
    /// refresh tokens, while still enforcing host-vs-JWT mismatch checks.
    /// </summary>
    public static bool IsLogoutEndpoint(HttpRequest request)
        => HttpMethods.IsPost(request.Method)
           && NormalizePath(request.Path).Equals("/api/auth/logout", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Patient MRN + DOB login endpoint (POST /api/auth/patient-login).
    /// On shared-hosting domains (*.runasp.net / *.databaseasp.net), the middleware
    /// leaves tenant context unresolved (never trusting X-Subdomain) so
    /// PatientLoginCommandHandler can resolve the tenant authoritatively from the
    /// explicit ClinicSubdomain field in the request body and DB.
    /// </summary>
    public static bool IsSharedHostPatientLoginEndpoint(HttpRequest request)
        => HttpMethods.IsPost(request.Method)
           && NormalizePath(request.Path).Equals("/api/auth/patient-login", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Anonymous clinic-scoped endpoints that require a resolved clinic context and
    /// MUST fail closed when no clinic host can be resolved (e.g., shared hosting).
    /// </summary>
    public static bool IsAnonymousClinicScopedEndpoint(HttpRequest request)
    {
        if (!HttpMethods.IsPost(request.Method))
            return false;

        var normalized = NormalizePath(request.Path);
        return normalized.Equals("/api/auth/patient-login", StringComparison.OrdinalIgnoreCase)
               || normalized.Equals("/api/auth/register", StringComparison.OrdinalIgnoreCase)
               || normalized.Equals("/api/auth/verify-email", StringComparison.OrdinalIgnoreCase)
               || normalized.Equals("/api/patients/self-register", StringComparison.OrdinalIgnoreCase);
    }
}

