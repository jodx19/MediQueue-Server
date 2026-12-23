using System.Threading;
using System.Threading.Tasks;
using MediatR;
using MediQueue.Application.Appointments.Commands;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MediQueue.Infrastructure.ExternalServices;

public class MissedAppointmentJob
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<MissedAppointmentJob> _logger;

    public MissedAppointmentJob(IServiceScopeFactory scopeFactory, ILogger<MissedAppointmentJob> logger)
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
            nameof(MissedAppointmentJob),
            async (sp, token) =>
            {
                var sender = sp.GetRequiredService<ISender>();
                await sender.Send(new ProcessMissedAppointmentsCommand(), token);
            },
            ct);
    }
}
