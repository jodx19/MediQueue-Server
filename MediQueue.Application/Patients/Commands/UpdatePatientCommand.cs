// e:\ITI\MY-Projects\MediQueue EMR Clinic System\MediQueue.Server\MediQueue.Application\Patients\Commands\UpdatePatientCommand.cs
using System;
using System.Threading;
using System.Threading.Tasks;
using AutoMapper;
using FluentValidation;
using MediatR;
using MediQueue.Application.Common;
using MediQueue.Application.Common.Caching;
using MediQueue.Application.Interfaces;
using MediQueue.Application.Patients.DTOs;
using MediQueue.Domain.Exceptions;
using MediQueue.Domain.Interfaces;
using MediQueue.Domain.ValueObjects;

namespace MediQueue.Application.Patients.Commands;

public class UpdatePatientCommand : ICommand<PatientDto>
{
    public Guid PatientId { get; set; }
    public string Phone { get; set; } = string.Empty;
    public string? Email { get; set; }
    public string? AlternativePhone { get; set; }
}

public class UpdatePatientCommandValidator : AbstractValidator<UpdatePatientCommand>
{
    public UpdatePatientCommandValidator()
    {
        RuleFor(x => x.PatientId).NotEmpty();
        RuleFor(x => x.Phone).NotEmpty().Matches(@"^01[0125][0-9]{8}$");
        RuleFor(x => x.Email).EmailAddress().When(x => !string.IsNullOrEmpty(x.Email));
    }
}

public class UpdatePatientCommandHandler : IRequestHandler<UpdatePatientCommand, Result<PatientDto>>
{
    private readonly IUnitOfWork _unitOfWork;
    private readonly IMapper _mapper;
    private readonly ICacheService _cacheService;
    private readonly ICurrentUserService _currentUser;

    public UpdatePatientCommandHandler(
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

    public async Task<Result<PatientDto>> Handle(UpdatePatientCommand request, CancellationToken cancellationToken)
    {
        try
        {
            var patient = await _unitOfWork.Patients.GetByIdAsync(request.PatientId);
            if (patient == null)
            {
                return Result<PatientDto>.Failure($"Patient with ID '{request.PatientId}' was not found.");
            }

            var contactInfo = new ContactInfo(request.Phone, request.Email, request.AlternativePhone);
            patient.UpdateContactInfo(contactInfo);

            await _unitOfWork.Patients.UpdateAsync(patient);
            await _unitOfWork.SaveChangesAsync(cancellationToken);

            var tenantId = TenantScopedCacheKeys.ResolveTenantId(patient.TenantId, _currentUser.TenantId);
            await _cacheService.InvalidatePatientSearchAsync(tenantId);

            var dto = _mapper.Map<PatientDto>(patient);
            return Result<PatientDto>.Success(dto);
        }
        catch (DomainException ex)
        {
            return Result<PatientDto>.Failure(ex.Message);
        }
    }
}
