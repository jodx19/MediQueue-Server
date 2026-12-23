using System;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using FluentValidation;
using MediatR;
using MediQueue.Application.Auth.DTOs;
using MediQueue.Application.Common;
using MediQueue.Application.Common.Caching;
using MediQueue.Application.Interfaces;
using MediQueue.Domain.Entities;
using MediQueue.Domain.Interfaces;

namespace MediQueue.Application.Auth.Commands;

public class PatientLoginCommand : IRequest<Result<AuthResponseDto>>
{
    public string MRN { get; set; } = string.Empty;
    public DateOnly DateOfBirth { get; set; }

    /// <summary>
    /// Explicit clinic subdomain slug used on shared-hosting deployments
    /// (e.g. *.runasp.net) where no clinic subdomain is present in the Host header.
    /// Ignored/verified against the host tenant on custom subdomains.
    /// </summary>
    public string? ClinicSubdomain { get; set; }
}

public class PatientLoginCommandValidator : AbstractValidator<PatientLoginCommand>
{
    public PatientLoginCommandValidator()
    {
        RuleFor(x => x.MRN).NotEmpty().WithMessage("Medical Record Number (MRN) is required.");
        RuleFor(x => x.DateOfBirth).NotEmpty().WithMessage("Date of Birth is required.");
    }
}

public class PatientLoginCommandHandler : IRequestHandler<PatientLoginCommand, Result<AuthResponseDto>>
{
    private readonly IUnitOfWork _unitOfWork;
    private readonly ITokenService _tokenService;
    private readonly ICacheService _cacheService;
    private readonly ICurrentUserService _currentUser;
    private readonly ITenantRepository _tenantRepository;
    private readonly TimeProvider _timeProvider;

    public PatientLoginCommandHandler(
        IUnitOfWork unitOfWork,
        ITokenService tokenService,
        ICacheService cacheService,
        ICurrentUserService currentUser,
        ITenantRepository tenantRepository,
        TimeProvider timeProvider)
    {
        _unitOfWork = unitOfWork ?? throw new ArgumentNullException(nameof(unitOfWork));
        _tokenService = tokenService ?? throw new ArgumentNullException(nameof(tokenService));
        _cacheService = cacheService ?? throw new ArgumentNullException(nameof(cacheService));
        _currentUser = currentUser ?? throw new ArgumentNullException(nameof(currentUser));
        _tenantRepository = tenantRepository ?? throw new ArgumentNullException(nameof(tenantRepository));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    }

    private static readonly Regex ClinicSubdomainSlugRegex = new(
        @"^[a-z0-9](?:[a-z0-9-]{0,48}[a-z0-9])?$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public async Task<Result<AuthResponseDto>> Handle(PatientLoginCommand request, CancellationToken cancellationToken)
    {
        const string genericFailure = "Invalid MRN or Date of Birth.";
        var utcNow = _timeProvider.GetUtcNow().UtcDateTime;
        Tenant? tenant;
        Guid effectiveTenantId;

        if (_currentUser.TenantId != Guid.Empty)
        {
            tenant = await _tenantRepository.GetByIdAsync(_currentUser.TenantId, cancellationToken);
            if (tenant is null || tenant.IsDeleted || !tenant.CanAccess(utcNow))
            {
                return Result<AuthResponseDto>.Failure(genericFailure);
            }

            if (!string.IsNullOrWhiteSpace(request.ClinicSubdomain))
            {
                var requestedSlug = request.ClinicSubdomain.Trim().ToLowerInvariant();
                if (!string.Equals(requestedSlug, tenant.Subdomain, StringComparison.OrdinalIgnoreCase))
                {
                    return Result<AuthResponseDto>.Failure(genericFailure);
                }
            }

            effectiveTenantId = tenant.Id;
        }
        else
        {
            // Shared-hosting path: require an explicit, valid ClinicSubdomain in the body
            // and verify it authoritatively against the database. Never leak existence.
            var slug = request.ClinicSubdomain?.Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(slug) || slug.Length > 50 || !ClinicSubdomainSlugRegex.IsMatch(slug))
            {
                return Result<AuthResponseDto>.Failure(genericFailure);
            }

            tenant = await _tenantRepository.GetBySubdomainAsync(slug, cancellationToken);
            if (tenant is null || tenant.IsDeleted || !tenant.CanAccess(utcNow))
            {
                return Result<AuthResponseDto>.Failure(genericFailure);
            }

            effectiveTenantId = tenant.Id;
        }

        if (!TenantScopedCacheKeys.TryPatientLoginAttempts(effectiveTenantId, request.MRN, out var cacheKey))
        {
            return Result<AuthResponseDto>.Failure(genericFailure);
        }

        var attempts = await _cacheService.GetAsync<int>(cacheKey);

        if (attempts >= 5)
        {
            return Result<AuthResponseDto>.Failure("Account temporarily locked. Try again in 15 minutes.");
        }

        var patient = await _unitOfWork.Patients.GetByMRNForTenantAsync(
            effectiveTenantId,
            request.MRN.Trim(),
            cancellationToken);
        if (patient == null || patient.TenantId != effectiveTenantId)
        {
            await _cacheService.SetAsync(cacheKey, attempts + 1, TimeSpan.FromMinutes(15));
            return Result<AuthResponseDto>.Failure(genericFailure);
        }

        if (patient.DateOfBirth != request.DateOfBirth)
        {
            await _cacheService.SetAsync(cacheKey, attempts + 1, TimeSpan.FromMinutes(15));
            return Result<AuthResponseDto>.Failure(genericFailure);
        }

        if (!patient.IsActive)
        {
            await _cacheService.SetAsync(cacheKey, attempts + 1, TimeSpan.FromMinutes(15));
            return Result<AuthResponseDto>.Failure("This patient account has been deactivated.");
        }

        await _cacheService.RemoveAsync(cacheKey);

        // Retrieve existing AppUser for this patient, or create a persistent one if missing
        var user = await _unitOfWork.Users.GetByPatientIdAsync(patient.Id);
        if (user == null)
        {
            var username = patient.MedicalRecordNumber.Replace("-", "").ToLower();
            var email = patient.ContactInfo.Email ?? $"{username}@mediqueue.local";
            
            user = AppUser.Create(
                username,
                email,
                patient.PersonName.FirstName,
                patient.PersonName.LastName,
                patient.ContactInfo.Phone,
                passwordHash: string.Empty, // Patients log in via MRN+DOB
                role: UserRole.Patient,
                doctorId: null,
                patientId: patient.Id
            );

            user.TenantId = patient.TenantId;

            await _unitOfWork.Users.AddAsync(user);
            await _unitOfWork.SaveChangesAsync(cancellationToken);
        }

        if (user.TenantId != effectiveTenantId || !user.IsActive)
        {
            return Result<AuthResponseDto>.Failure(user.TenantId != effectiveTenantId
                ? genericFailure
                : "User account is deactivated.");
        }

        var tokenString = _tokenService.GenerateJwtToken(user);
        var refreshToken = _tokenService.GenerateRefreshToken();
        
        // Expiry time (default to 60 minutes)
        var expiryTime = utcNow.AddMinutes(60);

        user.UpdateRefreshToken(refreshToken, utcNow.AddDays(7));
        await _unitOfWork.Users.UpdateAsync(user);
        await _unitOfWork.SaveChangesAsync(cancellationToken);

        var response = new AuthResponseDto(tokenString, refreshToken, expiryTime, user.Username, "Patient");
        return Result<AuthResponseDto>.Success(response);
    }
}
