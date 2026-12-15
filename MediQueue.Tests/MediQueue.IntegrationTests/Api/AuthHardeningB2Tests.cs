using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IdentityModel.Tokens.Jwt;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Hangfire;
using Hangfire.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IdentityModel.Tokens;
using MediQueue.API.Middleware;
using MediQueue.Application.Auth.Commands;
using MediQueue.Application.Interfaces;
using MediQueue.Domain.Entities;
using MediQueue.Domain.Enums;
using MediQueue.Domain.Interfaces;
using MediQueue.Domain.ValueObjects;
using MediQueue.Infrastructure.Persistence.Context;
using Xunit;

namespace MediQueue.IntegrationTests.Api;

public class AuthHardeningB2Tests
{
    private const string TestJwtSecret = "TestSuperSecretKeyThatIsLongEnoughForHmacSha256!";
    private const string TestJwtIssuer = "MediQueueB2Test";
    private const string TestJwtAudience = "MediQueueB2TestClient";

    private static readonly Guid DevTenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly Guid TenantAlphaId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid TenantBetaId = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid TenantSuspendedId = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly Guid TenantDeletedId = Guid.Parse("44444444-4444-4444-4444-444444444444");

    [Fact]
    public async Task SuperAdminLogout_WhenTenantContextIsEmpty_RevokesRefreshTokenAndRejectsRepeatedUse()
    {
        await using var factory = new B2WebAppFactory("Production");
        var seeded = await SeedStandardDataAsync(factory);

        using var client = factory.CreateHttpsClient();

        // 1. Login as SuperAdmin on shared hosting -> JWT omits TenantId; RefreshToken persisted in DB.
        string superJwt;
        string superRefresh;
        using (var loginReq = CreateRequest(HttpMethod.Post, "https://mediqueue-api.runasp.net/api/auth/login"))
        {
            loginReq.Content = JsonContent.Create(new { Email = "superadmin@platform.test", Password = "SuperPassword123!" });
            using var loginRes = await client.SendAsync(loginReq);
            loginRes.StatusCode.Should().Be(HttpStatusCode.OK);

            var data = (await loginRes.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data");
            superJwt = data.GetProperty("token").GetString()!;
            superRefresh = data.GetProperty("refreshToken").GetString()!;
        }

        // Verify SuperAdmin DB row carries DevTenantId while JWT omits TenantId.
        var parsedJwt = new JwtSecurityTokenHandler().ReadJwtToken(superJwt);
        parsedJwt.Claims.Should().NotContain(c => c.Type == "TenantId" || c.Type == "tenantId");

        // 2. Call POST /api/auth/logout -> TenantAccessMiddleware clears TenantContext (Guid.Empty),
        //    yet GetByIdForLogoutAsync locates the SuperAdmin and revokes its RefreshToken.
        using (var logoutReq = CreateRequest(HttpMethod.Post, "https://mediqueue-api.runasp.net/api/auth/logout", superJwt))
        using (var logoutRes = await client.SendAsync(logoutReq))
        {
            logoutRes.StatusCode.Should().Be(HttpStatusCode.NoContent);
        }

        using (var checkScope = factory.Services.CreateScope())
        {
            var db = checkScope.ServiceProvider.GetRequiredService<ClinicDbContext>();
            var reloaded = await db.Users.IgnoreQueryFilters().SingleAsync(u => u.Id == seeded.SuperAdminId);
            reloaded.RefreshToken.Should().BeNull();
            reloaded.RefreshTokenExpiryTime.Should().BeNull();
        }

        // 3. Repeated logout stays 204 and keeps RefreshToken null / revoked.
        using (var logoutAgainReq = CreateRequest(HttpMethod.Post, "https://mediqueue-api.runasp.net/api/auth/logout", superJwt))
        using (var logoutAgainRes = await client.SendAsync(logoutAgainReq))
        {
            logoutAgainRes.StatusCode.Should().Be(HttpStatusCode.NoContent);
        }

        // 4. Old refresh token cannot be used after logout.
        using (var refreshReq = CreateRequest(HttpMethod.Post, "https://mediqueue-api.runasp.net/api/auth/refresh-token"))
        {
            refreshReq.Content = JsonContent.Create(new { Token = superJwt, RefreshToken = superRefresh });
            using var refreshRes = await client.SendAsync(refreshReq);
            refreshRes.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            await AssertNoTokensInBodyAsync(refreshRes);
        }
    }

    [Fact]
    public async Task UserRepository_GetByIdForLogoutAsync_ExcludesSoftDeletedUsersAndPreservesGenericGetByIdFiltering()
    {
        await using var factory = new B2WebAppFactory("Production");
        var seeded = await SeedStandardDataAsync(factory);

        using var scope = factory.Services.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<IUnitOfWork>().Users;
        var setter = scope.ServiceProvider.GetRequiredService<ITenantContextSetter>();

        // Clear TenantContext (simulating SuperAdmin logout scope where CurrentTenantId == Guid.Empty).
        setter.Clear();

        // Generic GetByIdAsync remains tenant-filtered (cannot see DevTenantId SuperAdmin when TenantContext is empty).
        var genericLookup = await repo.GetByIdAsync(seeded.SuperAdminId);
        genericLookup.Should().BeNull();

        // Dedicated GetByIdForLogoutAsync finds active SuperAdmin across empty TenantContext.
        var logoutLookup = await repo.GetByIdForLogoutAsync(seeded.SuperAdminId);
        logoutLookup.Should().NotBeNull();
        logoutLookup!.Id.Should().Be(seeded.SuperAdminId);

        // Soft-deleted users are strictly excluded by GetByIdForLogoutAsync.
        var deletedLookup = await repo.GetByIdForLogoutAsync(seeded.DeletedUserId);
        deletedLookup.Should().BeNull();
    }

    [Fact]
    public async Task ClinicUserLogout_RevokesRefreshToken_AndRepeatedLogoutRemainsRevoked()
    {
        await using var factory = new B2WebAppFactory("Production");
        var seeded = await SeedStandardDataAsync(factory);

        using var client = factory.CreateHttpsClient();

        string alphaJwt;
        string alphaRefresh;
        using (var loginReq = CreateRequest(HttpMethod.Post, "https://clinic-alpha.mediqueue.com/api/auth/login"))
        {
            loginReq.Content = JsonContent.Create(new { Email = "alpha.user@clinic.test", Password = "ClinicPassword123!" });
            using var loginRes = await client.SendAsync(loginReq);
            loginRes.StatusCode.Should().Be(HttpStatusCode.OK);

            var data = (await loginRes.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data");
            alphaJwt = data.GetProperty("token").GetString()!;
            alphaRefresh = data.GetProperty("refreshToken").GetString()!;
        }

        using (var logoutReq = CreateRequest(HttpMethod.Post, "https://clinic-alpha.mediqueue.com/api/auth/logout", alphaJwt))
        using (var logoutRes = await client.SendAsync(logoutReq))
        {
            logoutRes.StatusCode.Should().Be(HttpStatusCode.NoContent);
        }

        using (var checkScope = factory.Services.CreateScope())
        {
            var db = checkScope.ServiceProvider.GetRequiredService<ClinicDbContext>();
            var reloaded = await db.Users.IgnoreQueryFilters().SingleAsync(u => u.Id == seeded.AlphaUserId);
            reloaded.RefreshToken.Should().BeNull();
        }

        // Repeated logout remains 204 and refresh token remains invalid.
        using (var logoutAgainReq = CreateRequest(HttpMethod.Post, "https://clinic-alpha.mediqueue.com/api/auth/logout", alphaJwt))
        using (var logoutAgainRes = await client.SendAsync(logoutAgainReq))
        {
            logoutAgainRes.StatusCode.Should().Be(HttpStatusCode.NoContent);
        }

        using (var refreshReq = CreateRequest(HttpMethod.Post, "https://clinic-alpha.mediqueue.com/api/auth/refresh-token"))
        {
            refreshReq.Content = JsonContent.Create(new { Token = alphaJwt, RefreshToken = alphaRefresh });
            using var refreshRes = await client.SendAsync(refreshReq);
            refreshRes.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            await AssertNoTokensInBodyAsync(refreshRes);
        }
    }

    [Fact]
    public async Task DeletedAndSuspendedTenants_BlockLoginRefreshAndPatientLogin_WithZeroTokensIssued()
    {
        await using var factory = new B2WebAppFactory("Production");
        var seeded = await SeedStandardDataAsync(factory);

        using var client = factory.CreateHttpsClient();

        // 1. Deleted tenant user login on shared hosting -> 401, zero tokens.
        using (var delLoginReq = CreateRequest(HttpMethod.Post, "https://mediqueue-api.runasp.net/api/auth/login"))
        {
            delLoginReq.Content = JsonContent.Create(new { Email = "deleted-tenant.user@clinic.test", Password = "ClinicPassword123!" });
            using var delLoginRes = await client.SendAsync(delLoginReq);
            delLoginRes.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            await AssertNoTokensInBodyAsync(delLoginRes);
        }

        // 2. Refresh token issued before tenant soft-deletion cannot be refreshed once tenant is deleted.
        using (var refreshDeletedReq = CreateRequest(HttpMethod.Post, "https://mediqueue-api.runasp.net/api/auth/refresh-token"))
        {
            refreshDeletedReq.Content = JsonContent.Create(new { Token = "expired", RefreshToken = seeded.DeletedTenantRefreshToken });
            using var refreshDeletedRes = await client.SendAsync(refreshDeletedReq);
            refreshDeletedRes.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            await AssertNoTokensInBodyAsync(refreshDeletedRes);
        }

        // 3. Direct PatientLoginCommandHandler rejects suspended & soft-deleted tenants even outside HTTP middleware.
        using var scope = factory.Services.CreateScope();
        var mediator = scope.ServiceProvider.GetRequiredService<MediatR.ISender>();
        var setter = scope.ServiceProvider.GetRequiredService<ITenantContextSetter>();

        foreach (var restrictedTenant in new[] { (TenantSuspendedId, "clinic-suspended", "MRN-SUSP-1"), (TenantDeletedId, "clinic-deleted", "MRN-DEL-1") })
        {
            setter.SetTenant(restrictedTenant.Item1, restrictedTenant.Item2, TenantResolutionSource.ExplicitHost);
            var patientResult = await mediator.Send(new PatientLoginCommand
            {
                MRN = restrictedTenant.Item3,
                DateOfBirth = new DateOnly(1990, 5, 1)
            });

            patientResult.IsSuccess.Should().BeFalse();
        }
    }

    [Fact]
    public async Task PasswordRecovery_EnforcesTenantLifecycleAndHostMatch_WithoutLeakingAccountOrTenantExistence()
    {
        var emailRecorder = new RecordingEmailService();
        await using var factory = new B2WebAppFactory("Production", services =>
        {
            services.RemoveAll<IEmailService>();
            services.AddSingleton<IEmailService>(emailRecorder);
        });
        var seeded = await SeedStandardDataAsync(factory);

        using var client = factory.CreateHttpsClient();

        // 1. Suspended & deleted tenant users calling forgot-password receive 200 OK (no leak),
        //    but NO PasswordResetToken is stored and NO email is sent.
        foreach (var blockedEmail in new[] { "suspended.user@clinic.test", "deleted-tenant.user@clinic.test", "nonexistent@clinic.test" })
        {
            using var forgotReq = CreateRequest(HttpMethod.Post, "https://mediqueue-api.runasp.net/api/auth/forgot-password");
            forgotReq.Content = JsonContent.Create(new { Email = blockedEmail });
            using var forgotRes = await client.SendAsync(forgotReq);
            forgotRes.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        // Cross-subdomain forgot-password (Alpha user on Beta subdomain) also emits zero PINs/emails.
        using (var crossForgotReq = CreateRequest(HttpMethod.Post, "https://clinic-beta.mediqueue.com/api/auth/forgot-password"))
        {
            crossForgotReq.Content = JsonContent.Create(new { Email = "alpha.user@clinic.test" });
            using var crossForgotRes = await client.SendAsync(crossForgotReq);
            crossForgotRes.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        emailRecorder.SentEmails.Should().BeEmpty();

        using (var checkScope = factory.Services.CreateScope())
        {
            var db = checkScope.ServiceProvider.GetRequiredService<ClinicDbContext>();
            var suspUser = await db.Users.IgnoreQueryFilters().SingleAsync(u => u.Id == seeded.SuspendedUserId);
            var delTenantUser = await db.Users.IgnoreQueryFilters().SingleAsync(u => u.Id == seeded.DeletedTenantUserId);
            var alphaUser = await db.Users.IgnoreQueryFilters().SingleAsync(u => u.Id == seeded.AlphaUserId);

            suspUser.PasswordResetToken.Should().BeNull();
            delTenantUser.PasswordResetToken.Should().BeNull();
            alphaUser.PasswordResetToken.Should().BeNull();
        }

        // 2. Suspended tenant holding a pre-existing valid reset token CANNOT reset password.
        using (var resetScope = factory.Services.CreateScope())
        {
            var db = resetScope.ServiceProvider.GetRequiredService<ClinicDbContext>();
            var suspUser = await db.Users.IgnoreQueryFilters().SingleAsync(u => u.Id == seeded.SuspendedUserId);
            suspUser.GeneratePasswordResetToken("654321", TimeSpan.FromHours(1));
            await db.SaveChangesAsync();
        }

        using (var suspResetReq = CreateRequest(HttpMethod.Post, "https://mediqueue-api.runasp.net/api/auth/reset-password"))
        {
            suspResetReq.Content = JsonContent.Create(new
            {
                Email = "suspended.user@clinic.test",
                Token = "654321",
                NewPassword = "NewPassword123!"
            });
            using var suspResetRes = await client.SendAsync(suspResetReq);
            suspResetRes.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }

        // 3. Legitimate active-tenant forgot-password & reset-password succeed cleanly.
        using (var okForgotReq = CreateRequest(HttpMethod.Post, "https://clinic-alpha.mediqueue.com/api/auth/forgot-password"))
        {
            okForgotReq.Content = JsonContent.Create(new { Email = "alpha.user@clinic.test" });
            using var okForgotRes = await client.SendAsync(okForgotReq);
            okForgotRes.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        emailRecorder.SentEmails.Should().ContainSingle(e => e.To == "alpha.user@clinic.test");

        string issuedPin;
        using (var pinScope = factory.Services.CreateScope())
        {
            var db = pinScope.ServiceProvider.GetRequiredService<ClinicDbContext>();
            var alphaUser = await db.Users.IgnoreQueryFilters().SingleAsync(u => u.Id == seeded.AlphaUserId);
            alphaUser.PasswordResetToken.Should().NotBeNullOrWhiteSpace();
            issuedPin = alphaUser.PasswordResetToken!;
        }

        // Cross-subdomain reset-password is rejected even with the valid PIN.
        using (var crossResetReq = CreateRequest(HttpMethod.Post, "https://clinic-beta.mediqueue.com/api/auth/reset-password"))
        {
            crossResetReq.Content = JsonContent.Create(new
            {
                Email = "alpha.user@clinic.test",
                Token = issuedPin,
                NewPassword = "EvilPassword123!"
            });
            using var crossResetRes = await client.SendAsync(crossResetReq);
            crossResetRes.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }

        // Same-tenant reset-password succeeds and updates password.
        using (var okResetReq = CreateRequest(HttpMethod.Post, "https://clinic-alpha.mediqueue.com/api/auth/reset-password"))
        {
            okResetReq.Content = JsonContent.Create(new
            {
                Email = "alpha.user@clinic.test",
                Token = issuedPin,
                NewPassword = "UpdatedClinicPassword123!"
            });
            using var okResetRes = await client.SendAsync(okResetReq);
            okResetRes.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        using (var loginNewReq = CreateRequest(HttpMethod.Post, "https://clinic-alpha.mediqueue.com/api/auth/login"))
        {
            loginNewReq.Content = JsonContent.Create(new { Email = "alpha.user@clinic.test", Password = "UpdatedClinicPassword123!" });
            using var loginNewRes = await client.SendAsync(loginNewReq);
            loginNewRes.StatusCode.Should().Be(HttpStatusCode.OK);
        }
    }

    [Fact]
    public async Task GlobalExceptionMiddleware_InProduction_DoesNotExposeRawExceptionMessages()
    {
        const string sensitiveMessage = "NpgsqlException: password authentication failed for server=prod-db.internal;secret=topsecret";

        var prodMiddleware = new GlobalExceptionMiddleware(
            _ => throw new InvalidOperationException(sensitiveMessage),
            NullLogger<GlobalExceptionMiddleware>.Instance,
            new StubHostEnvironment(Environments.Production));

        var prodContext = new DefaultHttpContext();
        prodContext.Response.Body = new System.IO.MemoryStream();

        await prodMiddleware.InvokeAsync(prodContext);

        prodContext.Response.StatusCode.Should().Be(StatusCodes.Status500InternalServerError);
        prodContext.Response.Body.Position = 0;
        var prodBody = await new System.IO.StreamReader(prodContext.Response.Body).ReadToEndAsync();
        prodBody.Should().NotContain(sensitiveMessage);
        prodBody.Should().NotContain("prod-db.internal");
        prodBody.Should().NotContain("topsecret");

        var prodJson = JsonDocument.Parse(prodBody).RootElement;
        prodJson.GetProperty("isSuccess").GetBoolean().Should().BeFalse();
        prodJson.GetProperty("message").GetString().Should().Be("An unexpected error occurred");
        prodJson.GetProperty("errors").EnumerateArray().Select(e => e.GetString())
            .Should().NotContain(e => e != null && e.Contains("prod-db.internal", StringComparison.OrdinalIgnoreCase));

        // Development preserves diagnostics for local debugging.
        var devMiddleware = new GlobalExceptionMiddleware(
            _ => throw new InvalidOperationException(sensitiveMessage),
            NullLogger<GlobalExceptionMiddleware>.Instance,
            new StubHostEnvironment(Environments.Development));

        var devContext = new DefaultHttpContext();
        devContext.Response.Body = new System.IO.MemoryStream();

        await devMiddleware.InvokeAsync(devContext);

        devContext.Response.StatusCode.Should().Be(StatusCodes.Status500InternalServerError);
        devContext.Response.Body.Position = 0;
        var devBody = await new System.IO.StreamReader(devContext.Response.Body).ReadToEndAsync();
        devBody.Should().Contain(sensitiveMessage);
    }

    // ══════════════════════════════════════════════════════════════════════════
    // Helpers & Test Infrastructure
    // ══════════════════════════════════════════════════════════════════════════

    private static HttpRequestMessage CreateRequest(HttpMethod method, string url, string? bearerToken = null)
    {
        var req = new HttpRequestMessage(method, url);
        if (!string.IsNullOrEmpty(bearerToken))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        }
        return req;
    }

    private static async Task AssertNoTokensInBodyAsync(HttpResponseMessage response)
    {
        var raw = await response.Content.ReadAsStringAsync();
        if (string.IsNullOrWhiteSpace(raw))
            return;

        var json = JsonDocument.Parse(raw).RootElement;
        if (json.TryGetProperty("data", out var data))
        {
            data.ValueKind.Should().Be(JsonValueKind.Null);
        }
        raw.Should().NotContain("refreshToken");
    }

    private sealed record SeededIds(
        Guid SuperAdminId,
        Guid AlphaUserId,
        Guid SuspendedUserId,
        Guid DeletedTenantUserId,
        Guid DeletedUserId,
        string DeletedTenantRefreshToken);

    private static async Task<SeededIds> SeedStandardDataAsync(B2WebAppFactory factory)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ClinicDbContext>();
        var hasher = scope.ServiceProvider.GetRequiredService<IPasswordHasher<AppUser>>();

        if (!await db.Tenants.IgnoreQueryFilters().AnyAsync(t => t.Id == DevTenantId))
        {
            var dev = Tenant.Create("Dev Clinic", "dev", "dev@mediqueue.test", TenantPlan.Enterprise, 365);
            SetId(dev, DevTenantId);
            db.Tenants.Add(dev);
        }

        var alpha = Tenant.Create("Alpha Clinic", "clinic-alpha", "alpha@mediqueue.test", TenantPlan.Pro, 30);
        SetId(alpha, TenantAlphaId);

        var beta = Tenant.Create("Beta Clinic", "clinic-beta", "beta@mediqueue.test", TenantPlan.Pro, 30);
        SetId(beta, TenantBetaId);

        var suspended = Tenant.Create("Suspended Clinic", "clinic-suspended", "suspended@mediqueue.test", TenantPlan.Basic, 30);
        SetId(suspended, TenantSuspendedId);
        suspended.Suspend();

        var deletedTenant = Tenant.Create("Deleted Clinic", "clinic-deleted", "deleted@mediqueue.test", TenantPlan.Basic, 30);
        SetId(deletedTenant, TenantDeletedId);
        deletedTenant.SoftDelete();

        db.Tenants.AddRange(alpha, beta, suspended, deletedTenant);

        var superUser = AppUser.Create("superadmin-b2", "superadmin@platform.test", "Super", "Admin", "01000000000", string.Empty, UserRole.SuperAdmin);
        superUser.SetPasswordHash(hasher.HashPassword(superUser, "SuperPassword123!"));
        superUser.TenantId = DevTenantId; // Matches DataSeeder legacy SuperAdmin assignment

        var alphaUser = AppUser.Create("alpha-b2", "alpha.user@clinic.test", "Alpha", "User", "01011111111", string.Empty, UserRole.Admin);
        alphaUser.SetPasswordHash(hasher.HashPassword(alphaUser, "ClinicPassword123!"));
        alphaUser.TenantId = TenantAlphaId;

        var suspUser = AppUser.Create("susp-b2", "suspended.user@clinic.test", "Susp", "User", "01022222222", string.Empty, UserRole.Admin);
        suspUser.SetPasswordHash(hasher.HashPassword(suspUser, "ClinicPassword123!"));
        suspUser.TenantId = TenantSuspendedId;

        const string deletedTenantRefreshToken = "deleted-tenant-refresh-token-value";
        var delTenantUser = AppUser.Create("deltenant-b2", "deleted-tenant.user@clinic.test", "Del", "TenantUser", "01033333333", string.Empty, UserRole.Admin);
        delTenantUser.SetPasswordHash(hasher.HashPassword(delTenantUser, "ClinicPassword123!"));
        delTenantUser.TenantId = TenantDeletedId;
        delTenantUser.UpdateRefreshToken(deletedTenantRefreshToken, DateTime.UtcNow.AddDays(7));

        var deletedUser = AppUser.Create("deleted-b2", "deleted.user@clinic.test", "Del", "User", "01044444444", string.Empty, UserRole.Admin);
        deletedUser.SetPasswordHash(hasher.HashPassword(deletedUser, "ClinicPassword123!"));
        deletedUser.TenantId = TenantAlphaId;
        deletedUser.SoftDelete();

        db.Users.AddRange(superUser, alphaUser, suspUser, delTenantUser, deletedUser);

        var suspPatient = Patient.Register(
            new PersonName("Susp", "Patient"),
            new DateOnly(1990, 5, 1),
            Gender.Male,
            BloodType.OPos,
            "29005011234567",
            new ContactInfo("01055555555", "susp.patient@clinic.test"),
            new Address("St", "City", "Gov"),
            MaritalStatus.Single);
        typeof(Patient).GetProperty("MedicalRecordNumber")!.SetValue(suspPatient, "MRN-SUSP-1");
        suspPatient.TenantId = TenantSuspendedId;

        var delPatient = Patient.Register(
            new PersonName("Del", "Patient"),
            new DateOnly(1990, 5, 1),
            Gender.Male,
            BloodType.OPos,
            "29005019876543",
            new ContactInfo("01066666666", "del.patient@clinic.test"),
            new Address("St", "City", "Gov"),
            MaritalStatus.Single);
        typeof(Patient).GetProperty("MedicalRecordNumber")!.SetValue(delPatient, "MRN-DEL-1");
        delPatient.TenantId = TenantDeletedId;

        db.Patients.AddRange(suspPatient, delPatient);
        await db.SaveChangesAsync();

        return new SeededIds(
            superUser.Id,
            alphaUser.Id,
            suspUser.Id,
            delTenantUser.Id,
            deletedUser.Id,
            deletedTenantRefreshToken);
    }

    private static void SetId(Tenant entity, Guid id)
    {
        typeof(Tenant).BaseType!
            .GetProperty("Id", BindingFlags.Public | BindingFlags.Instance)!
            .SetValue(entity, id);
    }

    private sealed class RecordingEmailService : IEmailService
    {
        public ConcurrentBag<(string To, string Subject, string Body)> SentEmails { get; } = [];

        public Task SendPrescriptionAsync(string patientEmail, string prescriptionDetails) => Task.CompletedTask;
        public Task SendVisitSummaryAsync(string patientEmail, string visitSummary) => Task.CompletedTask;
        public Task SendVerificationEmailAsync(string email, string userId, string verificationToken) => Task.CompletedTask;

        public Task SendEmailAsync(string to, string subject, string body)
        {
            SentEmails.Add((to, subject, body));
            return Task.CompletedTask;
        }
    }

    private sealed class StubHostEnvironment : IHostEnvironment
    {
        public StubHostEnvironment(string environmentName) => EnvironmentName = environmentName;
        public string EnvironmentName { get; set; }
        public string ApplicationName { get; set; } = "MediQueue.API";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;
    }

    private sealed class B2WebAppFactory : WebApplicationFactory<Program>
    {
        private readonly string _environmentName;
        private readonly string _dbName = $"MediQueueB2_{Guid.NewGuid():N}";
        private readonly Action<IServiceCollection>? _configureOverrides;

        public B2WebAppFactory(string environmentName, Action<IServiceCollection>? configureOverrides = null)
        {
            _environmentName = environmentName;
            _configureOverrides = configureOverrides;
        }

        public HttpClient CreateHttpsClient()
            => CreateClient(new WebApplicationFactoryClientOptions
            {
                BaseAddress = new Uri("https://localhost"),
                AllowAutoRedirect = false
            });

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment(_environmentName);

            builder.UseSetting("JwtSettings:SecretKey", TestJwtSecret);
            builder.UseSetting("JwtSettings:Issuer", TestJwtIssuer);
            builder.UseSetting("JwtSettings:Audience", TestJwtAudience);
            builder.UseSetting("JwtSettings:ExpiryMinutes", "60");
            builder.UseSetting("ConnectionStrings:DefaultConnection", "Server=(localdb)\\mssqllocaldb;Database=MediQueueB2Test;Trusted_Connection=true;");
            builder.UseSetting("ConnectionStrings:Redis", "");
            builder.UseSetting("AzureStorage:ConnectionString", "");
            builder.UseSetting("SeedingSettings:EnableSeeding", "false");
            builder.UseSetting("RateLimiting:ForgotPasswordPolicy:PermitLimit", "100");
            builder.UseSetting("Hangfire:DashboardUsername", "b2-test-hf-user");
            builder.UseSetting("Hangfire:DashboardPassword", "b2-test-hf-pass-!99");

            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["JwtSettings:SecretKey"] = TestJwtSecret,
                    ["JwtSettings:Issuer"] = TestJwtIssuer,
                    ["JwtSettings:Audience"] = TestJwtAudience,
                    ["JwtSettings:ExpiryMinutes"] = "60",
                    ["ConnectionStrings:DefaultConnection"] = "Server=(localdb)\\mssqllocaldb;Database=MediQueueB2Test;Trusted_Connection=true;",
                    ["ConnectionStrings:Redis"] = "",
                    ["AzureStorage:ConnectionString"] = "",
                    ["SeedingSettings:EnableSeeding"] = "false",
                    ["RateLimiting:ForgotPasswordPolicy:PermitLimit"] = "100",
                    ["Hangfire:DashboardUsername"] = "b2-test-hf-user",
                    ["Hangfire:DashboardPassword"] = "b2-test-hf-pass-!99"
                });
            });

            builder.ConfigureServices(services =>
            {
                var descriptor = services.SingleOrDefault(
                    d => d.ServiceType == typeof(DbContextOptions<ClinicDbContext>));
                if (descriptor != null)
                    services.Remove(descriptor);

                services.RemoveAll<JobStorage>();
                services.RemoveAll<IGlobalConfiguration>();
                foreach (var h in services.Where(d =>
                             d.ServiceType == typeof(IHostedService)
                             && (d.ImplementationType?.Name.Contains("BackgroundJobServer") ?? false)).ToList())
                    services.Remove(h);

                var testStorage = new IsolatedJobStorage();
                services.AddSingleton<JobStorage>(testStorage);
                services.AddSingleton<IGlobalConfiguration>(_ => GlobalConfiguration.Configuration);
                GlobalConfiguration.Configuration.UseStorage(testStorage);

                foreach (var d in services.Where(d =>
                             d.ServiceType.IsGenericType
                             && d.ServiceType.Name.StartsWith("IDbContextOptionsConfiguration")
                             && d.ServiceType.GenericTypeArguments[0] == typeof(ClinicDbContext)).ToList())
                    services.Remove(d);

                services.AddDbContext<ClinicDbContext>(options =>
                {
                    options.UseInMemoryDatabase(_dbName);
                });

                _configureOverrides?.Invoke(services);
            });
        }

        private sealed class IsolatedJobStorage : JobStorage
        {
            public override IMonitoringApi GetMonitoringApi() => throw new NotSupportedException();
            public override IStorageConnection GetConnection() => throw new NotSupportedException();
        }
    }
}

