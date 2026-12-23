using System;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using MediQueue.Application.Interfaces;
using MediQueue.Domain.Entities;
using MediQueue.Domain.Enums;
using MediQueue.Domain.ValueObjects;
using MediQueue.Infrastructure.ExternalServices;
using MediQueue.Infrastructure.Persistence.Context;
using MediQueue.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MediQueue.IntegrationTests.Api;

public class HangfireTenantScopingTests : IClassFixture<TestWebAppFactory>
{
    private readonly TestWebAppFactory _factory;

    public HangfireTenantScopingTests(TestWebAppFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task InvoiceOverdueJob_MarksOverdueOnlyForActiveTenants_SkipsSuspended()
    {
        var activeSub = $"hf-active-{Guid.NewGuid():N}".Substring(0, 20);
        var suspendedSub = $"hf-susp-{Guid.NewGuid():N}".Substring(0, 20);

        var (activeTenantId, activeInvId) = await SeedOverdueInvoiceAsync(activeSub, isSuspended: false);
        var (suspTenantId, suspInvId) = await SeedOverdueInvoiceAsync(suspendedSub, isSuspended: true);

        var job = new InvoiceOverdueJob(
            _factory.Services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<InvoiceOverdueJob>.Instance);

        await job.ExecuteAsync();

        using var verifyScope = _factory.Services.CreateScope();
        var db = verifyScope.ServiceProvider.GetRequiredService<ClinicDbContext>();

        var activeInv = await db.Invoices.IgnoreQueryFilters().FirstAsync(i => i.Id == activeInvId);
        var suspInv = await db.Invoices.IgnoreQueryFilters().FirstAsync(i => i.Id == suspInvId);

        activeInv.TenantId.Should().Be(activeTenantId);
        activeInv.Status.Should().Be(InvoiceStatus.Overdue);

        suspInv.TenantId.Should().Be(suspTenantId);
        suspInv.Status.Should().NotBe(InvoiceStatus.Overdue);
    }

    private async Task<(Guid TenantId, Guid InvoiceId)> SeedOverdueInvoiceAsync(string subdomain, bool isSuspended)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ClinicDbContext>();

        var tenant = Tenant.Create($"Clinic {subdomain}", subdomain, $"{subdomain}@test.local", TenantPlan.Pro);
        if (isSuspended)
            tenant.Suspend();

        db.Tenants.Add(tenant);
        await db.SaveChangesAsync();

        scope.ServiceProvider.GetRequiredService<ITenantContextSetter>()
            .SetVerifiedTenant(tenant, TenantResolutionSource.ExplicitHost);

        var suffix = Random.Shared.Next(100000000, 999999999).ToString();
        var patient = Patient.Register(
            new PersonName("Job", "Patient"),
            new DateOnly(1990, 1, 1),
            Gender.Male,
            BloodType.APos,
            $"29002{suffix}",
            new ContactInfo("01012345678", $"{subdomain}-p@test.local"),
            new Address("Main St", "Cairo", "Cairo"),
            MaritalStatus.Single);
        db.Patients.Add(patient);
        await db.SaveChangesAsync();

        var invoice = Invoice.Create(
            patient.Id,
            appointmentId: null,
            dueDate: DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-5)));
        invoice.AddItem("Consultation", 1, new Money(200m, "EGP"));
        invoice.Issue();

        db.Invoices.Add(invoice);
        await db.SaveChangesAsync();

        return (tenant.Id, invoice.Id);
    }
}
