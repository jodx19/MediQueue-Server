using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediatR;
using MediQueue.Application.Common;
using MediQueue.Application.Common.Caching;
using MediQueue.Application.Interfaces;
using MediQueue.Application.Appointments;
using MediQueue.Application.Appointments.DTOs;
using MediQueue.Domain.Interfaces;

namespace MediQueue.Application.Appointments.Queries;

public record GetTodaysAppointmentsQuery(Guid? DoctorId = null) : IQuery<List<AppointmentListItemDto>>;

public class GetTodaysAppointmentsQueryHandler
    : IRequestHandler<GetTodaysAppointmentsQuery, Result<List<AppointmentListItemDto>>>
{
    private readonly IUnitOfWork _unitOfWork;
    private readonly ICacheService _cacheService;
    private readonly ICurrentUserService _currentUser;

    public GetTodaysAppointmentsQueryHandler(
        IUnitOfWork unitOfWork,
        ICacheService cacheService,
        ICurrentUserService currentUser)
    {
        _unitOfWork = unitOfWork;
        _cacheService = cacheService;
        _currentUser = currentUser;
    }

    public async Task<Result<List<AppointmentListItemDto>>> Handle(
        GetTodaysAppointmentsQuery request,
        CancellationToken cancellationToken)
    {
        var start = DateTime.UtcNow.Date;
        var end = start.AddDays(1);

        var hasGenerationKey = TenantScopedCacheKeys.TryTodaysAppointmentsGenerationKey(
            _currentUser.TenantId,
            out var generationKey);

        var generation = hasGenerationKey
            ? await _cacheService.TryGetActiveGenerationAsync(generationKey)
            : null;

        var cacheKey = string.Empty;
        var hasCacheKey = generation != null && TenantScopedCacheKeys.TryTodaysAppointments(
            _currentUser.TenantId,
            start,
            request.DoctorId,
            generation,
            out cacheKey);

        if (hasCacheKey)
        {
            var cached = await _cacheService.GetAsync<List<AppointmentListItemDto>>(cacheKey);
            if (cached != null)
                return Result<List<AppointmentListItemDto>>.Success(cached);
        }

        var appointments = await _unitOfWork.Appointments.GetByDateRangeAsync(
            start,
            end,
            request.DoctorId,
            cancellationToken);

        var visitMap = await _unitOfWork.ClinicalVisits.GetVisitIdsByAppointmentIdsAsync(
            appointments.Select(a => a.Id),
            cancellationToken);

        var dtoList = appointments
            .OrderBy(a => a.ScheduledAt)
            .Select(a => a.ToListItemDto(visitMap.TryGetValue(a.Id, out var vid) ? vid : null))
            .ToList();

        if (hasCacheKey)
        {
            await _cacheService.SetIfGenerationMatchesAsync(
                generationKey,
                generation!,
                cacheKey,
                dtoList,
                TimeSpan.FromMinutes(1));
        }

        return Result<List<AppointmentListItemDto>>.Success(dtoList);
    }
}
