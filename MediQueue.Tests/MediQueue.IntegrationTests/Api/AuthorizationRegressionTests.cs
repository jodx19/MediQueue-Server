using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using FluentAssertions;
using MediQueue.Application.Interfaces;
using MediQueue.Domain.Entities;
using MediQueue.Infrastructure.Persistence.Context;
using MediQueue.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MediQueue.IntegrationTests.Api;

/// <summary>
/// Regression tests for the SaaS authorization audit. Each test pins a fix
/// that closed a confirmed privilege-escalation, IDOR, or payment-bypass bug.
/// </summary>
public class AuthorizationRegressionTests : IClassFixture<TestWebAppFactory>
{
    private readonly TestWebAppFactory _factory;

    public AuthorizationRegressionTests(TestWebAppFactory factory)
    {
        _factory = factory;
    }

    [Theory]
    [InlineData("/api/appointments/today")]
    [InlineData("/api/appointments/upcoming?days=7")]
    [InlineData("/api/appointments/schedule?from=2026-01-01&to=2026-01-02")]
    [InlineData("/api/appointments/doctor/00000000-0000-0000-0000-000000000001/schedule?date=2026-01-01")]
    public async Task TenantWideAppointmentReads_AsPatient_Return403(string url)
    {
        var client = _factory.CreateAuthenticatedClient("Patient");

        var response = await client.GetAsync(url);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task RecordPayment_AsPatient_Returns403()
    {
        var client = _factory.CreateAuthenticatedClient("Patient");
        var invoiceId = Guid.NewGuid();

        var response = await client.PostAsJsonAsync(
            $"/api/invoices/{invoiceId}/payments",
            new { invoiceId, amount = 100m, paymentMethod = 2 });

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task InvoiceWebhook_WithoutLiveProvider_DoesNotMarkInvoicesPaid()
    {
        var invoiceId = Guid.NewGuid();

        var response = await _factory.CreateClient().PostAsJsonAsync(
            "/api/invoices/webhook",
            new { invoiceId, transactionReference = "forged-reference", amount = 1m });

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
    }

    [Fact]
    public async Task DownloadAttachment_AsPatient_OtherPatientsAttachment_Returns403()
    {
        var ownPatientId = Guid.NewGuid();
        var otherPatientId = Guid.NewGuid();
        Guid devTenantId;
        Guid otherAttachmentId;

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ClinicDbContext>();
            var devTenant = await db.Tenants.FirstAsync(t => t.Subdomain == "dev");
            devTenantId = devTenant.Id;
            scope.ServiceProvider.GetRequiredService<ITenantContextSetter>()
                .SetVerifiedTenant(devTenant, TenantResolutionSource.ImplicitDevDefault);

            var ownAtt = MedicalAttachment.Create(ownPatientId, "own.pdf", "/uploads/own.pdf",
                "application/pdf", 128, AttachmentType.Other);
            var otherAtt = MedicalAttachment.Create(otherPatientId, "other.pdf", "/uploads/other.pdf",
                "application/pdf", 128, AttachmentType.Other);
            db.Attachments.AddRange(ownAtt, otherAtt);
            await db.SaveChangesAsync();
            otherAttachmentId = otherAtt.Id;
        }

        var client = _factory.CreateAuthenticatedClient(
            "Patient",
            new Claim("TenantId", devTenantId.ToString()),
            new Claim("PatientId", ownPatientId.ToString()));

        var response = await client.GetAsync($"/api/attachments/{otherAttachmentId}/download");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task DownloadAttachment_AsPatient_OwnAttachment_Returns200()
    {
        var ownPatientId = Guid.NewGuid();
        Guid devTenantId;
        Guid ownAttachmentId;

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ClinicDbContext>();
            var devTenant = await db.Tenants.FirstAsync(t => t.Subdomain == "dev");
            devTenantId = devTenant.Id;
            scope.ServiceProvider.GetRequiredService<ITenantContextSetter>()
                .SetVerifiedTenant(devTenant, TenantResolutionSource.ImplicitDevDefault);

            var ownAtt = MedicalAttachment.Create(
                ownPatientId, "own.pdf", "/uploads/own.pdf",
                "application/pdf", 128, AttachmentType.Other);
            db.Attachments.Add(ownAtt);
            await db.SaveChangesAsync();
            ownAttachmentId = ownAtt.Id;
        }

        var client = _factory.CreateAuthenticatedClient(
            "Patient",
            new Claim("TenantId", devTenantId.ToString()),
            new Claim("PatientId", ownPatientId.ToString()));

        var response = await client.GetAsync($"/api/attachments/{ownAttachmentId}/download");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }
}
