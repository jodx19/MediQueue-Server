using System;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using MediQueue.Application.Interfaces;

namespace MediQueue.API.Services;

public class CurrentUserService : ICurrentUserService
{
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly ITenantContext _tenantContext;

    public CurrentUserService(IHttpContextAccessor httpContextAccessor, ITenantContext tenantContext)
    {
        _httpContextAccessor = httpContextAccessor;
        _tenantContext = tenantContext;
    }

    public Guid? UserId
    {
        get
        {
            var claim = _httpContextAccessor.HttpContext?.User?.FindFirstValue(ClaimTypes.NameIdentifier);
            return Guid.TryParse(claim, out var id) ? id : null;
        }
    }

    public Guid TenantId
    {
        get
        {
            // Authenticated requests carry the tenant in the JWT — the token is
            // the source of truth and wins over the host-resolved fallback.
            var user = _httpContextAccessor.HttpContext?.User;
            var claim = user?.FindFirstValue("TenantId") ?? user?.FindFirstValue("tenantId");
            if (Guid.TryParse(claim, out var id))
                return id;

            // Anonymous flows (or tokens without a TenantId claim) fall back to
            // the tenant resolved by TenantResolutionMiddleware.
            return _tenantContext?.TenantId ?? Guid.Empty;
        }
    }

    public string? Email => _httpContextAccessor.HttpContext?.User?.FindFirstValue(ClaimTypes.Email)
        ?? _httpContextAccessor.HttpContext?.User?.FindFirstValue("Email");

    public string? Role => _httpContextAccessor.HttpContext?.User?.FindFirstValue(ClaimTypes.Role);

    public Guid? PatientId
    {
        get
        {
            var claim = _httpContextAccessor.HttpContext?.User?.FindFirstValue("PatientId");
            return Guid.TryParse(claim, out var id) ? id : null;
        }
    }

    public Guid? DoctorId
    {
        get
        {
            var claim = _httpContextAccessor.HttpContext?.User?.FindFirstValue("DoctorId");
            return Guid.TryParse(claim, out var id) ? id : null;
        }
    }

    public bool IsAuthenticated => _httpContextAccessor.HttpContext?.User?.Identity?.IsAuthenticated ?? false;

    public bool IsInRole(string role) => _httpContextAccessor.HttpContext?.User?.IsInRole(role) ?? false;
}
