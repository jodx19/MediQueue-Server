// e:\ITI\MY-Projects\MediQueue EMR Clinic System\MediQueue.Server\MediQueue.Application\Patients\Commands\DeactivatePatientCommand.cs
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using FluentValidation;
using MediatR;
using MediQueue.Application.Common;
using MediQueue.Application.Common.Caching;
using MediQueue.Application.Interfaces;
using MediQueue.Domain.Enums;
using MediQueue.Domain.Exceptions;
using MediQueue.Domain.Interfaces;

namespace MediQueue.Application.Patients.Commands;

public record DeactivatePatientCommand(Guid PatientId, string Reason = "") : ICommand;

public class DeactivatePatientCommandValidator : AbstractValidator<DeactivatePatientCommand>
{
    public DeactivatePatientCommandValidator()
    {
        RuleFor(x => x.PatientId).NotEmpty();
        RuleFor(x => x.Reason).NotEmpty();
    }
}

public class DeactivatePatientCommandHandler : IRequestHandler<DeactivatePatientCommand, Result>
{
    private readonly IUnitOfWork _unitOfWork;
    private readonly ICacheService _cacheService;
    private readonly ICurrentUserService _currentUser;

    public DeactivatePatientCommandHandler(
        IUnitOfWork unitOfWork,
        ICacheService cacheService,
        ICurrentUserService currentUser)
    {
        _unitOfWork = unitOfWork;
        _cacheService = cacheService;
        _currentUser = currentUser;
    }

    public async Task<Result> Handle(DeactivatePatientCommand request, CancellationToken cancellationToken)
    {
        try
        {
            var patient = await _unitOfWork.Patients.GetByIdAsync(request.PatientId);
            if (patient == null)
            {
                return Result.Failure($"Patient with ID '{request.PatientId}' was not found.");
            }

            // Collect affected (DoctorId, Date) slots BEFORE SaveChangesAsync cascades
            // soft-delete to this patient's appointments in ClinicDbContext.
            var affectedSlots = new HashSet<(Guid DoctorId, DateTime Date)>();
            if (_unitOfWork.Appointments is not null)
            {
                const int pageSize = 200;
                var page = 1;
                while (true)
                {
                    var history = await _unitOfWork.Appointments.GetPatientHistoryAsync(patient.Id, page, pageSize);
                    if (history?.Items is null)
                        break;

                    var anyInPage = false;
                    foreach (var appointment in history.Items)
                    {
                        anyInPage = true;
                        if (appointment.Status != AppointmentStatus.Cancelled)
                        {
                            affectedSlots.Add((appointment.DoctorId, appointment.ScheduledAt.Date));
                        }
                    }

                    if (!anyInPage || page * pageSize >= history.TotalCount)
                        break;

                    page++;
                }
            }

            patient.Deactivate();

            await _unitOfWork.Patients.UpdateAsync(patient);
            await _unitOfWork.Patients.SoftDeleteAsync(patient.Id);
            await _unitOfWork.SaveChangesAsync(cancellationToken);

            var tenantId = TenantScopedCacheKeys.ResolveTenantId(patient.TenantId, _currentUser.TenantId);
            await _cacheService.InvalidatePatientSearchAsync(tenantId);
            await _cacheService.InvalidateTodaysAppointmentsAsync(tenantId);

            foreach (var (doctorId, date) in affectedSlots)
            {
                await _cacheService.InvalidateDoctorAvailabilityAsync(tenantId, doctorId, date);
            }

            return Result.Success();
        }
        catch (DomainException ex)
        {
            return Result.Failure(ex.Message);
        }
    }
}
