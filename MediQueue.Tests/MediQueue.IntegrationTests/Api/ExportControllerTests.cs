using System;
using System.Net;
using System.Security.Claims;
using System.Text;
using System.Threading.Tasks;
using FluentAssertions;
using MediQueue.Application.Export.Services;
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

public class ExportControllerTests : IClassFixture<TestWebAppFactory>
{
    private readonly TestWebAppFactory _factory;

    public ExportControllerTests(TestWebAppFactory factory)
    {
        _factory = factory;
    }

    [Theory]
    [InlineData("Patient")]
    [InlineData("Doctor")]
    [InlineData("Receptionist")]
    [InlineData("SuperAdmin")]
    public async Task ExportPatients_NonAdminRole_Returns403(string role)
    {
        var client = _factory.CreateAuthenticatedClient(role);

        var response = await client.GetAsync("/api/export/patients");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task ExportPatients_Unauthenticated_Returns401()
    {
        var client = _factory.CreateClient();

        var response = await client.GetAsync("/api/export/patients");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task ExportPatients_AsAdmin_ReturnsOwnClinicCsvWithBomAndIsolatesOtherTenants()
    {
        var devTenantId = await SeedPatientInTenantAsync("dev", "DevClinicOnly");
        await SeedPatientInTenantAsync("other-export-clinic", "OtherClinicSecret");

        var client = _factory.CreateAuthenticatedClient("Admin", new Claim("TenantId", devTenantId.ToString()));

        var response = await client.GetAsync("/api/export/patients");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.MediaType.Should().Be("text/csv");

        var bytes = await response.Content.ReadAsByteArrayAsync();
        bytes.Length.Should().BeGreaterThan(3);
        bytes[0].Should().Be(0xEF);
        bytes[1].Should().Be(0xBB);
        bytes[2].Should().Be(0xBF);

        var csv = Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        csv.Should().Contain("MedicalRecordNumber,FirstName");
        csv.Should().Contain("DevClinicOnly");
        csv.Should().NotContain("OtherClinicSecret");
    }

    [Fact]
    public async Task ExportAppointments_AsAdmin_ReturnsCsv200()
    {
        Guid devTenantId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ClinicDbContext>();
            devTenantId = (await db.Tenants.FirstAsync(t => t.Subdomain == "dev")).Id;
        }

        var client = _factory.CreateAuthenticatedClient("Admin", new Claim("TenantId", devTenantId.ToString()));

        var response = await client.GetAsync("/api/export/appointments");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.MediaType.Should().Be("text/csv");
        var csv = await response.Content.ReadAsStringAsync();
        csv.Should().Contain("AppointmentId,PatientName");
    }

    [Theory]
    [InlineData("=CMD|' /C calc'!A0", "'=CMD|' /C calc'!A0")]
    [InlineData("+1+2", "'+1+2")]
    [InlineData("-100", "'-100")]
    [InlineData("@SUM(A1:A2)", "'@SUM(A1:A2)")]
    [InlineData("Normal, Name", "\"Normal, Name\"")]
    public void CsvWriter_EscapeField_NeutralizesFormulasAndEscapesCommas(string input, string expected)
    {
        CsvWriter.EscapeField(input).Should().Be(expected);
    }

    private async Task<Guid> SeedPatientInTenantAsync(string subdomain, string firstNameMarker)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ClinicDbContext>();
        var tenant = await db.Tenants.FirstOrDefaultAsync(t => t.Subdomain == subdomain);
        if (tenant is null)
        {
            tenant = Tenant.Create($"Clinic {subdomain}", subdomain, $"{subdomain}@test.local", TenantPlan.Pro);
            db.Tenants.Add(tenant);
            await db.SaveChangesAsync();
        }

        scope.ServiceProvider.GetRequiredService<ITenantContextSetter>()
            .SetVerifiedTenant(tenant, TenantResolutionSource.ExplicitHost);

        var suffix = Random.Shared.Next(100000000, 999999999).ToString();
        var patient = Patient.Register(
            new PersonName(firstNameMarker, "Export"),
            new DateOnly(1990, 1, 1),
            Gender.Male,
            BloodType.APos,
            $"29001{suffix}",
            new ContactInfo("01012345678", $"{firstNameMarker.ToLower()}@test.local"),
            new Address("Main St", "Cairo", "Cairo"),
            MaritalStatus.Single);

        db.Patients.Add(patient);
        await db.SaveChangesAsync();
        return tenant.Id;
    }
}
