using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediatR;
using MediQueue.Application.Common;
using MediQueue.Application.Export.Services;
using MediQueue.Application.Interfaces;
using MediQueue.Domain.Interfaces;

namespace MediQueue.Application.Export.Queries;

/// <summary>
/// GDPR-style self-service data export: the tenant admin downloads their
/// clinic's patients as CSV. Tenant scope comes from the JWT via the
/// multi-tenancy query filter — one clinic can never read another's data.
/// </summary>
public record ExportPatientsCsvQuery : IRequest<Result<string>>;

public class ExportPatientsCsvQueryHandler : IRequestHandler<ExportPatientsCsvQuery, Result<string>>
{
    private readonly IUnitOfWork _unitOfWork;
    private readonly ICurrentUserService _currentUser;

    public ExportPatientsCsvQueryHandler(IUnitOfWork unitOfWork, ICurrentUserService currentUser)
    {
        _unitOfWork = unitOfWork;
        _currentUser = currentUser;
    }

    public async Task<Result<string>> Handle(ExportPatientsCsvQuery request, CancellationToken cancellationToken)
    {
        if (_currentUser.TenantId == Guid.Empty)
            return Result<string>.Failure("Tenant context not found.");

        var patients = await _unitOfWork.Patients.GetAllForExportAsync(cancellationToken);

        var csv = CsvWriter.Build(
            ExportRows.PatientsHeader,
            patients.Select(ExportRows.PatientRow));

        return Result<string>.Success(csv);
    }
}

/// <summary>CSV export of the clinic's appointments (full history).</summary>
public record ExportAppointmentsCsvQuery : IRequest<Result<string>>;

public class ExportAppointmentsCsvQueryHandler : IRequestHandler<ExportAppointmentsCsvQuery, Result<string>>
{
    private readonly IUnitOfWork _unitOfWork;
    private readonly ICurrentUserService _currentUser;

    public ExportAppointmentsCsvQueryHandler(IUnitOfWork unitOfWork, ICurrentUserService currentUser)
    {
        _unitOfWork = unitOfWork;
        _currentUser = currentUser;
    }

    public async Task<Result<string>> Handle(ExportAppointmentsCsvQuery request, CancellationToken cancellationToken)
    {
        if (_currentUser.TenantId == Guid.Empty)
            return Result<string>.Failure("Tenant context not found.");

        var appointments = await _unitOfWork.Appointments.GetByDateRangeAsync(
            DateTime.MinValue.ToUniversalTime(),
            DateTime.MaxValue.ToUniversalTime(),
            null,
            cancellationToken);

        var csv = CsvWriter.Build(
            ExportRows.AppointmentsHeader,
            appointments.Select(ExportRows.AppointmentRow));

        return Result<string>.Success(csv);
    }
}
