using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using MediQueue.Application.Interfaces;
using MediQueue.Application.Settings.Dtos;
using MediQueue.Domain.Interfaces;
using MediQueue.Infrastructure.Persistence.Context;
using MediQueue.Infrastructure.Persistence.Entities;

namespace MediQueue.Infrastructure.Repositories;

public class SettingsRepository : ISettingsRepository
{
    private readonly ClinicDbContext _context;
    private readonly ITenantContext _tenantContext;
    private readonly ICurrentUserService _currentUser;
    private readonly ITenantRepository _tenantRepository;

    public SettingsRepository(
        ClinicDbContext context,
        ITenantContext tenantContext,
        ICurrentUserService currentUser,
        ITenantRepository tenantRepository)
    {
        _context = context;
        _tenantContext = tenantContext;
        _currentUser = currentUser;
        _tenantRepository = tenantRepository;
    }

    /// <summary>
    /// JWT TenantId wins (same rule as CurrentUserService and EffectiveTenantId):
    /// the middleware-resolved tenant points at the host's tenant, which is not
    /// necessarily the authenticated caller's tenant.
    /// </summary>
    private Guid EffectiveTenantId()
    {
        var currentTenant = _currentUser.TenantId;
        return currentTenant != Guid.Empty ? currentTenant : _tenantContext.TenantId;
    }

    private async Task<ClinicSettings> GetOrCreateAsync(CancellationToken cancellationToken)
    {
        var tenantId = EffectiveTenantId();
        var settings = await _context.ClinicSettings
            .Where(s => s.TenantId == tenantId)
            .FirstOrDefaultAsync(cancellationToken);

        if (settings != null) return settings;

        // Seed defaults using the provisioned tenant's actual name when available.
        var tenant = await _tenantRepository.GetByIdAsync(tenantId, cancellationToken);
        settings = new ClinicSettings
        {
            ClinicName = tenant?.Name ?? "MediQueue Dental Clinic",
            ClinicPhone = "01000000000",
            ClinicEmail = "info@mediqueue.com",
            Currency = "EGP",
            TimeZone = "Egypt Standard Time",
            AllowOnlineBooking = true,
            TenantId = tenantId
        };
        _context.ClinicSettings.Add(settings);
        await _context.SaveChangesAsync(cancellationToken);
        return settings;
    }

    public async Task<ClinicSettingsDto> GetSettingsAsync(CancellationToken cancellationToken)
    {
        var settings = await GetOrCreateAsync(cancellationToken);
        return MapToDto(settings);
    }

    public async Task<ClinicSettingsDto> UpdateSettingsAsync(ClinicSettingsDto dto, CancellationToken cancellationToken)
    {
        var settings = await GetOrCreateAsync(cancellationToken);

        settings.ClinicName = dto.ClinicName;
        settings.ClinicPhone = dto.ClinicPhone;
        settings.ClinicEmail = dto.ClinicEmail;
        settings.ClinicAddress = dto.ClinicAddress;
        if (TimeOnly.TryParse(dto.WorkStartTime, out var startTime)) settings.WorkStartTime = startTime;
        if (TimeOnly.TryParse(dto.WorkEndTime, out var endTime)) settings.WorkEndTime = endTime;
        settings.AppointmentDurationMinutes = dto.AppointmentDurationMinutes;
        settings.Currency = dto.Currency;
        settings.TimeZone = dto.TimeZone;
        settings.AllowOnlineBooking = dto.AllowOnlineBooking;
        settings.RequireDepositForBooking = dto.RequireDepositForBooking;
        settings.DepositAmount = dto.DepositAmount;

        await _context.SaveChangesAsync(cancellationToken);

        return MapToDto(settings);
    }

    private static ClinicSettingsDto MapToDto(ClinicSettings entity)
    {
        return new ClinicSettingsDto(
            entity.Id,
            entity.ClinicName,
            entity.ClinicPhone,
            entity.ClinicEmail,
            entity.ClinicAddress,
            entity.LogoUrl,
            entity.WorkStartTime.ToString("HH:mm"),
            entity.WorkEndTime.ToString("HH:mm"),
            entity.AppointmentDurationMinutes,
            entity.Currency,
            entity.TimeZone,
            entity.AllowOnlineBooking,
            entity.RequireDepositForBooking,
            entity.DepositAmount
        );
    }
}
