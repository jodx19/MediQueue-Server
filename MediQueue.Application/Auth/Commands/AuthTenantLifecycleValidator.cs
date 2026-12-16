using System;
using System.Threading;
using System.Threading.Tasks;
using MediQueue.Application.Interfaces;
using MediQueue.Domain.Entities;
using MediQueue.Domain.Enums;
using MediQueue.Domain.Interfaces;

namespace MediQueue.Application.Auth.Commands;

/// <summary>
/// Shared authoritative tenant-lifecycle and host-boundary validator for pre-authentication
/// credential recovery handlers (<see cref="ForgotPasswordCommandHandler"/> and
/// <see cref="ResetPasswordCommandHandler"/>).
/// </summary>
internal static class AuthTenantLifecycleValidator
{
    public static async Task<bool> IsTenantAllowedForUserAsync(
        AppUser user,
        ITenantRepository tenantRepository,
        ITenantContext tenantContext,
        ITenantContextSetter tenantContextSetter,
        DateTime utcNow,
        CancellationToken cancellationToken)
    {
        if (user.Role == UserRole.SuperAdmin)
        {
            return tenantContextSetter.Source != TenantResolutionSource.ExplicitHost;
        }

        if (user.TenantId == Guid.Empty)
            return false;

        if (tenantContextSetter.Source == TenantResolutionSource.ExplicitHost
            && tenantContext.TenantId != user.TenantId)
        {
            return false;
        }

        var tenant = await tenantRepository.GetByIdAsync(user.TenantId, cancellationToken);
        return tenant is not null && !tenant.IsDeleted && tenant.CanAccess(utcNow);
    }
}

