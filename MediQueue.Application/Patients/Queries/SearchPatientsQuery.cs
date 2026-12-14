// e:\ITI\MY-Projects\MediQueue EMR Clinic System\MediQueue.Server\MediQueue.Application\Patients\Queries\SearchPatientsQuery.cs
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AutoMapper;
using MediatR;
using MediQueue.Application.Common;
using MediQueue.Application.Common.Caching;
using MediQueue.Application.Interfaces;
using MediQueue.Application.Patients.DTOs;
using MediQueue.Domain.Interfaces;

namespace MediQueue.Application.Patients.Queries;

public record SearchPatientsQuery(string SearchTerm, int PageNumber = 1, int PageSize = 20) : IQuery<PagedResult<PatientSummaryDto>>;

public class SearchPatientsQueryHandler : IRequestHandler<SearchPatientsQuery, Result<PagedResult<PatientSummaryDto>>>
{
    private readonly IUnitOfWork _unitOfWork;
    private readonly IMapper _mapper;
    private readonly ICacheService _cacheService;
    private readonly ICurrentUserService _currentUser;

    public SearchPatientsQueryHandler(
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

    public async Task<Result<PagedResult<PatientSummaryDto>>> Handle(SearchPatientsQuery request, CancellationToken cancellationToken)
    {
        var normalizedSearchTerm = string.IsNullOrWhiteSpace(request.SearchTerm)
            ? string.Empty
            : request.SearchTerm.Trim();

        var hasGenerationKey = TenantScopedCacheKeys.TryPatientSearchGenerationKey(
            _currentUser.TenantId,
            out var generationKey);

        var generation = hasGenerationKey
            ? await _cacheService.TryGetActiveGenerationAsync(generationKey)
            : null;

        var cacheKey = string.Empty;
        var hasCacheKey = generation != null && TenantScopedCacheKeys.TryPatientSearch(
            _currentUser.TenantId,
            normalizedSearchTerm,
            request.PageNumber,
            request.PageSize,
            generation,
            out cacheKey);

        if (hasCacheKey)
        {
            var cachedResult = await _cacheService.GetAsync<PagedResult<PatientSummaryDto>>(cacheKey);
            if (cachedResult != null)
            {
                return Result<PagedResult<PatientSummaryDto>>.Success(cachedResult);
            }
        }

        var pagedPatients = await _unitOfWork.Patients.SearchAsync(normalizedSearchTerm, request.PageNumber, request.PageSize);
        
        // AutoMapper ProjectTo is usually used with IQueryable, but since repository returns PagedResult<Patient>, we map the Items.
        var itemsDto = pagedPatients.Items.Select(p => _mapper.Map<PatientSummaryDto>(p)).ToList();
        
        var result = PagedResult<PatientSummaryDto>.Create(itemsDto, pagedPatients.TotalCount, pagedPatients.PageNumber, pagedPatients.PageSize);

        if (hasCacheKey)
        {
            await _cacheService.SetIfGenerationMatchesAsync(
                generationKey,
                generation!,
                cacheKey,
                result,
                TimeSpan.FromMinutes(2));
        }

        return Result<PagedResult<PatientSummaryDto>>.Success(result);
    }
}
