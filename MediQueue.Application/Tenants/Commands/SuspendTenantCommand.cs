using System;
using System.Threading;
using System.Threading.Tasks;
using MediatR;
using MediQueue.Application.Common;
using MediQueue.Domain.Interfaces;

namespace MediQueue.Application.Tenants.Commands;

public record SuspendTenantCommand(Guid TenantId) : IRequest<Result>;

public class SuspendTenantCommandHandler : IRequestHandler<SuspendTenantCommand, Result>
{
    private readonly ITenantRepository _tenantRepo;
    private readonly TimeProvider _timeProvider;

    public SuspendTenantCommandHandler(ITenantRepository tenantRepo, TimeProvider timeProvider)
    {
        _tenantRepo = tenantRepo;
        _timeProvider = timeProvider;
    }

    public async Task<Result> Handle(SuspendTenantCommand request, CancellationToken cancellationToken)
    {
        var updated = await _tenantRepo.SetActiveStatusAsync(
            request.TenantId,
            isActive: false,
            _timeProvider.GetUtcNow().UtcDateTime,
            cancellationToken);

        return updated
            ? Result.Success()
            : Result.Failure("Tenant not found.");
    }
}
