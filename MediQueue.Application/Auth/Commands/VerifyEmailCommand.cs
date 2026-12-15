// Path: MediQueue.Application/Auth/Commands/VerifyEmailCommand.cs
using System;
using System.Threading;
using System.Threading.Tasks;
using MediatR;
using MediQueue.Application.Common;
using MediQueue.Application.Interfaces;
using MediQueue.Domain.Interfaces;

namespace MediQueue.Application.Auth.Commands;

public class VerifyEmailCommand : IRequest<Result>
{
    public string UserId { get; set; } = null!;
    public string VerificationToken { get; set; } = null!;
}

public class VerifyEmailCommandHandler : IRequestHandler<VerifyEmailCommand, Result>
{
    private readonly IUnitOfWork _unitOfWork;
    private readonly ITenantRepository _tenantRepository;
    private readonly ITenantContext _tenantContext;
    private readonly TimeProvider _timeProvider;

    public VerifyEmailCommandHandler(
        IUnitOfWork unitOfWork,
        ITenantRepository tenantRepository,
        ITenantContext tenantContext,
        TimeProvider timeProvider)
    {
        _unitOfWork = unitOfWork;
        _tenantRepository = tenantRepository;
        _tenantContext = tenantContext;
        _timeProvider = timeProvider;
    }

    public async Task<Result> Handle(VerifyEmailCommand request, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(request.UserId, out var userId))
            return Result.Failure("Invalid user identifier.");

        if (_tenantContext.TenantId == Guid.Empty)
            return Result.Failure("Invalid or expired verification token.");

        var utcNow = _timeProvider.GetUtcNow().UtcDateTime;
        var tenant = await _tenantRepository.GetByIdAsync(_tenantContext.TenantId, cancellationToken);
        if (tenant is null || tenant.IsDeleted || !tenant.CanAccess(utcNow))
            return Result.Failure("Invalid or expired verification token.");

        var user = await _unitOfWork.Users.GetByIdAsync(userId);
        if (user is null)
            return Result.Failure("User not found.");

        if (user.TenantId != _tenantContext.TenantId)
            return Result.Failure("Invalid or expired verification token.");

        // Delegate token validation & state change to the domain entity
        var domainResult = user.ConfirmEmail(request.VerificationToken);
        if (!domainResult.IsSuccess)
            return Result.Failure(domainResult.Error!);

        await _unitOfWork.Users.UpdateAsync(user);
        await _unitOfWork.SaveChangesAsync(cancellationToken);

        return Result.Success();
    }
}
