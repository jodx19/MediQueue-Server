// e:\ITI\MY-Projects\MediQueue EMR Clinic System\MediQueue.Server\MediQueue.Application\Doctors\Queries\GetDoctorAvailabilityQuery.cs
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AutoMapper;
using MediatR;
using MediQueue.Application.Common;
using MediQueue.Application.Common.Caching;
using MediQueue.Application.Interfaces;
using MediQueue.Application.Doctors.DTOs;
using MediQueue.Domain.Interfaces;

namespace MediQueue.Application.Doctors.Queries;

public record GetDoctorAvailabilityQuery(Guid DoctorId, DateTime Date) : IQuery<DoctorAvailabilityDto>;

public class GetDoctorAvailabilityQueryHandler : IRequestHandler<GetDoctorAvailabilityQuery, Result<DoctorAvailabilityDto>>
{
    private readonly IUnitOfWork _unitOfWork;
    private readonly IMapper _mapper;
    private readonly ICacheService _cacheService;
    private readonly ICurrentUserService _currentUser;

    public GetDoctorAvailabilityQueryHandler(
        IUnitOfWork unitOfWork,
        IMapper mapper,
        ICacheService cacheService,
        ICurrentUserService currentUser)
    {
        _unitOfWork = unitOfWork;
        _mapper = mapper;
        _cacheService = cacheService;
        _currentUser = currentUser;
    }

    public async Task<Result<DoctorAvailabilityDto>> Handle(GetDoctorAvailabilityQuery request, CancellationToken cancellationToken)
    {
        var targetDate = request.Date.Date;

        var hasDoctorGenKey = TenantScopedCacheKeys.TryDoctorAvailabilityDoctorGenerationKey(
            _currentUser.TenantId,
            request.DoctorId,
            out var doctorGenerationKey);

        var dateGenerationKey = string.Empty;
        var hasDateGenKey = hasDoctorGenKey && TenantScopedCacheKeys.TryDoctorAvailabilityDateGenerationKey(
            _currentUser.TenantId,
            request.DoctorId,
            targetDate,
            out dateGenerationKey);

        string? doctorGeneration = null;
        string? dateGeneration = null;
        if (hasDateGenKey)
        {
            doctorGeneration = await _cacheService.TryGetActiveGenerationAsync(doctorGenerationKey);
            if (doctorGeneration != null)
            {
                dateGeneration = await _cacheService.TryGetActiveGenerationAsync(dateGenerationKey);
            }
        }

        var cacheKey = string.Empty;
        var hasCacheKey = doctorGeneration != null
            && dateGeneration != null
            && TenantScopedCacheKeys.TryDoctorAvailability(
                _currentUser.TenantId,
                request.DoctorId,
                targetDate,
                doctorGeneration,
                dateGeneration,
                out cacheKey);

        if (hasCacheKey)
        {
            var cachedResult = await _cacheService.GetAsync<DoctorAvailabilityDto>(cacheKey);
            if (cachedResult != null)
            {
                return Result<DoctorAvailabilityDto>.Success(cachedResult);
            }
        }

        var doctor = await _unitOfWork.Doctors.GetByIdAsync(request.DoctorId);
        if (doctor == null)
        {
            return Result<DoctorAvailabilityDto>.Failure($"Doctor with ID '{request.DoctorId}' was not found.");
        }

        var dayOfWeek = targetDate.DayOfWeek;

        var shift = doctor.WorkingShifts.FirstOrDefault(s => s.DayOfWeek == dayOfWeek);
        if (shift == null)
        {
            // Doctor is not working on this day
            var emptyResult = new DoctorAvailabilityDto
            {
                DoctorId = request.DoctorId,
                Date = targetDate,
                WorkingShift = null,
                Slots = []
            };
            return Result<DoctorAvailabilityDto>.Success(emptyResult);
        }

        var shiftDto = _mapper.Map<WorkingShiftDto>(shift);
        
        var appointments = await _unitOfWork.Appointments.GetDoctorScheduleAsync(request.DoctorId, targetDate);
        
        // Count bookings per slot start time
        var slotBookings = appointments
            .Where(a => a.Status == Domain.Enums.AppointmentStatus.Scheduled || a.Status == Domain.Enums.AppointmentStatus.Confirmed)
            .GroupBy(a => TimeOnly.FromDateTime(a.ScheduledAt))
            .ToDictionary(g => g.Key, g => g.Count());

        var availableSlots = shift.GenerateSlots()
            .Select(slotTime => new AvailableSlotDto
            {
                Time = slotTime,
                IsBooked = slotBookings.ContainsKey(slotTime) && slotBookings[slotTime] >= shift.MaxPatientsPerSlot
            })
            .ToList();

        var resultDto = new DoctorAvailabilityDto
        {
            DoctorId = request.DoctorId,
            Date = targetDate,
            WorkingShift = shiftDto,
            Slots = availableSlots
        };

        if (hasCacheKey)
        {
            await _cacheService.SetIfGenerationsMatchAsync(
                doctorGenerationKey,
                doctorGeneration!,
                dateGenerationKey,
                dateGeneration!,
                cacheKey,
                resultDto,
                TimeSpan.FromMinutes(5));
        }

        return Result<DoctorAvailabilityDto>.Success(resultDto);
    }
}
