using System;
using System.Threading;
using System.Threading.Tasks;
using FluentValidation;
using MediatR;
using MediQueue.Application.Common;
using MediQueue.Application.Interfaces;
using MediQueue.Domain.Entities;
using MediQueue.Domain.Interfaces;
using Microsoft.AspNetCore.Identity;

namespace MediQueue.Application.Auth.Commands;

public class ResetPasswordCommand : ICommand
{
    public string Email { get; set; } = string.Empty;
    public string Token { get; set; } = string.Empty;
    public string NewPassword { get; set; } = string.Empty;
}

public class ResetPasswordCommandValidator : AbstractValidator<ResetPasswordCommand>
{
    public ResetPasswordCommandValidator()
    {
        RuleFor(x => x.Email).NotEmpty().EmailAddress();
        RuleFor(x => x.Token).NotEmpty();
        RuleFor(x => x.NewPassword).NotEmpty().MinimumLength(8)
            .WithMessage("Password must be at least 8 characters long.");
    }
}

public class ResetPasswordCommandHandler : IRequestHandler<ResetPasswordCommand, Result>
{
    private readonly IUnitOfWork _unitOfWork;
    private readonly IPasswordHasher<AppUser> _passwordHasher;
    private readonly ITenantRepository _tenantRepository;
    private readonly ITenantContext _tenantContext;
    private readonly ITenantContextSetter _tenantContextSetter;
    private readonly TimeProvider _timeProvider;

    public ResetPasswordCommandHandler(
        IUnitOfWork unitOfWork,
        IPasswordHasher<AppUser> passwordHasher,
        ITenantRepository tenantRepository,
        ITenantContext tenantContext,
        ITenantContextSetter tenantContextSetter,
        TimeProvider timeProvider)
    {
        _unitOfWork = unitOfWork;
        _passwordHasher = passwordHasher;
        _tenantRepository = tenantRepository;
        _tenantContext = tenantContext;
        _tenantContextSetter = tenantContextSetter;
        _timeProvider = timeProvider;
    }

    public async Task<Result> Handle(ResetPasswordCommand request, CancellationToken cancellationToken)
    {
        var user = await _unitOfWork.Users.GetByEmailAsync(request.Email);
        var utcNow = _timeProvider.GetUtcNow().UtcDateTime;

        if (user == null ||
            !user.IsActive ||
            !await AuthTenantLifecycleValidator.IsTenantAllowedForUserAsync(
                user,
                _tenantRepository,
                _tenantContext,
                _tenantContextSetter,
                utcNow,
                cancellationToken) ||
            user.PasswordResetToken != request.Token ||
            user.PasswordResetTokenExpiresAt == null ||
            user.PasswordResetTokenExpiresAt < utcNow)
        {
            return Result.Failure("Invalid or expired password reset token.");
        }

        var newPasswordHash = _passwordHasher.HashPassword(user, request.NewPassword);
        
        user.ResetPassword(newPasswordHash);

        await _unitOfWork.Users.UpdateAsync(user);
        await _unitOfWork.SaveChangesAsync(cancellationToken);

        return Result.Success();
    }
}
