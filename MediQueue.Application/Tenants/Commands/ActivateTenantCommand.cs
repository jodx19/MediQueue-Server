using System;
using System.Threading;
using System.Threading.Tasks;
using MediatR;
using MediQueue.Application.Common;
using MediQueue.Domain.Interfaces;

namespace MediQueue.Application.Tenants.Commands;

public record ActivateTenantCommand(Guid TenantId) : IRequest<Result>;

public class ActivateTenantCommandHandler : IRequestHandler<ActivateTenantCommand, Result>
{
    private readonly ITenantRepository _tenantRepo;
    private readonly TimeProvider _timeProvider;

    public ActivateTenantCommandHandler(ITenantRepository tenantRepo, TimeProvider timeProvider)
    {
        _tenantRepo = tenantRepo;
        _timeProvider = timeProvider;
    }

    public async Task<Result> Handle(ActivateTenantCommand request, CancellationToken cancellationToken)
    {
        var updated = await _tenantRepo.SetActiveStatusAsync(
            request.TenantId,
            isActive: true,
            _timeProvider.GetUtcNow().UtcDateTime,
            cancellationToken);

        return updated
            ? Result.Success()
            : Result.Failure("Tenant not found.");
    }
}
