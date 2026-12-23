using System;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using MediQueue.Application.Interfaces;
using MediQueue.Domain.Entities;
using MediQueue.Domain.Enums;
using MediQueue.Domain.ValueObjects;
using MediQueue.Infrastructure.Persistence.Context;
using MediQueue.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MediQueue.IntegrationTests.Api;

public class SharedHostPatientAuthTests
{
    private const string SharedHost = "https://mediqueue-api.runasp.net";

    [Fact]
    public async Task PatientLogin_OnSharedHost_WithValidClinicSubdomain_Returns200AndScopedJwt()
    {
        await using var factory = new TestWebAppFactory();
        var (tenantId, mrn, dob) = await SeedClinicAndPatientAsync(factory, "alpha-clinic", isSuspended: false);
        using var client = factory.CreateClient();

        using var req = new HttpRequestMessage(HttpMethod.Post, $"{SharedHost}/api/auth/patient-login")
        {
            Content = JsonContent.Create(new
            {
                MRN = mrn,
                DateOfBirth = dob.ToString("yyyy-MM-dd"),
                ClinicSubdomain = "alpha-clinic"
            })
        };

        using var res = await client.SendAsync(req);

        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.OK, body);
        var json = JsonDocument.Parse(body).RootElement;
        var token = json.GetProperty("data").GetProperty("token").GetString();
        token.Should().NotBeNullOrWhiteSpace();

        var jwt = new JwtSecurityTokenHandler().ReadJwtToken(token);
        jwt.Claims.Should().Contain(c => c.Type == "TenantId" && c.Value == tenantId.ToString());
    }

    [Fact]
    public async Task PatientLogin_OnSharedHost_WithOnlyXSubdomainHeader_FailsClosed401()
    {
        await using var factory = new TestWebAppFactory();
        var (_, mrn, dob) = await SeedClinicAndPatientAsync(factory, "beta-clinic", isSuspended: false);
        using var client = factory.CreateClient();

        using var req = new HttpRequestMessage(HttpMethod.Post, $"{SharedHost}/api/auth/patient-login")
        {
            Content = JsonContent.Create(new
            {
                MRN = mrn,
                DateOfBirth = dob.ToString("yyyy-MM-dd")
            })
        };
        req.Headers.Add("X-Subdomain", "beta-clinic");

        using var res = await client.SendAsync(req);

        res.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task PatientLogin_OnSharedHost_WithMismatchedClinicSubdomain_Returns401()
    {
        await using var factory = new TestWebAppFactory();
        var (_, mrnA, dobA) = await SeedClinicAndPatientAsync(factory, "clinic-one", isSuspended: false);
        await SeedClinicAndPatientAsync(factory, "clinic-two", isSuspended: false);
        using var client = factory.CreateClient();

        using var req = new HttpRequestMessage(HttpMethod.Post, $"{SharedHost}/api/auth/patient-login")
        {
            Content = JsonContent.Create(new
            {
                MRN = mrnA,
                DateOfBirth = dobA.ToString("yyyy-MM-dd"),
                ClinicSubdomain = "clinic-two"
            })
        };

        using var res = await client.SendAsync(req);

        res.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task PatientLogin_OnSharedHost_WithSuspendedClinic_Returns401()
    {
        await using var factory = new TestWebAppFactory();
        var (_, mrn, dob) = await SeedClinicAndPatientAsync(factory, "suspended-clinic", isSuspended: true);
        using var client = factory.CreateClient();

        using var req = new HttpRequestMessage(HttpMethod.Post, $"{SharedHost}/api/auth/patient-login")
        {
            Content = JsonContent.Create(new
            {
                MRN = mrn,
                DateOfBirth = dob.ToString("yyyy-MM-dd"),
                ClinicSubdomain = "suspended-clinic"
            })
        };

        using var res = await client.SendAsync(req);

        res.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task PatientLogin_OnSharedHost_UnknownClinic_Returns401WithoutEnumerating()
    {
        await using var factory = new TestWebAppFactory();
        using var client = factory.CreateClient();

        using var req = new HttpRequestMessage(HttpMethod.Post, $"{SharedHost}/api/auth/patient-login")
        {
            Content = JsonContent.Create(new
            {
                MRN = "MRN-UNKNOWN",
                DateOfBirth = "1990-01-01",
                ClinicSubdomain = "does-not-exist"
            })
        };

        using var res = await client.SendAsync(req);

        res.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        var body = await res.Content.ReadAsStringAsync();
        body.Should().NotContain("does-not-exist");
    }

    private static async Task<(Guid TenantId, string Mrn, DateOnly Dob)> SeedClinicAndPatientAsync(
        TestWebAppFactory factory,
        string subdomain,
        bool isSuspended)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ClinicDbContext>();

        var tenant = await db.Tenants.FirstOrDefaultAsync(t => t.Subdomain == subdomain);
        if (tenant is null)
        {
            tenant = Tenant.Create($"Clinic {subdomain}", subdomain, $"{subdomain}@test.local", TenantPlan.Pro);
            if (isSuspended)
                tenant.Suspend();
            db.Tenants.Add(tenant);
            await db.SaveChangesAsync();
        }

        scope.ServiceProvider.GetRequiredService<ITenantContextSetter>()
            .SetVerifiedTenant(tenant, TenantResolutionSource.ExplicitHost);

        var dob = new DateOnly(1992, 5, 14);
        var suffix = Random.Shared.Next(100000000, 999999999).ToString();
        var nationalId = $"29205{suffix}";
        var patient = Patient.Register(
            new PersonName("Test", "Patient"),
            dob,
            Gender.Male,
            BloodType.APos,
            nationalId,
            new ContactInfo("01012345678", $"{subdomain}-p@test.local"),
            new Address("Main St", "Cairo", "Cairo"),
            MaritalStatus.Single);

        db.Patients.Add(patient);
        await db.SaveChangesAsync();

        return (tenant.Id, patient.MedicalRecordNumber, dob);
    }
}
