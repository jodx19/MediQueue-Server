using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediatR;
using MediQueue.Application.Interfaces;
using MediQueue.Application.Invoices.Commands;
using MediQueue.Domain.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MediQueue.Infrastructure.ExternalServices;

public class InvoiceOverdueJob
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<InvoiceOverdueJob> _logger;

    public InvoiceOverdueJob(IServiceScopeFactory scopeFactory, ILogger<InvoiceOverdueJob> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    public Task ExecuteAsync() => ExecuteAsync(CancellationToken.None);

    public async Task ExecuteAsync(CancellationToken ct)
    {
        await TenantBackgroundJobRunner.ForEachActiveTenantAsync(
            _scopeFactory,
            _logger,
            nameof(InvoiceOverdueJob),
            async (sp, token) =>
            {
                var sender = sp.GetRequiredService<ISender>();
                await sender.Send(new UpdateInvoiceStatusToOverdueCommand(), token);
            },
            ct);
    }
}

internal static class TenantBackgroundJobRunner
{
    public static async Task ForEachActiveTenantAsync(
        IServiceScopeFactory scopeFactory,
        ILogger logger,
        string jobName,
        Func<IServiceProvider, CancellationToken, Task> action,
        CancellationToken ct = default)
    {
        using var discoveryScope = scopeFactory.CreateScope();
        var tenantRepo = discoveryScope.ServiceProvider.GetRequiredService<ITenantRepository>();
        var tenants = await tenantRepo.GetAllAsync(ct);

        var activeTenants = tenants
            .Where(t => !t.IsDeleted && t.IsActive)
            .ToList();

        foreach (var tenant in activeTenants)
        {
            ct.ThrowIfCancellationRequested();

            try
            {
                using var tenantScope = scopeFactory.CreateScope();
                var setter = tenantScope.ServiceProvider.GetRequiredService<ITenantContextSetter>();
                setter.SetVerifiedTenant(tenant, TenantResolutionSource.ExplicitHost);

                await action(tenantScope.ServiceProvider, ct);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogError(
                    ex,
                    "Background job {JobName} failed for TenantId={TenantId}. Continuing with remaining tenants.",
                    jobName,
                    tenant.Id);
            }
        }
    }
}
