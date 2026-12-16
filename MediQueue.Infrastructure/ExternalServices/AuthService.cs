// e:\ITI\MY-Projects\MediQueue EMR Clinic System\MediQueue.Server\MediQueue.Infrastructure\ExternalServices\AuthService.cs
using System;
using System.Collections.Generic;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.Tokens;
using MediQueue.Application.Auth.DTOs;
using MediQueue.Application.Common;
using MediQueue.Application.Interfaces;
using MediQueue.Domain.Entities;
using MediQueue.Domain.Enums;
using MediQueue.Domain.Interfaces;

namespace MediQueue.Infrastructure.ExternalServices;

public class AuthService : IAuthService
{
    private readonly IUnitOfWork _unitOfWork;
    private readonly IConfiguration _configuration;
    private readonly IPasswordHasher<AppUser> _passwordHasher;
    private readonly ITokenService _tokenService;
    private readonly ITenantRepository _tenantRepository;
    private readonly ITenantContext _tenantContext;
    private readonly ITenantContextSetter _tenantContextSetter;
    private readonly TimeProvider _timeProvider;

    public AuthService(
        IUnitOfWork unitOfWork,
        IConfiguration configuration,
        IPasswordHasher<AppUser> passwordHasher,
        ITokenService tokenService,
        ITenantRepository tenantRepository,
        ITenantContext tenantContext,
        ITenantContextSetter tenantContextSetter,
        TimeProvider timeProvider)
    {
        _unitOfWork = unitOfWork ?? throw new ArgumentNullException(nameof(unitOfWork));
        _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
        _passwordHasher = passwordHasher ?? throw new ArgumentNullException(nameof(passwordHasher));
        _tokenService = tokenService ?? throw new ArgumentNullException(nameof(tokenService));
        _tenantRepository = tenantRepository ?? throw new ArgumentNullException(nameof(tenantRepository));
        _tenantContext = tenantContext ?? throw new ArgumentNullException(nameof(tenantContext));
        _tenantContextSetter = tenantContextSetter ?? throw new ArgumentNullException(nameof(tenantContextSetter));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    }

    /// <summary>Reads RefreshTokenExpiryDays from config (default 7 if missing).</summary>
    private int RefreshTokenExpiryDays =>
        _configuration.GetValue<int>("JwtSettings:RefreshTokenExpiryDays", 7);

    public async Task<Result<AuthResponseDto>> LoginAsync(LoginRequestDto request)
    {
        // Global lookup by unique Email; UserRepository preserves !IsDeleted.
        var user = await _unitOfWork.Users.GetByEmailAsync(request.Email);
        if (user == null || !user.IsActive)
        {
            return Result<AuthResponseDto>.Failure("Invalid email or password.");
        }

        var verificationResult = _passwordHasher.VerifyHashedPassword(user, user.PasswordHash, request.Password);
        if (verificationResult == PasswordVerificationResult.Failed)
        {
            return Result<AuthResponseDto>.Failure("Invalid email or password.");
        }

        if (!await ValidateAndBindTenantForAuthAsync(user))
        {
            // Keep failure generic to prevent account/tenant enumeration and never issue tokens.
            return Result<AuthResponseDto>.Failure("Invalid email or password.");
        }

        var tokenString = _tokenService.GenerateJwtToken(user);
        var refreshToken = _tokenService.GenerateRefreshToken();

        var utcNow = _timeProvider.GetUtcNow().UtcDateTime;
        var jwtSettings = _configuration.GetSection("JwtSettings");
        var expiryMinutes = int.Parse(jwtSettings["ExpiryMinutes"] ?? "60");
        var expiryTime = utcNow.AddMinutes(expiryMinutes);

        var tokenResponse = new AuthResponseDto(tokenString, refreshToken, expiryTime, user.Username, user.Role.ToString());

        user.UpdateRefreshToken(tokenResponse.RefreshToken, utcNow.AddDays(RefreshTokenExpiryDays));
        await _unitOfWork.Users.UpdateAsync(user);
        await _unitOfWork.SaveChangesAsync();

        return Result<AuthResponseDto>.Success(tokenResponse);
    }

    public async Task<Result<AuthResponseDto>> RefreshTokenAsync(RefreshTokenRequestDto request)
    {
        if (string.IsNullOrWhiteSpace(request.RefreshToken))
        {
            return Result<AuthResponseDto>.Failure("Refresh token is required.");
        }

        // Global lookup by refresh token; UserRepository preserves !IsDeleted.
        var user = await _unitOfWork.Users.GetByRefreshTokenAsync(request.RefreshToken);
        if (user == null || !user.IsActive)
        {
            return Result<AuthResponseDto>.Failure("Invalid refresh token.");
        }

        var utcNow = _timeProvider.GetUtcNow().UtcDateTime;
        if (!user.RefreshTokenExpiryTime.HasValue || user.RefreshTokenExpiryTime.Value <= utcNow)
        {
            return Result<AuthResponseDto>.Failure("Refresh token has expired.");
        }

        if (!await ValidateAndBindTenantForAuthAsync(user))
        {
            return Result<AuthResponseDto>.Failure("Invalid refresh token.");
        }

        var accessToken = _tokenService.GenerateJwtToken(user);
        var newRefreshToken = _tokenService.GenerateRefreshToken();
        var expiresAt = utcNow.AddMinutes(
            int.Parse(_configuration.GetSection("JwtSettings")["ExpiryMinutes"] ?? "60"));

        user.UpdateRefreshToken(newRefreshToken, utcNow.AddDays(RefreshTokenExpiryDays));
        await _unitOfWork.Users.UpdateAsync(user);
        await _unitOfWork.SaveChangesAsync();

        var response = new AuthResponseDto(
            accessToken,
            newRefreshToken,
            expiresAt,
            user.Username,
            user.Role.ToString());

        return Result<AuthResponseDto>.Success(response);
    }

    /// <summary>
    /// Authoritatively validates a user's DB-backed tenant membership against any
    /// explicit host subdomain and against current tenant lifecycle state before
    /// minting tokens. Returns false (fail-closed) when invalid, mismatched, or restricted.
    /// </summary>
    private async Task<bool> ValidateAndBindTenantForAuthAsync(AppUser user)
    {
        if (user.Role == UserRole.SuperAdmin)
        {
            // Platform accounts do not belong to a clinic subdomain; reject if an
            // explicit clinic subdomain was targeted so host-vs-principal boundaries stay strict.
            if (_tenantContextSetter.Source == TenantResolutionSource.ExplicitHost)
                return false;

            _tenantContextSetter.Clear();
            return true;
        }

        // Non-SuperAdmin accounts must belong to an authoritative persisted tenant.
        if (user.TenantId == Guid.Empty)
            return false;

        // When a trusted clinic subdomain (or Dev/Testing explicit X-Subdomain) was resolved,
        // the authenticated account's permanent TenantId MUST match that host tenant.
        if (_tenantContextSetter.Source == TenantResolutionSource.ExplicitHost &&
            _tenantContext.TenantId != user.TenantId)
        {
            return false;
        }

        // Always validate lifecycle state directly against the authoritative repository
        // before minting fresh Access/Refresh tokens (supports shared hosting where host is Unresolved).
        var tenant = await _tenantRepository.GetByIdAsync(user.TenantId);
        var utcNow = _timeProvider.GetUtcNow().UtcDateTime;
        if (tenant is null || tenant.IsDeleted || !tenant.CanAccess(utcNow))
            return false;

        // Bind authoritative DB tenant and slug so TokenService emits accurate Subdomain
        // (never "dev" or an unrelated host).
        _tenantContextSetter.SetTenant(tenant.Id, tenant.Subdomain, TenantResolutionSource.AuthenticatedJwt);
        return true;
    }

    public async Task<Result<AuthResponseDto>> PatientLoginAsync(string mrn, DateTime dateOfBirth)
    {
        if (_tenantContext.TenantId == Guid.Empty)
            return Result<AuthResponseDto>.Failure("Invalid MRN or Date of Birth.");

        var patient = await _unitOfWork.Patients.GetByMRNAsync(mrn);
        if (patient == null || !patient.IsActive)
            return Result<AuthResponseDto>.Failure("Invalid MRN or Date of Birth.");

        var patientDob = patient.DateOfBirth;
        var requestDob = DateOnly.FromDateTime(dateOfBirth);
        if (patientDob != requestDob)
            return Result<AuthResponseDto>.Failure("Invalid MRN or Date of Birth.");

        var user = await _unitOfWork.Users.GetByPatientIdAsync(patient.Id);
        if (user == null || !user.IsActive)
            return Result<AuthResponseDto>.Failure("No account found for this patient.");

        if (!await ValidateAndBindTenantForAuthAsync(user))
            return Result<AuthResponseDto>.Failure("Invalid MRN or Date of Birth.");

        var tokenString = _tokenService.GenerateJwtToken(user);
        var refreshToken = _tokenService.GenerateRefreshToken();

        var utcNow = _timeProvider.GetUtcNow().UtcDateTime;
        var jwtSettings = _configuration.GetSection("JwtSettings");
        var expiryMinutes = int.Parse(jwtSettings["ExpiryMinutes"] ?? "60");
        var expiryTime = utcNow.AddMinutes(expiryMinutes);

        var tokenResponse = new AuthResponseDto(tokenString, refreshToken, expiryTime, user.Username, user.Role.ToString());

        user.UpdateRefreshToken(tokenResponse.RefreshToken, utcNow.AddDays(RefreshTokenExpiryDays));
        await _unitOfWork.Users.UpdateAsync(user);
        await _unitOfWork.SaveChangesAsync();

        return Result<AuthResponseDto>.Success(tokenResponse);
    }

    /// <inheritdoc />
    public async Task LogoutAsync(string userId, CancellationToken ct = default)
    {
        // Silent: do NOT reveal whether the user exists. The /logout endpoint
        // returns 204 unconditionally — probing a userId by calling logout
        // must not be a discovery oracle.
        if (string.IsNullOrWhiteSpace(userId) || !Guid.TryParse(userId, out var id) || id == Guid.Empty)
            return;

        var user = await _unitOfWork.Users.GetByIdForLogoutAsync(id, ct);
        if (user is null)
            return;

        // Defense in depth: when a clinic TenantContext is bound, prevent cross-tenant revocation.
        if (user.Role != UserRole.SuperAdmin
            && _tenantContext.TenantId != Guid.Empty
            && user.TenantId != _tenantContext.TenantId)
        {
            return;
        }

        // Idempotent: repeated logout or already-revoked tokens require no write.
        if (user.RefreshToken is null && !user.RefreshTokenExpiryTime.HasValue)
            return;

        user.RevokeRefreshToken();
        await _unitOfWork.Users.UpdateAsync(user);
        await _unitOfWork.SaveChangesAsync(ct);
    }

}
