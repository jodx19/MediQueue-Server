// e:\ITI\MY-Projects\MediQueue EMR Clinic System\MediQueue.Server\MediQueue.Application\Doctors\Queries\GetDoctorsBySpecialtyQuery.cs
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AutoMapper;
using MediatR;
using MediQueue.Application.Common;
using MediQueue.Application.Common.Caching;
using MediQueue.Application.Interfaces;
using MediQueue.Application.Doctors.DTOs;
using MediQueue.Domain.Enums;
using MediQueue.Domain.Interfaces;

namespace MediQueue.Application.Doctors.Queries;

public record GetDoctorsBySpecialtyQuery(MedicalSpecialty Specialty, int PageNumber = 1, int PageSize = 10) : IQuery<PagedResult<DoctorSummaryDto>>;

public class GetDoctorsBySpecialtyQueryHandler : IRequestHandler<GetDoctorsBySpecialtyQuery, Result<PagedResult<DoctorSummaryDto>>>
{
    private readonly IUnitOfWork _unitOfWork;
    private readonly IMapper _mapper;
    private readonly ICacheService _cacheService;
    private readonly ICurrentUserService _currentUser;

    public GetDoctorsBySpecialtyQueryHandler(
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

    public async Task<Result<PagedResult<DoctorSummaryDto>>> Handle(GetDoctorsBySpecialtyQuery request, CancellationToken cancellationToken)
    {
        var hasGenerationKey = TenantScopedCacheKeys.TryDoctorsBySpecialtyGenerationKey(
            _currentUser.TenantId,
            out var generationKey);

        var generation = hasGenerationKey
            ? await _cacheService.TryGetActiveGenerationAsync(generationKey)
            : null;

        var cacheKey = string.Empty;
        var hasCacheKey = generation != null && TenantScopedCacheKeys.TryDoctorsBySpecialty(
            _currentUser.TenantId,
            request.Specialty,
            request.PageNumber,
            request.PageSize,
            generation,
            out cacheKey);

        if (hasCacheKey)
        {
            var cachedResult = await _cacheService.GetAsync<PagedResult<DoctorSummaryDto>>(cacheKey);
            if (cachedResult != null)
            {
                return Result<PagedResult<DoctorSummaryDto>>.Success(cachedResult);
            }
        }

        var doctors = await _unitOfWork.Doctors.GetBySpecialtyAsync(request.Specialty);
        var allSpecialtyDoctors = doctors.Select(d => _mapper.Map<DoctorSummaryDto>(d)).ToList();

        var count = allSpecialtyDoctors.Count;
        var items = allSpecialtyDoctors
            .Skip((request.PageNumber - 1) * request.PageSize)
            .Take(request.PageSize)
            .ToList();
        var result = PagedResult<DoctorSummaryDto>.Create(items, count, request.PageNumber, request.PageSize);

        if (hasCacheKey)
        {
            await _cacheService.SetIfGenerationMatchesAsync(
                generationKey,
                generation!,
                cacheKey,
                result,
                TimeSpan.FromMinutes(10));
        }

        return Result<PagedResult<DoctorSummaryDto>>.Success(result);
    }
}
