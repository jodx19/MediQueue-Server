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
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IdentityModel.Tokens;
using MediQueue.API.Middleware;
using MediQueue.API.Services;
using MediQueue.Application.Common.Caching;
using MediQueue.Application.Interfaces;
using MediQueue.Application.Tenants.Commands;
using MediQueue.Domain.Entities;
using MediQueue.Domain.Enums;
using MediQueue.Domain.Interfaces;
using MediQueue.Domain.ValueObjects;
using MediQueue.Infrastructure.Persistence.Context;
using MediQueue.Infrastructure.Services;
using Xunit;

namespace MediQueue.IntegrationTests.Middleware;

public class TenantMiddlewareSecurityTests
{
    private const string TestJwtSecret = "TestSuperSecretKeyThatIsLongEnoughForHmacSha256!";
    private const string TestJwtIssuer = "MediQueueSecurityTest";
    private const string TestJwtAudience = "MediQueueSecurityTestClient";

    private static readonly Guid DevTenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly Guid TenantAlphaId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private static readonly Guid TenantBetaId = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
    private static readonly Guid TenantGraceId = Guid.Parse("cccccccc-cccc-cccc-cccc-cccccccccccc");
    private static readonly Guid TenantExpiredId = Guid.Parse("dddddddd-dddd-dddd-dddd-dddddddddddd");
    private static readonly Guid TenantSuspendedId = Guid.Parse("eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee");

    // ── 1 & 2. Trusted host + matching vs. mismatched JWT ────────────────────

    [Fact]
    public async Task TrustedHost_WithMatchingJwt_AllowsAccessAndSynchronizesTenantContext()
    {
        await using var factory = new SecurityWebAppFactory("Production");
        await SeedStandardTenantsAsync(factory);

        using var client = factory.CreateHttpsClient();
        var token = GenerateJwt(TenantAlphaId, "Admin", "alpha-admin@clinic.test");

        using var request = CreateRequest(HttpMethod.Get, "https://clinic-alpha.mediqueue.com/api/auth/me", token);
        using var response = await client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("isSuccess").GetBoolean().Should().BeTrue();
        body.GetProperty("data").GetProperty("tenantId").GetGuid().Should().Be(TenantAlphaId);
    }

    [Fact]
    public async Task TrustedHost_WithMismatchedJwt_RejectsWith403AndDoesNotOverwriteTenantContext()
    {
        await using var factory = new SecurityWebAppFactory("Production");
        await SeedStandardTenantsAsync(factory);

        using var client = factory.CreateHttpsClient();
        var betaToken = GenerateJwt(TenantBetaId, "Admin", "beta-admin@clinic.test");

        using var request = CreateRequest(HttpMethod.Get, "https://clinic-alpha.mediqueue.com/api/appointments?page=1&size=10", betaToken);
        using var response = await client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        await AssertSanitizedApiFailureAsync(response, "clinic-alpha", "clinic-beta", TenantAlphaId.ToString(), TenantBetaId.ToString());

        // Also prove directly at unit level that TenantContext is cleared and NOT overwritten with TenantBetaId on mismatch.
        using var scope = factory.Services.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<ITenantRepository>();
        var tenantCtx = new TenantContext();
        tenantCtx.SetTenant(TenantAlphaId, "clinic-alpha", TenantResolutionSource.ExplicitHost);

        var downstreamCalled = false;
        var middleware = new TenantAccessMiddleware(_ =>
        {
            downstreamCalled = true;
            return Task.CompletedTask;
        }, NullLogger<TenantAccessMiddleware>.Instance);

        var httpContext = new DefaultHttpContext();
        httpContext.Request.Method = "GET";
        httpContext.Request.Path = "/api/appointments";
        httpContext.User = CreatePrincipal(TenantBetaId, "Admin");

        await middleware.InvokeAsync(httpContext, tenantCtx, tenantCtx, repo, TimeProvider.System);

        downstreamCalled.Should().BeFalse();
        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        tenantCtx.TenantId.Should().Be(Guid.Empty);
        tenantCtx.Source.Should().Be(TenantResolutionSource.Unresolved);
    }

    // ── 3. Shared-hosting domains (.runasp.net / .databaseasp.net) ───────────

    [Theory]
    [InlineData("mediqueue-api.runasp.net")]
    [InlineData("mediqueue-prod.databaseasp.net")]
    public async Task SharedHostingDomain_InProduction_ResolvesFromValidatedJwtAndFailsClosedForAnonymousClinicRoutes(string sharedHost)
    {
        await using var factory = new SecurityWebAppFactory("Production");
        await SeedStandardTenantsAsync(factory);

        using var client = factory.CreateHttpsClient();
        var betaToken = GenerateJwt(TenantBetaId, "Admin", "beta-admin@clinic.test");

        // Authenticated request resolves strictly to TenantBeta (never 404 "mediqueue-api" and never Tenant #1 / dev).
        using var authReq = CreateRequest(HttpMethod.Get, $"https://{sharedHost}/api/auth/me", betaToken);
        using var authRes = await client.SendAsync(authReq);

        authRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var authBody = await authRes.Content.ReadFromJsonAsync<JsonElement>();
        authBody.GetProperty("data").GetProperty("tenantId").GetGuid().Should().Be(TenantBetaId);

        // Anonymous clinic-scoped routes fail closed with 400 (even if attacker sends X-Subdomain).
        foreach (var anonPath in new[] { "/api/auth/register", "/api/patients/self-register", "/api/auth/verify-email" })
        {
            using var anonReq = CreateRequest(HttpMethod.Post, $"https://{sharedHost}{anonPath}");
            anonReq.Headers.Add("X-Subdomain", "clinic-alpha");
            anonReq.Content = JsonContent.Create(new { });
            using var anonRes = await client.SendAsync(anonReq);

            anonRes.StatusCode.Should().Be(HttpStatusCode.BadRequest, $"anonymous clinic route {anonPath} must fail closed on {sharedHost}");
            await AssertSanitizedApiFailureAsync(anonRes, "clinic-alpha", sharedHost);
        }

        // Patient login on shared hosting NEVER trusts X-Subdomain header: without a valid
        // body ClinicSubdomain it must fail closed (401/422, never 200).
        using (var plReq = CreateRequest(HttpMethod.Post, $"https://{sharedHost}/api/auth/patient-login"))
        {
            plReq.Headers.Add("X-Subdomain", "clinic-alpha");
            plReq.Content = JsonContent.Create(new { MRN = "MRN-001", DateOfBirth = "1990-01-01" });
            using var plRes = await client.SendAsync(plReq);

            plRes.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            await AssertSanitizedApiFailureAsync(plRes, "clinic-alpha", sharedHost);
        }
    }

    // ── 4. Unknown / deleted / malformed JWT TenantId ────────────────────────

    [Fact]
    public async Task AuthenticatedRequest_WithUnknownOrMalformedJwtTenantId_FailsClosedWith403()
    {
        await using var factory = new SecurityWebAppFactory("Production");
        await SeedStandardTenantsAsync(factory);

        using var client = factory.CreateHttpsClient();

        // Unknown / deleted TenantId
        var unknownTenantId = Guid.Parse("99999999-9999-9999-9999-999999999999");
        var unknownToken = GenerateJwt(unknownTenantId, "Admin", "ghost@clinic.test");
        using var unknownReq = CreateRequest(HttpMethod.Get, "https://mediqueue-api.runasp.net/api/appointments", unknownToken);
        using var unknownRes = await client.SendAsync(unknownReq);
        unknownRes.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        await AssertSanitizedApiFailureAsync(unknownRes, unknownTenantId.ToString());

        // Malformed non-GUID TenantId claim
        var malformedToken = GenerateJwtWithRawTenantClaim("not-a-valid-guid", "Admin");
        using var malformedReq = CreateRequest(HttpMethod.Get, "https://mediqueue-api.runasp.net/api/appointments", malformedToken);
        using var malformedRes = await client.SendAsync(malformedReq);
        malformedRes.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // Missing TenantId claim on shared hosting for non-SuperAdmin
        var claimlessToken = GenerateJwtWithRawTenantClaim(null, "Admin");
        using var claimlessReq = CreateRequest(HttpMethod.Get, "https://mediqueue-api.runasp.net/api/appointments", claimlessToken);
        using var claimlessRes = await client.SendAsync(claimlessReq);
        claimlessRes.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    // ── 5, 6 & 7. Suspended, Grace Period, Expired & Cache Hit/Miss ──────────

    [Fact]
    public async Task LifecycleEnforcement_GraceAllowed_SuspendedAndExpiredReturnStandardized402_AcrossCacheMissAndCacheHit()
    {
        await using var factory = new SecurityWebAppFactory("Production");
        await SeedStandardTenantsAsync(factory);

        using var client = factory.CreateHttpsClient();

        // 1. Expired 1 day ago (inside 3-day grace period, IsActive = true) -> 200 OK (miss & hit)
        var graceToken = GenerateJwt(TenantGraceId, "Admin", "grace@clinic.test");
        for (var i = 0; i < 2; i++)
        {
            using var graceReq = CreateRequest(HttpMethod.Get, "https://clinic-grace.mediqueue.com/api/auth/me", graceToken);
            using var graceRes = await client.SendAsync(graceReq);
            graceRes.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        // 2. Expired 5 days ago (past 3-day grace period) -> standardized 402 on BOTH host path & shared-host JWT path (miss & hit)
        var expiredToken = GenerateJwt(TenantExpiredId, "Admin", "expired@clinic.test");
        for (var i = 0; i < 2; i++)
        {
            using var hostReq = CreateRequest(HttpMethod.Get, "https://clinic-expired.mediqueue.com/api/auth/me", expiredToken);
            using var hostRes = await client.SendAsync(hostReq);
            hostRes.StatusCode.Should().Be(HttpStatusCode.PaymentRequired);
            var hostErr = await AssertSanitizedApiFailureAsync(hostRes, "clinic-expired", TenantExpiredId.ToString());

            using var jwtReq = CreateRequest(HttpMethod.Get, "https://mediqueue-api.runasp.net/api/auth/me", expiredToken);
            using var jwtRes = await client.SendAsync(jwtReq);
            jwtRes.StatusCode.Should().Be(HttpStatusCode.PaymentRequired);
            var jwtErr = await AssertSanitizedApiFailureAsync(jwtRes, "clinic-expired", TenantExpiredId.ToString());

            hostErr.Should().Be(jwtErr, "host-based and JWT-based 402 payloads must be identical across miss and hit");
        }

        // 3. Suspended tenant holding an old valid JWT -> 402 on own host & shared host (including GET /api/auth/me),
        //    403 on another clinic's host, and 204 on POST /api/auth/logout (403 on mismatched host logout).
        var suspToken = GenerateJwt(TenantSuspendedId, "Admin", "susp@clinic.test");
        for (var i = 0; i < 2; i++)
        {
            using var ownMeReq = CreateRequest(HttpMethod.Get, "https://clinic-suspended.mediqueue.com/api/auth/me", suspToken);
            using var ownMeRes = await client.SendAsync(ownMeReq);
            ownMeRes.StatusCode.Should().Be(HttpStatusCode.PaymentRequired);

            using var sharedApptReq = CreateRequest(HttpMethod.Get, "https://mediqueue-api.runasp.net/api/appointments", suspToken);
            using var sharedApptRes = await client.SendAsync(sharedApptReq);
            sharedApptRes.StatusCode.Should().Be(HttpStatusCode.PaymentRequired);
        }

        using var crossHostReq = CreateRequest(HttpMethod.Get, "https://clinic-alpha.mediqueue.com/api/appointments", suspToken);
        using var crossHostRes = await client.SendAsync(crossHostReq);
        crossHostRes.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        using var crossLogoutReq = CreateRequest(HttpMethod.Post, "https://clinic-alpha.mediqueue.com/api/auth/logout", suspToken);
        using var crossLogoutRes = await client.SendAsync(crossLogoutReq);
        crossLogoutRes.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        using var ownLogoutReq = CreateRequest(HttpMethod.Post, "https://clinic-suspended.mediqueue.com/api/auth/logout", suspToken);
        using var ownLogoutRes = await client.SendAsync(ownLogoutReq);
        ownLogoutRes.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    // ── 8. Cache-Independent Lifecycle Enforcement (Design A) ────────────────

    [Fact]
    public async Task SuspendAndActivate_ImmediatelyEnforcesLifecycleChanges_WithoutInvokingCache()
    {
        var recordingCache = new RecordingCacheDecorator();
        await using var factory = new SecurityWebAppFactory("Production", services =>
        {
            services.RemoveAll<ICacheService>();
            services.AddSingleton<ICacheService>(recordingCache);
        });
        await SeedStandardTenantsAsync(factory);

        using var client = factory.CreateHttpsClient();
        var alphaToken = GenerateJwt(TenantAlphaId, "Admin", "alpha-admin@clinic.test");
        var superAdminToken = GenerateSuperAdminJwt();

        // 1. Active clinic succeeds on host and shared-host JWT paths without touching ICacheService.
        using (var warmReq = CreateRequest(HttpMethod.Get, "https://clinic-alpha.mediqueue.com/api/auth/me", alphaToken))
        using (var warmRes = await client.SendAsync(warmReq))
        {
            warmRes.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        recordingCache.SwallowDeletes = true;

        // 2. Suspend TenantAlpha via SuperAdmin platform endpoint -> immediate DB-authoritative 402, zero cache calls.
        using (var suspendReq = CreateRequest(HttpMethod.Put, $"https://mediqueue-api.runasp.net/api/tenants/{TenantAlphaId}/suspend", superAdminToken))
        using (var suspendRes = await client.SendAsync(suspendReq))
        {
            suspendRes.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        recordingCache.Operations.Should().BeEmpty("Design A tenant auth/lifecycle must not read, write, or invalidate ICacheService");

        using (var afterSuspHostReq = CreateRequest(HttpMethod.Get, "https://clinic-alpha.mediqueue.com/api/auth/me", alphaToken))
        using (var afterSuspHostRes = await client.SendAsync(afterSuspHostReq))
        {
            afterSuspHostRes.StatusCode.Should().Be(HttpStatusCode.PaymentRequired);
        }

        using (var afterSuspJwtReq = CreateRequest(HttpMethod.Get, "https://mediqueue-api.runasp.net/api/appointments", alphaToken))
        using (var afterSuspJwtRes = await client.SendAsync(afterSuspJwtReq))
        {
            afterSuspJwtRes.StatusCode.Should().Be(HttpStatusCode.PaymentRequired);
        }

        // 3. Reactivate TenantAlpha -> immediate 200 OK, still zero cache operations.
        using (var activateReq = CreateRequest(HttpMethod.Put, $"https://mediqueue-api.runasp.net/api/tenants/{TenantAlphaId}/activate", superAdminToken))
        using (var activateRes = await client.SendAsync(activateReq))
        {
            activateRes.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        using (var afterActReq = CreateRequest(HttpMethod.Get, "https://clinic-alpha.mediqueue.com/api/auth/me", alphaToken))
        using (var afterActRes = await client.SendAsync(afterActReq))
        {
            afterActRes.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        recordingCache.Operations.Should().BeEmpty();
    }

    [Fact]
    public async Task TotalCacheOutage_DoesNotAffectAuthoritativeDatabaseTenantLifecycleEnforcement()
    {
        var faultCache = new FaultInjectableCacheDecorator
        {
            ThrowOnAllOperations = true
        };
        await using var factory = new SecurityWebAppFactory("Production", services =>
        {
            services.RemoveAll<ICacheService>();
            services.AddSingleton<ICacheService>(faultCache);
        });
        await SeedStandardTenantsAsync(factory);

        using var client = factory.CreateHttpsClient();
        var alphaToken = GenerateJwt(TenantAlphaId, "Admin", "alpha-admin@clinic.test");
        var betaToken = GenerateJwt(TenantBetaId, "Admin", "beta-admin@clinic.test");
        var superAdminToken = GenerateSuperAdminJwt();

        // 1. Active clinic succeeds even during a total Redis/cache outage.
        using (var activeReq = CreateRequest(HttpMethod.Get, "https://clinic-alpha.mediqueue.com/api/auth/me", alphaToken))
        using (var activeRes = await client.SendAsync(activeReq))
        {
            activeRes.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        // 2. Suspend TenantAlpha during total cache outage -> succeeds and immediately enforces 402.
        using (var suspendReq = CreateRequest(HttpMethod.Put, $"https://mediqueue-api.runasp.net/api/tenants/{TenantAlphaId}/suspend", superAdminToken))
        using (var suspendRes = await client.SendAsync(suspendReq))
        {
            suspendRes.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        using (var postSuspHostReq = CreateRequest(HttpMethod.Get, "https://clinic-alpha.mediqueue.com/api/auth/me", alphaToken))
        using (var postSuspHostRes = await client.SendAsync(postSuspHostReq))
        {
            postSuspHostRes.StatusCode.Should().Be(HttpStatusCode.PaymentRequired);
        }

        using (var postSuspJwtReq = CreateRequest(HttpMethod.Get, "https://mediqueue-api.runasp.net/api/appointments", alphaToken))
        using (var postSuspJwtRes = await client.SendAsync(postSuspJwtReq))
        {
            postSuspJwtRes.StatusCode.Should().Be(HttpStatusCode.PaymentRequired);
        }

        using (var activeBetaReq = CreateRequest(HttpMethod.Get, "https://clinic-beta.mediqueue.com/api/auth/me", betaToken))
        using (var activeBetaRes = await client.SendAsync(activeBetaReq))
        {
            activeBetaRes.StatusCode.Should().Be(HttpStatusCode.OK);
        }
    }

    // ── 9. SuperAdmin Policy: No Lockout on Platform + No Clinic Data Access ─

    [Fact]
    public async Task SuperAdmin_SurvivesDevTenantSuspensionOnPlatformRoutes_EmitsNoClinicClaims_AndCannotReadClinicData()
    {
        await using var factory = new SecurityWebAppFactory("Production");
        await SeedStandardTenantsAsync(factory);

        // Seed a SuperAdmin user whose DB row still carries legacy DevTenantId (matching DataSeeder),
        // plus a Doctor in TenantBeta to verify SuperAdmin cannot read Clinic Beta's data.
        await SeedUserAndClinicBetaDoctorAsync(factory);

        using var client = factory.CreateHttpsClient();

        // 1. Suspend DevTenantId using a validated SuperAdmin token.
        var initialSuperToken = GenerateSuperAdminJwt();
        using (var suspDevReq = CreateRequest(HttpMethod.Put, $"https://mediqueue-api.runasp.net/api/tenants/{DevTenantId}/suspend", initialSuperToken))
        using (var suspDevRes = await client.SendAsync(suspDevReq))
        {
            suspDevRes.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        // 2. SuperAdmin can still log in on shared hosting while DevTenantId is suspended,
        //    and the issued JWT MUST NOT contain a clinic TenantId or misleading "dev" Subdomain claim.
        string loggedInSuperToken;
        using (var loginReq = CreateRequest(HttpMethod.Post, "https://mediqueue-api.runasp.net/api/auth/login"))
        {
            loginReq.Content = JsonContent.Create(new { Email = "superadmin@platform.test", Password = "SuperPassword123!" });
            using var loginRes = await client.SendAsync(loginReq);
            loginRes.StatusCode.Should().Be(HttpStatusCode.OK);

            var loginEnvelope = await loginRes.Content.ReadFromJsonAsync<JsonElement>();
            loggedInSuperToken = loginEnvelope.GetProperty("data").GetProperty("token").GetString()!;
            loggedInSuperToken.Should().NotBeNullOrWhiteSpace();
        }

        var parsedJwt = new JwtSecurityTokenHandler().ReadJwtToken(loggedInSuperToken);
        parsedJwt.Claims.Should().NotContain(c => c.Type == "TenantId" || c.Type == "tenantId");
        parsedJwt.Claims.Should().NotContain(c => c.Type == "Subdomain");

        // 3. SuperAdmin platform endpoints succeed while DevTenantId is suspended.
        using (var listReq = CreateRequest(HttpMethod.Get, "https://mediqueue-api.runasp.net/api/tenants", loggedInSuperToken))
        using (var listRes = await client.SendAsync(listReq))
        {
            listRes.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        // 4. SuperAdmin CANNOT read Clinic Beta's doctors, patients, appointments, or /api/auth/me
        //    — neither via shared hosting nor via Clinic Beta's subdomain, nor even with a legacy token carrying DevTenantId!
        foreach (var clinicUrl in new[]
                 {
                     "https://mediqueue-api.runasp.net/api/doctors",
                     "https://clinic-beta.mediqueue.com/api/doctors",
                     "https://clinic-beta.mediqueue.com/api/patients",
                     "https://clinic-beta.mediqueue.com/api/appointments",
                     "https://mediqueue-api.runasp.net/api/auth/me"
                 })
        {
            using var forbiddenReq = CreateRequest(HttpMethod.Get, clinicUrl, loggedInSuperToken);
            using var forbiddenRes = await client.SendAsync(forbiddenReq);
            forbiddenRes.StatusCode.Should().Be(HttpStatusCode.Forbidden, $"SuperAdmin must not implicitly access clinic route {clinicUrl}");
        }

        var legacySuperTokenWithDevTenant = GenerateJwt(DevTenantId, "SuperAdmin", "superadmin@platform.test");
        using (var legacyCrossClinicReq = CreateRequest(HttpMethod.Get, "https://clinic-beta.mediqueue.com/api/doctors", legacySuperTokenWithDevTenant))
        using (var legacyCrossClinicRes = await client.SendAsync(legacyCrossClinicReq))
        {
            legacyCrossClinicRes.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }

        // 5. Spoofed client headers cannot grant SuperAdmin privileges to an Admin or anonymous caller.
        var alphaAdminToken = GenerateJwt(TenantAlphaId, "Admin", "alpha-admin@clinic.test");
        using (var spoofReq = CreateRequest(HttpMethod.Get, "https://mediqueue-api.runasp.net/api/tenants", alphaAdminToken))
        {
            spoofReq.Headers.Add("X-Role", "SuperAdmin");
            spoofReq.Headers.Add("X-SuperAdmin", "true");
            using var spoofRes = await client.SendAsync(spoofReq);
            spoofRes.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
    }

    // ── 10. Login & Refresh Tenant Discovery + Zero Token Issuance on Denial ─

    [Fact]
    public async Task LoginAndRefresh_DiscoverAuthoritativeTenantOnSharedHosting_AndIssueZeroTokensForSuspendedMismatchedOrDeletedUsers()
    {
        await using var factory = new SecurityWebAppFactory("Production");
        await SeedStandardTenantsAsync(factory);
        await SeedAuthTestUsersAsync(factory);

        using var client = factory.CreateHttpsClient();

        // 1. Valid Clinic Beta user logging in on shared hosting -> discovers TenantBetaId & "clinic-beta" from DB.
        string betaRefreshToken;
        using (var okLoginReq = CreateRequest(HttpMethod.Post, "https://mediqueue-api.runasp.net/api/auth/login"))
        {
            okLoginReq.Content = JsonContent.Create(new { Email = "beta.user@clinic.test", Password = "ClinicPassword123!" });
            using var okLoginRes = await client.SendAsync(okLoginReq);
            okLoginRes.StatusCode.Should().Be(HttpStatusCode.OK);

            var data = (await okLoginRes.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data");
            var jwtString = data.GetProperty("token").GetString()!;
            betaRefreshToken = data.GetProperty("refreshToken").GetString()!;

            var jwt = new JwtSecurityTokenHandler().ReadJwtToken(jwtString);
            jwt.Claims.First(c => c.Type == "TenantId").Value.Should().Be(TenantBetaId.ToString());
            jwt.Claims.First(c => c.Type == "Subdomain").Value.Should().Be("clinic-beta");
        }

        // 2. Clinic Beta user attempting login via Clinic Alpha's subdomain -> 401, ZERO tokens issued.
        using (var mismatchLoginReq = CreateRequest(HttpMethod.Post, "https://clinic-alpha.mediqueue.com/api/auth/login"))
        {
            mismatchLoginReq.Content = JsonContent.Create(new { Email = "beta.user@clinic.test", Password = "ClinicPassword123!" });
            using var mismatchLoginRes = await client.SendAsync(mismatchLoginReq);
            mismatchLoginRes.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            await AssertNoTokensInBodyAsync(mismatchLoginRes);
        }

        // 3. Suspended clinic user attempting login on shared hosting -> 401, ZERO tokens issued & DB RefreshToken stays null.
        using (var suspLoginReq = CreateRequest(HttpMethod.Post, "https://mediqueue-api.runasp.net/api/auth/login"))
        {
            suspLoginReq.Content = JsonContent.Create(new { Email = "suspended.user@clinic.test", Password = "ClinicPassword123!" });
            using var suspLoginRes = await client.SendAsync(suspLoginReq);
            suspLoginRes.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            await AssertNoTokensInBodyAsync(suspLoginRes);
        }

        using (var checkScope = factory.Services.CreateScope())
        {
            var db = checkScope.ServiceProvider.GetRequiredService<ClinicDbContext>();
            var suspUser = await db.Users.IgnoreQueryFilters().SingleAsync(u => u.Email == "suspended.user@clinic.test");
            suspUser.RefreshToken.Should().BeNull();
        }

        // 4. Soft-deleted user attempting login -> 401, ZERO tokens issued despite IgnoreQueryFilters in UserRepository.
        using (var deletedLoginReq = CreateRequest(HttpMethod.Post, "https://mediqueue-api.runasp.net/api/auth/login"))
        {
            deletedLoginReq.Content = JsonContent.Create(new { Email = "deleted.user@clinic.test", Password = "ClinicPassword123!" });
            using var deletedLoginRes = await client.SendAsync(deletedLoginReq);
            deletedLoginRes.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            await AssertNoTokensInBodyAsync(deletedLoginRes);
        }

        // 5. Suspend TenantBeta AFTER beta.user obtained a refresh token -> refresh-token endpoint rejects with 401 & issues ZERO tokens!
        var superToken = GenerateSuperAdminJwt();
        using (var suspBetaReq = CreateRequest(HttpMethod.Put, $"https://mediqueue-api.runasp.net/api/tenants/{TenantBetaId}/suspend", superToken))
        using (var suspBetaRes = await client.SendAsync(suspBetaReq))
        {
            suspBetaRes.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        using (var refreshReq = CreateRequest(HttpMethod.Post, "https://mediqueue-api.runasp.net/api/auth/refresh-token"))
        {
            refreshReq.Content = JsonContent.Create(new { Token = "expired-token", RefreshToken = betaRefreshToken });
            using var refreshRes = await client.SendAsync(refreshReq);
            refreshRes.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            await AssertNoTokensInBodyAsync(refreshRes);
        }
    }

    // ── 11 & 12. Production Host/X-Subdomain Hardening & Non-Wildcard Routes ─

    [Fact]
    public async Task Production_RejectsLocalhostIpMalformedHosts_IgnoresXSubdomain_AndProtectsNonExemptTenantSubroutes()
    {
        await using var factory = new SecurityWebAppFactory("Production");
        await SeedStandardTenantsAsync(factory);

        using var client = factory.CreateHttpsClient();
        var alphaToken = GenerateJwt(TenantAlphaId, "Admin", "alpha-admin@clinic.test");

        // 1. Spoofed localhost, 127.0.0.1, private IPs, bare root domain, reserved labels, and 4-label hosts fail with 400 in Production.
        foreach (var untrustedHost in new[]
                 {
                     "localhost",
                     "127.0.0.1",
                     "192.168.1.50",
                     "10.0.0.5",
                     "8.8.8.8",
                     "mediqueue.com",
                     "www.mediqueue.com",
                     "api.mediqueue.com",
                     "sub1.sub2.mediqueue.com"
                 })
        {
            using var req = CreateRequest(HttpMethod.Get, $"https://{untrustedHost}/api/appointments", alphaToken);
            req.Headers.Add("X-Subdomain", "clinic-alpha");
            using var res = await client.SendAsync(req);

            res.StatusCode.Should().Be(HttpStatusCode.BadRequest, $"host '{untrustedHost}' must be rejected in Production");
            await AssertSanitizedApiFailureAsync(res, untrustedHost, "clinic-alpha");
        }

        // 2. Unknown clinic subdomain returns 404 without echoing the untrusted slug.
        using (var unknownSubReq = CreateRequest(HttpMethod.Get, "https://nonexistent-slug.mediqueue.com/api/appointments"))
        using (var unknownSubRes = await client.SendAsync(unknownSubReq))
        {
            unknownSubRes.StatusCode.Should().Be(HttpStatusCode.NotFound);
            await AssertSanitizedApiFailureAsync(unknownSubRes, "nonexistent-slug");
        }

        // 3. Trusted host ignores conflicting X-Subdomain header in Production.
        using (var xSubReq = CreateRequest(HttpMethod.Get, "https://clinic-alpha.mediqueue.com/api/auth/me", alphaToken))
        {
            xSubReq.Headers.Add("X-Subdomain", "clinic-suspended");
            using var xSubRes = await client.SendAsync(xSubReq);
            xSubRes.StatusCode.Should().Be(HttpStatusCode.OK);
            var body = await xSubRes.Content.ReadFromJsonAsync<JsonElement>();
            body.GetProperty("data").GetProperty("tenantId").GetGuid().Should().Be(TenantAlphaId);
        }

        // 4. Public onboarding endpoints work without a clinic subdomain, while non-exempt /api/tenants/* subroutes are NOT bypassed!
        using (var availReq = CreateRequest(HttpMethod.Get, "https://mediqueue-api.runasp.net/api/tenants/brand-new-clinic/available"))
        using (var availRes = await client.SendAsync(availReq))
        {
            availRes.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        var suspToken = GenerateJwt(TenantSuspendedId, "Admin", "susp@clinic.test");
        using (var nonExemptTenantSubrouteReq = CreateRequest(HttpMethod.Get, "https://mediqueue-api.runasp.net/api/tenants/my-usage", suspToken))
        using (var nonExemptTenantSubrouteRes = await client.SendAsync(nonExemptTenantSubrouteReq))
        {
            // Must be blocked by TenantAccessMiddleware with 402 (proves /api/tenants is NOT wildcard-exempted!).
            nonExemptTenantSubrouteRes.StatusCode.Should().Be(HttpStatusCode.PaymentRequired);
        }

        // 5. Segment-safe system path matching: /health passes, whereas /healthz is NOT treated as /health.
        using (var healthReq = CreateRequest(HttpMethod.Get, "https://mediqueue.com/health"))
        using (var healthRes = await client.SendAsync(healthReq))
        {
            healthRes.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        using (var healthzReq = CreateRequest(HttpMethod.Get, "https://mediqueue.com/healthz"))
        using (var healthzRes = await client.SendAsync(healthzReq))
        {
            healthzRes.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }
    }

    // ── 13 & 14. Dev/Testing Loopback (No Fallback) & No-HttpContext Scope ───

    [Fact]
    public async Task DevelopmentLoopback_HonorsValidatedXSubdomain_NeverFallsBackWhenDevSuspended_AndBackgroundScopeStaysEmpty()
    {
        await using var factory = new SecurityWebAppFactory("Development");
        await SeedStandardTenantsAsync(factory);

        using var client = factory.CreateClient();

        // 1. Valid X-Subdomain on localhost in Development resolves requested clinic.
        var betaToken = GenerateJwt(TenantBetaId, "Admin", "beta-admin@clinic.test");
        using (var xSubReq = CreateRequest(HttpMethod.Get, "http://localhost/api/auth/me", betaToken))
        {
            xSubReq.Headers.Add("X-Subdomain", "clinic-beta");
            using var xSubRes = await client.SendAsync(xSubReq);
            xSubRes.StatusCode.Should().Be(HttpStatusCode.OK);
            var data = (await xSubRes.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data");
            data.GetProperty("tenantId").GetGuid().Should().Be(TenantBetaId);
        }

        // 2. Malformed X-Subdomain on localhost is rejected with 400.
        using (var badXSubReq = CreateRequest(HttpMethod.Get, "http://localhost/api/auth/me", betaToken))
        {
            badXSubReq.Headers.Add("X-Subdomain", "../evil:slug");
            using var badXSubRes = await client.SendAsync(badXSubReq);
            badXSubRes.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }

        // 3. Suspend "dev" while TenantAlpha & TenantBeta remain active -> bare localhost returns 402
        //    and NEVER falls back to TenantAlpha or TenantBeta!
        var superToken = GenerateSuperAdminJwt();
        using (var suspDevReq = CreateRequest(HttpMethod.Put, $"http://localhost/api/tenants/{DevTenantId}/suspend", superToken))
        using (var suspDevRes = await client.SendAsync(suspDevReq))
        {
            suspDevRes.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        using (var anonDevReq = CreateRequest(HttpMethod.Post, "http://localhost/api/auth/patient-login"))
        {
            anonDevReq.Content = JsonContent.Create(new { MRN = "MRN-001", DateOfBirth = "1990-01-01" });
            using var anonDevRes = await client.SendAsync(anonDevReq);
            anonDevRes.StatusCode.Should().Be(HttpStatusCode.PaymentRequired);
        }

        var claimlessDevToken = GenerateJwtWithRawTenantClaim(null, "Admin");
        using (var claimlessDevReq = CreateRequest(HttpMethod.Get, "http://localhost/api/appointments", claimlessDevToken))
        using (var claimlessDevRes = await client.SendAsync(claimlessDevReq))
        {
            claimlessDevRes.StatusCode.Should().Be(HttpStatusCode.PaymentRequired);
        }

        // 4. Background DI scope without HttpContext stays strictly Guid.Empty / Unresolved.
        using (var bgScope = factory.Services.CreateScope())
        {
            var httpAccessor = bgScope.ServiceProvider.GetRequiredService<IHttpContextAccessor>();
            httpAccessor.HttpContext = null;

            var tenantCtx = bgScope.ServiceProvider.GetRequiredService<ITenantContext>();
            var tenantSetter = bgScope.ServiceProvider.GetRequiredService<ITenantContextSetter>();
            var currentUser = bgScope.ServiceProvider.GetRequiredService<ICurrentUserService>();
            var db = bgScope.ServiceProvider.GetRequiredService<ClinicDbContext>();

            tenantCtx.TenantId.Should().Be(Guid.Empty);
            tenantSetter.Source.Should().Be(TenantResolutionSource.Unresolved);
            currentUser.TenantId.Should().Be(Guid.Empty);
            db.CurrentTenantId.Should().Be(Guid.Empty);
        }
    }

    // ── 15. Design A Soft-Delete, Legacy SuperAdmin, TimeProvider & Fail-Closed ─

    [Fact]
    public async Task SoftDeletedTenant_Returns404OnExplicitHost_And403OnJwtAccessAndLogout()
    {
        await using var factory = new SecurityWebAppFactory("Production");
        await SeedStandardTenantsAsync(factory);

        var deletedTenantId = Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff");
        using (var seedScope = factory.Services.CreateScope())
        {
            var db = seedScope.ServiceProvider.GetRequiredService<ClinicDbContext>();
            var deleted = Tenant.Create("Deleted Clinic", "clinic-deleted", "del@mediqueue.test", TenantPlan.Pro, 30);
            SetId(deleted, deletedTenantId);
            deleted.SoftDelete();
            db.Tenants.Add(deleted);
            await db.SaveChangesAsync();
        }

        using var client = factory.CreateHttpsClient();
        var deletedToken = GenerateJwt(deletedTenantId, "Admin", "del-admin@clinic.test");

        using (var hostReq = CreateRequest(HttpMethod.Get, "https://clinic-deleted.mediqueue.com/api/appointments", deletedToken))
        using (var hostRes = await client.SendAsync(hostReq))
        {
            hostRes.StatusCode.Should().Be(HttpStatusCode.NotFound);
        }

        using (var jwtReq = CreateRequest(HttpMethod.Get, "https://mediqueue-api.runasp.net/api/appointments", deletedToken))
        using (var jwtRes = await client.SendAsync(jwtReq))
        {
            jwtRes.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }

        using (var logoutReq = CreateRequest(HttpMethod.Post, "https://mediqueue-api.runasp.net/api/auth/logout", deletedToken))
        using (var logoutRes = await client.SendAsync(logoutReq))
        {
            logoutRes.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
    }

    [Fact]
    public async Task LegacySuperAdminTokenWithTenantId_AndClaimlessJwtOnExplicitHost_AreRejectedWith403()
    {
        await using var factory = new SecurityWebAppFactory("Production");
        await SeedStandardTenantsAsync(factory);

        using var client = factory.CreateHttpsClient();

        // Legacy SuperAdmin token carrying TenantId is rejected on BOTH shared hosting /api/auth/me and clinic routes.
        var legacySuperToken = GenerateJwt(TenantAlphaId, "SuperAdmin", "superadmin@platform.test");
        foreach (var clinicUrl in new[]
                 {
                     "https://mediqueue-api.runasp.net/api/auth/me",
                     "https://mediqueue-api.runasp.net/api/doctors",
                     "https://clinic-alpha.mediqueue.com/api/auth/me"
                 })
        {
            using var req = CreateRequest(HttpMethod.Get, clinicUrl, legacySuperToken);
            using var res = await client.SendAsync(req);
            res.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }

        // Claimless non-SuperAdmin JWT cannot inherit ExplicitHost in Production.
        var claimlessToken = GenerateJwtWithRawTenantClaim(null, "Admin");
        using (var explicitReq = CreateRequest(HttpMethod.Get, "https://clinic-alpha.mediqueue.com/api/appointments", claimlessToken))
        using (var explicitRes = await client.SendAsync(explicitReq))
        {
            explicitRes.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
    }

    [Fact]
    public async Task DeterministicTimeProvider_TransitionsExpiredTenantPastGraceImmediately_WithoutCacheWait()
    {
        var clock = new ManualTestTimeProvider(new DateTimeOffset(2026, 12, 15, 0, 0, 0, TimeSpan.Zero));
        await using var factory = new SecurityWebAppFactory("Production", services =>
        {
            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(clock);
        });
        await SeedStandardTenantsAsync(factory);

        var timedTenantId = Guid.Parse("77777777-7777-7777-7777-777777777777");
        using (var seedScope = factory.Services.CreateScope())
        {
            var db = seedScope.ServiceProvider.GetRequiredService<ClinicDbContext>();
            var timed = Tenant.Create("Timed Clinic", "clinic-timed", "timed@mediqueue.test", TenantPlan.Basic, 1);
            SetId(timed, timedTenantId);
            // Align TrialEndsAt deterministically relative to fake clock (+1 day).
            typeof(Tenant).GetProperty("TrialEndsAt")!.SetValue(timed, clock.GetUtcNow().UtcDateTime.AddDays(1));
            db.Tenants.Add(timed);
            await db.SaveChangesAsync();
        }

        using var client = factory.CreateHttpsClient();
        var timedToken = GenerateJwt(timedTenantId, "Admin", "timed@clinic.test");

        // Day 0: trial active -> 200 OK
        using (var req1 = CreateRequest(HttpMethod.Get, "https://clinic-timed.mediqueue.com/api/auth/me", timedToken))
        using (var res1 = await client.SendAsync(req1))
        {
            res1.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        // Day +2 (1 day past trial, inside 3-day grace) -> 200 OK
        clock.Advance(TimeSpan.FromDays(2));
        using (var req2 = CreateRequest(HttpMethod.Get, "https://clinic-timed.mediqueue.com/api/auth/me", timedToken))
        using (var res2 = await client.SendAsync(req2))
        {
            res2.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        // Day +5 (4 days past trial, beyond 3-day grace) -> immediate 402
        clock.Advance(TimeSpan.FromDays(3));
        using (var req3 = CreateRequest(HttpMethod.Get, "https://clinic-timed.mediqueue.com/api/auth/me", timedToken))
        using (var res3 = await client.SendAsync(req3))
        {
            res3.StatusCode.Should().Be(HttpStatusCode.PaymentRequired);
        }
    }

    [Fact]
    public async Task VerifiedTenant_ReusedOnMatchingHostAndJwt_SkippedOnDifferentJwt_AndClearedOnClear()
    {
        await using var factory = new SecurityWebAppFactory("Production");
        await SeedStandardTenantsAsync(factory);

        using var scope = factory.Services.CreateScope();
        var innerRepo = scope.ServiceProvider.GetRequiredService<ITenantRepository>();
        var countingRepo = new CountingTenantRepository(innerRepo);
        var tenantCtx = new TenantContext();

        var resolution = new TenantResolutionMiddleware(
            _ => Task.CompletedTask,
            NullLogger<TenantResolutionMiddleware>.Instance,
            new StubEnvironment("Development"));

        var access = new TenantAccessMiddleware(
            _ => Task.CompletedTask,
            NullLogger<TenantAccessMiddleware>.Instance);

        // 1. ExplicitHost ("clinic-alpha") + matching JWT (TenantAlphaId) -> 1 GetBySubdomainAsync, 0 GetByIdAsync.
        var matchHttp = new DefaultHttpContext();
        matchHttp.Request.Host = new HostString("clinic-alpha.mediqueue.com");
        matchHttp.Request.Method = "GET";
        matchHttp.Request.Path = "/api/appointments";
        matchHttp.User = CreatePrincipal(TenantAlphaId, "Admin");

        await resolution.InvokeAsync(matchHttp, tenantCtx, countingRepo, TimeProvider.System);
        tenantCtx.VerifiedTenant.Should().NotBeNull();
        tenantCtx.VerifiedTenant!.Id.Should().Be(TenantAlphaId);

        await access.InvokeAsync(matchHttp, tenantCtx, tenantCtx, countingRepo, TimeProvider.System);
        countingRepo.GetBySubdomainCalls.Should().Be(1);
        countingRepo.GetByIdCalls.Should().Be(0);

        // 2. ImplicitDevDefault ("dev") + TenantBeta JWT -> VerifiedTenant (DevTenant) NOT reused; calls GetByIdAsync(TenantBetaId).
        var devHttp = new DefaultHttpContext();
        devHttp.Request.Host = new HostString("localhost");
        devHttp.Request.Method = "GET";
        devHttp.Request.Path = "/api/appointments";
        devHttp.User = CreatePrincipal(TenantBetaId, "Admin");

        await resolution.InvokeAsync(devHttp, tenantCtx, countingRepo, TimeProvider.System);
        tenantCtx.VerifiedTenant!.Id.Should().Be(DevTenantId);

        await access.InvokeAsync(devHttp, tenantCtx, tenantCtx, countingRepo, TimeProvider.System);
        countingRepo.GetByIdCalls.Should().Be(1);
        tenantCtx.TenantId.Should().Be(TenantBetaId);

        // 3. Clear() resets all tenant state including VerifiedTenant.
        tenantCtx.Clear();
        tenantCtx.TenantId.Should().Be(Guid.Empty);
        tenantCtx.Subdomain.Should().BeEmpty();
        tenantCtx.Source.Should().Be(TenantResolutionSource.Unresolved);
        tenantCtx.VerifiedTenant.Should().BeNull();
    }

    [Fact]
    public async Task Middlewares_FailClosedWithSanitized500OnDbErrors_PropagateCancellation_AndPassThroughDownstreamExceptions()
    {
        var tenantCtx = new TenantContext();
        tenantCtx.SetTenant(TenantAlphaId, "clinic-alpha", TenantResolutionSource.ExplicitHost);

        var throwingRepo = new ThrowingTenantRepository(new InvalidOperationException("SQL host=internal-secret-db"));
        var resMiddleware = new TenantResolutionMiddleware(
            _ => Task.CompletedTask,
            NullLogger<TenantResolutionMiddleware>.Instance,
            new StubEnvironment("Production"));

        var resHttp = new DefaultHttpContext();
        resHttp.Response.Body = new System.IO.MemoryStream();
        resHttp.Request.Host = new HostString("clinic-alpha.mediqueue.com");
        resHttp.Request.Method = "GET";
        resHttp.Request.Path = "/api/appointments";

        await resMiddleware.InvokeAsync(resHttp, tenantCtx, throwingRepo, TimeProvider.System);
        resHttp.Response.StatusCode.Should().Be(StatusCodes.Status500InternalServerError);
        tenantCtx.TenantId.Should().Be(Guid.Empty);
        tenantCtx.VerifiedTenant.Should().BeNull();
        resHttp.Response.Body.Position = 0;
        var resBody = await new System.IO.StreamReader(resHttp.Response.Body).ReadToEndAsync();
        resBody.Should().NotContain("internal-secret-db");

        // OperationCanceledException propagates out of TenantAccessMiddleware.
        var cancelRepo = new ThrowingTenantRepository(new OperationCanceledException());
        var accessCancel = new TenantAccessMiddleware(
            _ => Task.CompletedTask,
            NullLogger<TenantAccessMiddleware>.Instance);
        var cancelHttp = new DefaultHttpContext();
        cancelHttp.Request.Method = "GET";
        cancelHttp.Request.Path = "/api/appointments";
        cancelHttp.User = CreatePrincipal(TenantBetaId, "Admin");

        Func<Task> cancelAct = () => accessCancel.InvokeAsync(cancelHttp, tenantCtx, tenantCtx, cancelRepo, TimeProvider.System);
        await cancelAct.Should().ThrowAsync<OperationCanceledException>();

        // Downstream exceptions from _next propagate outside the middleware try/catch.
        var downstreamAccess = new TenantAccessMiddleware(
            _ => throw new InvalidTimeZoneException("downstream-boom"),
            NullLogger<TenantAccessMiddleware>.Instance);
        var dsHttp = new DefaultHttpContext();
        dsHttp.Request.Method = "GET";
        dsHttp.Request.Path = "/api/appointments";
        dsHttp.User = CreatePrincipal(TenantAlphaId, "Admin");

        await using var factory = new SecurityWebAppFactory("Production");
        await SeedStandardTenantsAsync(factory);
        using var scope = factory.Services.CreateScope();
        var realRepo = scope.ServiceProvider.GetRequiredService<ITenantRepository>();

        Func<Task> dsAct = () => downstreamAccess.InvokeAsync(dsHttp, tenantCtx, tenantCtx, realRepo, TimeProvider.System);
        await dsAct.Should().ThrowAsync<InvalidTimeZoneException>();
    }

    // ══════════════════════════════════════════════════════════════════════════
    // Test Infrastructure & Helpers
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

    private static async Task<string> AssertSanitizedApiFailureAsync(
        HttpResponseMessage response,
        params string[] forbiddenSubstrings)
    {
        var raw = await response.Content.ReadAsStringAsync();
        var json = JsonDocument.Parse(raw).RootElement;

        json.GetProperty("isSuccess").GetBoolean().Should().BeFalse();
        json.GetProperty("data").ValueKind.Should().Be(JsonValueKind.Null);
        json.GetProperty("message").GetString().Should().NotBeNullOrWhiteSpace();
        json.GetProperty("errors").GetArrayLength().Should().BeGreaterThan(0);

        foreach (var forbidden in forbiddenSubstrings)
        {
            if (!string.IsNullOrWhiteSpace(forbidden))
            {
                raw.Should().NotContainEquivalentOf(forbidden, "error response must not leak internal or raw tenant input");
            }
        }

        return raw;
    }

    private static async Task AssertNoTokensInBodyAsync(HttpResponseMessage response)
    {
        var raw = await response.Content.ReadAsStringAsync();
        if (string.IsNullOrWhiteSpace(raw))
            return;

        var json = JsonDocument.Parse(raw).RootElement;
        if (json.TryGetProperty("data", out var data))
        {
            data.ValueKind.Should().Be(JsonValueKind.Null, "failed auth must never emit an AuthResponseDto");
        }
        raw.Should().NotContain("refreshToken");
    }

    private static string GenerateJwt(Guid tenantId, string role, string email)
        => GenerateJwtWithRawTenantClaim(tenantId.ToString(), role, email);

    private static string GenerateSuperAdminJwt()
        => GenerateJwtWithRawTenantClaim(null, "SuperAdmin", "superadmin@platform.test");

    private static string GenerateJwtWithRawTenantClaim(string? rawTenantClaim, string role, string email = "user@clinic.test")
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString()),
            new(ClaimTypes.Name, email),
            new("Email", email),
            new(ClaimTypes.Role, role)
        };

        if (rawTenantClaim is not null)
        {
            claims.Add(new Claim("TenantId", rawTenantClaim));
        }

        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(TestJwtSecret));
        var token = new JwtSecurityToken(
            issuer: TestJwtIssuer,
            audience: TestJwtAudience,
            claims: claims,
            expires: DateTime.UtcNow.AddHours(1),
            signingCredentials: new SigningCredentials(key, SecurityAlgorithms.HmacSha256));

        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    private static ClaimsPrincipal CreatePrincipal(Guid tenantId, string role)
    {
        var identity = new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString()),
            new Claim(ClaimTypes.Role, role),
            new Claim("TenantId", tenantId.ToString())
        ], "TestBearer");

        return new ClaimsPrincipal(identity);
    }

    private static async Task SeedStandardTenantsAsync(SecurityWebAppFactory factory)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ClinicDbContext>();

        var existingIds = await db.Tenants.IgnoreQueryFilters().Select(t => t.Id).ToListAsync();

        if (!existingIds.Contains(DevTenantId))
        {
            var dev = Tenant.Create("Dev Clinic", "dev", "dev@mediqueue.test", TenantPlan.Enterprise, 365);
            SetId(dev, DevTenantId);
            db.Tenants.Add(dev);
        }

        var alpha = Tenant.Create("Alpha Clinic", "clinic-alpha", "alpha@mediqueue.test", TenantPlan.Pro, 30);
        SetId(alpha, TenantAlphaId);

        var beta = Tenant.Create("Beta Clinic", "clinic-beta", "beta@mediqueue.test", TenantPlan.Pro, 30);
        SetId(beta, TenantBetaId);

        // Expired 1 day ago -> still inside 3-day GracePeriod
        var grace = Tenant.Create("Grace Clinic", "clinic-grace", "grace@mediqueue.test", TenantPlan.Basic, -1);
        SetId(grace, TenantGraceId);

        // Expired 5 days ago -> beyond 3-day GracePeriod
        var expired = Tenant.Create("Expired Clinic", "clinic-expired", "expired@mediqueue.test", TenantPlan.Basic, -5);
        SetId(expired, TenantExpiredId);

        // Suspended even though trial days remain positive
        var suspended = Tenant.Create("Suspended Clinic", "clinic-suspended", "suspended@mediqueue.test", TenantPlan.Basic, 14);
        SetId(suspended, TenantSuspendedId);
        suspended.Suspend();

        db.Tenants.AddRange(alpha, beta, grace, expired, suspended);
        await db.SaveChangesAsync();
    }

    private static async Task SeedUserAndClinicBetaDoctorAsync(SecurityWebAppFactory factory)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ClinicDbContext>();
        var hasher = scope.ServiceProvider.GetRequiredService<IPasswordHasher<AppUser>>();

        if (!await db.Users.IgnoreQueryFilters().AnyAsync(u => u.Email == "superadmin@platform.test"))
        {
            var superUser = AppUser.Create(
                "superadmin-test",
                "superadmin@platform.test",
                "Super",
                "Admin",
                "01000000000",
                string.Empty,
                UserRole.SuperAdmin);
            superUser.SetPasswordHash(hasher.HashPassword(superUser, "SuperPassword123!"));
            superUser.TenantId = DevTenantId; // Explicitly mimics DataSeeder's legacy DevTenantId assignment
            db.Users.Add(superUser);
        }

        var betaDoctor = Doctor.Create(
            new PersonName("Beta", "Doctor"),
            MedicalSpecialty.Cardiology,
            "LIC-BETA-999",
            new ContactInfo("01012345678", "doc@beta.test"),
            new Money(400m),
            new Money(200m));
        betaDoctor.TenantId = TenantBetaId;
        db.Doctors.Add(betaDoctor);

        await db.SaveChangesAsync();
    }

    private static async Task SeedAuthTestUsersAsync(SecurityWebAppFactory factory)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ClinicDbContext>();
        var hasher = scope.ServiceProvider.GetRequiredService<IPasswordHasher<AppUser>>();

        var betaUser = AppUser.Create("beta-user", "beta.user@clinic.test", "Beta", "Admin", "01011111111", string.Empty, UserRole.Admin);
        betaUser.SetPasswordHash(hasher.HashPassword(betaUser, "ClinicPassword123!"));
        betaUser.TenantId = TenantBetaId;

        var suspUser = AppUser.Create("susp-user", "suspended.user@clinic.test", "Susp", "Admin", "01022222222", string.Empty, UserRole.Admin);
        suspUser.SetPasswordHash(hasher.HashPassword(suspUser, "ClinicPassword123!"));
        suspUser.TenantId = TenantSuspendedId;

        var deletedUser = AppUser.Create("deleted-user", "deleted.user@clinic.test", "Del", "Admin", "01033333333", string.Empty, UserRole.Admin);
        deletedUser.SetPasswordHash(hasher.HashPassword(deletedUser, "ClinicPassword123!"));
        deletedUser.TenantId = TenantAlphaId;
        deletedUser.SoftDelete();

        db.Users.AddRange(betaUser, suspUser, deletedUser);
        await db.SaveChangesAsync();
    }

    private static void SetId(Tenant entity, Guid id)
    {
        typeof(Tenant).BaseType!
            .GetProperty("Id", BindingFlags.Public | BindingFlags.Instance)!
            .SetValue(entity, id);
    }

    private sealed class SecurityWebAppFactory : WebApplicationFactory<Program>
    {
        private readonly string _environmentName;
        private readonly string _dbName = $"MediQueueG31_{Guid.NewGuid():N}";
        private readonly Action<IServiceCollection>? _configureOverrides;

        public SecurityWebAppFactory(string environmentName, Action<IServiceCollection>? configureOverrides = null)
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
            builder.UseSetting("ConnectionStrings:DefaultConnection", "Server=(localdb)\\mssqllocaldb;Database=MediQueueSecTest;Trusted_Connection=true;");
            builder.UseSetting("ConnectionStrings:Redis", "");
            builder.UseSetting("AzureStorage:ConnectionString", "");
            builder.UseSetting("SeedingSettings:EnableSeeding", "false");
            builder.UseSetting("Hangfire:DashboardUsername", "sec-test-hf-user");
            builder.UseSetting("Hangfire:DashboardPassword", "sec-test-hf-pass-!99");

            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["JwtSettings:SecretKey"] = TestJwtSecret,
                    ["JwtSettings:Issuer"] = TestJwtIssuer,
                    ["JwtSettings:Audience"] = TestJwtAudience,
                    ["JwtSettings:ExpiryMinutes"] = "60",
                    ["ConnectionStrings:DefaultConnection"] = "Server=(localdb)\\mssqllocaldb;Database=MediQueueSecTest;Trusted_Connection=true;",
                    ["ConnectionStrings:Redis"] = "",
                    ["AzureStorage:ConnectionString"] = "",
                    ["SeedingSettings:EnableSeeding"] = "false",
                    ["Hangfire:DashboardUsername"] = "sec-test-hf-user",
                    ["Hangfire:DashboardPassword"] = "sec-test-hf-pass-!99"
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

    private sealed class RecordingCacheDecorator : ICacheService
    {
        private readonly MemoryCacheService _inner = new(new MemoryCache(new MemoryCacheOptions()));
        public volatile bool SwallowDeletes;
        public ConcurrentBag<string> Operations { get; } = [];

        public Task<T?> GetAsync<T>(string key)
        {
            Operations.Add($"GET:{key}");
            return _inner.GetAsync<T>(key);
        }

        public Task SetAsync<T>(string key, T value, TimeSpan expiry)
        {
            Operations.Add($"SET:{key}");
            return _inner.SetAsync(key, value, expiry);
        }

        public Task RemoveAsync(string key)
        {
            Operations.Add($"REMOVE:{key}");
            return SwallowDeletes ? Task.CompletedTask : _inner.RemoveAsync(key);
        }

        public Task RemoveByPrefixAsync(string prefix)
        {
            Operations.Add($"REMOVE_PREFIX:{prefix}");
            return SwallowDeletes ? Task.CompletedTask : _inner.RemoveByPrefixAsync(prefix);
        }

        public Task<string> GetGenerationAsync(string generationKey)
        {
            Operations.Add($"GET_GEN:{generationKey}");
            return _inner.GetGenerationAsync(generationKey);
        }

        public Task<string> AdvanceGenerationAsync(string generationKey)
        {
            Operations.Add($"ADV_GEN:{generationKey}");
            return _inner.AdvanceGenerationAsync(generationKey);
        }
    }

    private sealed class FaultInjectableCacheDecorator : ICacheService
    {
        private readonly MemoryCacheService _inner = new(new MemoryCache(new MemoryCacheOptions()));
        public volatile bool ThrowOnAllOperations;

        public Task<T?> GetAsync<T>(string key)
            => ThrowOnAllOperations
                ? Task.FromException<T?>(new TimeoutException("Simulated Redis Get timeout"))
                : _inner.GetAsync<T>(key);

        public Task SetAsync<T>(string key, T value, TimeSpan expiry)
            => ThrowOnAllOperations
                ? Task.FromException(new TimeoutException("Simulated Redis Set timeout"))
                : _inner.SetAsync(key, value, expiry);

        public Task RemoveAsync(string key)
            => ThrowOnAllOperations
                ? Task.FromException(new TimeoutException("Simulated Redis Remove timeout"))
                : _inner.RemoveAsync(key);

        public Task RemoveByPrefixAsync(string prefix)
            => ThrowOnAllOperations
                ? Task.FromException(new TimeoutException("Simulated Redis RemoveByPrefix timeout"))
                : _inner.RemoveByPrefixAsync(prefix);

        public Task<string> GetGenerationAsync(string generationKey)
            => ThrowOnAllOperations
                ? Task.FromException<string>(new TimeoutException("Simulated Redis GetGeneration timeout"))
                : _inner.GetGenerationAsync(generationKey);

        public Task<string> AdvanceGenerationAsync(string generationKey)
            => ThrowOnAllOperations
                ? Task.FromException<string>(new TimeoutException("Simulated Redis AdvanceGeneration timeout"))
                : _inner.AdvanceGenerationAsync(generationKey);
    }

    private sealed class ManualTestTimeProvider : TimeProvider
    {
        private long _utcTicks;

        public ManualTestTimeProvider(DateTimeOffset startUtc)
            => _utcTicks = startUtc.UtcTicks;

        public void Advance(TimeSpan delta)
            => Interlocked.Add(ref _utcTicks, delta.Ticks);

        public override DateTimeOffset GetUtcNow()
            => new(Interlocked.Read(ref _utcTicks), TimeSpan.Zero);
    }

    private sealed class StubEnvironment : IHostEnvironment
    {
        public StubEnvironment(string environmentName) => EnvironmentName = environmentName;
        public string EnvironmentName { get; set; }
        public string ApplicationName { get; set; } = "MediQueue.API";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;
    }

    private sealed class CountingTenantRepository : ITenantRepository
    {
        private readonly ITenantRepository _inner;
        public int GetByIdCalls { get; private set; }
        public int GetBySubdomainCalls { get; private set; }

        public CountingTenantRepository(ITenantRepository inner) => _inner = inner;

        public Task<Tenant?> GetByIdAsync(Guid id, CancellationToken ct = default)
        {
            GetByIdCalls++;
            return _inner.GetByIdAsync(id, ct);
        }

        public Task<Tenant?> GetBySubdomainAsync(string subdomain, CancellationToken ct = default)
        {
            GetBySubdomainCalls++;
            return _inner.GetBySubdomainAsync(subdomain, ct);
        }

        public Task<bool> SubdomainExistsAsync(string subdomain, CancellationToken ct = default) => _inner.SubdomainExistsAsync(subdomain, ct);
        public Task AddAsync(Tenant tenant, CancellationToken ct = default) => _inner.AddAsync(tenant, ct);
        public Task UpdateAsync(Tenant tenant, CancellationToken ct = default) => _inner.UpdateAsync(tenant, ct);
        public Task<bool> SetActiveStatusAsync(Guid id, bool isActive, DateTime utcNow, CancellationToken ct = default) => _inner.SetActiveStatusAsync(id, isActive, utcNow, ct);
        public Task<IReadOnlyList<Tenant>> GetAllAsync(CancellationToken ct = default) => _inner.GetAllAsync(ct);
    }

    private sealed class ThrowingTenantRepository : ITenantRepository
    {
        private readonly Exception _exception;
        public ThrowingTenantRepository(Exception exception) => _exception = exception;

        public Task<Tenant?> GetByIdAsync(Guid id, CancellationToken ct = default) => Task.FromException<Tenant?>(_exception);
        public Task<Tenant?> GetBySubdomainAsync(string subdomain, CancellationToken ct = default) => Task.FromException<Tenant?>(_exception);
        public Task<bool> SubdomainExistsAsync(string subdomain, CancellationToken ct = default) => Task.FromException<bool>(_exception);
        public Task AddAsync(Tenant tenant, CancellationToken ct = default) => Task.FromException(_exception);
        public Task UpdateAsync(Tenant tenant, CancellationToken ct = default) => Task.FromException(_exception);
        public Task<bool> SetActiveStatusAsync(Guid id, bool isActive, DateTime utcNow, CancellationToken ct = default) => Task.FromException<bool>(_exception);
        public Task<IReadOnlyList<Tenant>> GetAllAsync(CancellationToken ct = default) => Task.FromException<IReadOnlyList<Tenant>>(_exception);
    }
}

