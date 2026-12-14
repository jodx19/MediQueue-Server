// e:\ITI\MY-Projects\MediQueue EMR Clinic System\MediQueue.Server\MediQueue.Application\Appointments\Commands\ProcessMissedAppointmentsCommand.cs
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediatR;
using MediQueue.Application.Common;
using MediQueue.Application.Common.Caching;
using MediQueue.Application.Interfaces;
using MediQueue.Domain.Interfaces;

namespace MediQueue.Application.Appointments.Commands;

/// <summary>
/// Background command to scan and update missed appointments to No-Show status.
/// </summary>
public record ProcessMissedAppointmentsCommand : IRequest<Result<int>>;

public class ProcessMissedAppointmentsCommandHandler : IRequestHandler<ProcessMissedAppointmentsCommand, Result<int>>
{
    private readonly IUnitOfWork _unitOfWork;
    private readonly ICacheService _cacheService;
    private readonly ICurrentUserService _currentUser;

    public ProcessMissedAppointmentsCommandHandler(
        IUnitOfWork unitOfWork,
        ICacheService cacheService,
        ICurrentUserService currentUser)
    {
        _unitOfWork = unitOfWork;
        _cacheService = cacheService;
        _currentUser = currentUser;
    }

    public async Task<Result<int>> Handle(ProcessMissedAppointmentsCommand request, CancellationToken cancellationToken)
    {
        // Appointments scheduled more than 30 minutes ago and still in Scheduled/Confirmed status
        var threshold = DateTime.UtcNow.AddMinutes(-30);
        var missedAppointments = await _unitOfWork.Appointments.GetMissedAppointmentsAsync(threshold);

        if (!missedAppointments.Any())
        {
            return Result<int>.Success(0);
        }

        int updatedCount = 0;
        var affectedTenants = new HashSet<Guid>();
        var affectedAvailability = new HashSet<(Guid TenantId, Guid DoctorId, DateTime Date)>();

        foreach (var appointment in missedAppointments)
        {
            try
            {
                appointment.MarkNoShow();
                await _unitOfWork.Appointments.UpdateAsync(appointment);
                updatedCount++;

                var tenantId = TenantScopedCacheKeys.ResolveTenantId(appointment.TenantId, _currentUser.TenantId);
                if (tenantId != Guid.Empty)
                {
                    affectedTenants.Add(tenantId);
                    affectedAvailability.Add((tenantId, appointment.DoctorId, appointment.ScheduledAt.Date));
                }
            }
            catch (Exception)
            {
                // Continue processing others
                continue;
            }
        }

        if (updatedCount > 0)
        {
            await _unitOfWork.SaveChangesAsync(cancellationToken);

            foreach (var (tenantId, doctorId, date) in affectedAvailability)
            {
                await _cacheService.InvalidateDoctorAvailabilityAsync(tenantId, doctorId, date);
            }

            foreach (var tenantId in affectedTenants)
            {
                await _cacheService.InvalidateTodaysAppointmentsAsync(tenantId);
            }
        }

        return Result<int>.Success(updatedCount);
    }
}
