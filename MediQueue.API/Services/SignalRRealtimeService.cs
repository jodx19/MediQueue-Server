using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.SignalR;
using MediQueue.Application.Interfaces;
using MediQueue.API.Hubs;

namespace MediQueue.API.Services;

public class SignalRRealtimeService : IRealtimeService
{
    private readonly IHubContext<ClinicHub> _hubContext;
    private readonly ITenantContext _tenantContext;

    public SignalRRealtimeService(
        IHubContext<ClinicHub> hubContext,
        ITenantContext tenantContext)
    {
        _hubContext = hubContext;
        _tenantContext = tenantContext;
    }

    // SignalR group name that scopes every connection to its tenant.
    // Populated by ClinicHub.OnConnectedAsync from the "TenantId" JWT claim.
    private string TenantGroup => ClinicHub.TenantGroup(_tenantContext.TenantId);

    public async Task SendToPatientAsync(Guid patientId, string eventName, object data)
    {
        if (_tenantContext.TenantId == Guid.Empty) return;

        await _hubContext.Clients
            .Group(ClinicHub.PatientGroup(_tenantContext.TenantId, patientId))
            .SendAsync(eventName, data);
    }

    public async Task SendToDoctorAsync(Guid doctorId, string eventName, object data)
    {
        if (_tenantContext.TenantId == Guid.Empty) return;

        await _hubContext.Clients
            .Group(ClinicHub.DoctorGroup(_tenantContext.TenantId, doctorId))
            .SendAsync(eventName, data);
    }

    public async Task SendToGroupAsync(string groupName, string eventName, object data)
    {
        if (_tenantContext.TenantId == Guid.Empty || string.IsNullOrWhiteSpace(groupName)) return;

        var tenantGroup = TenantGroup;
        var tenantPrefix = $"{tenantGroup}:";

        string scopedGroup;
        if (string.Equals(groupName, tenantGroup, StringComparison.OrdinalIgnoreCase) ||
            groupName.StartsWith(tenantPrefix, StringComparison.OrdinalIgnoreCase))
        {
            scopedGroup = groupName;
        }
        else if (groupName.StartsWith("tenant:", StringComparison.OrdinalIgnoreCase))
        {
            // Refuse cross-tenant targeting
            return;
        }
        else
        {
            scopedGroup = $"{tenantPrefix}{groupName}";
        }

        await _hubContext.Clients.Group(scopedGroup).SendAsync(eventName, data);
    }

    public async Task BroadcastAsync(string eventName, object data)
    {
        // Cross-tenant isolation: never Clients.All. Only the current tenant's
        // SignalR group receives the broadcast. Group membership is assigned in
        // ClinicHub.OnConnectedAsync from the JWT "TenantId" claim.
        if (_tenantContext.TenantId != Guid.Empty)
        {
            await _hubContext.Clients
                .Group(TenantGroup)
                .SendAsync(eventName, data);
        }
    }

    public async Task NotifySlotUpdatedAsync(Guid doctorId, DateOnly date)
    {
        if (_tenantContext.TenantId == Guid.Empty) return;

        // Both doctor-scoped and clinic-wide notifications stay strictly inside
        // the current tenant's SignalR namespace.
        var tenantGroup = TenantGroup;
        var doctorGroup = ClinicHub.DoctorGroup(_tenantContext.TenantId, doctorId);
        var dateStr = date.ToString("yyyy-MM-dd");

        await _hubContext.Clients.Group(doctorGroup)
            .SendAsync("NotifySlotUpdated", doctorId, dateStr);
        await _hubContext.Clients.Group(tenantGroup)
            .SendAsync("NotifySlotUpdated", doctorId, dateStr);
    }

    public async Task NotifyPrescriptionReadyAsync(Guid patientId, Guid visitId)
    {
        if (_tenantContext.TenantId == Guid.Empty) return;

        await _hubContext.Clients
            .Group(ClinicHub.PatientGroup(_tenantContext.TenantId, patientId))
            .SendAsync("NotifyPrescriptionReady", patientId, visitId);
    }

    public async Task NotifyAppointmentCancelledAsync(Guid appointmentId, string reason)
    {
        // Cross-tenant isolation: restrict to current tenant's group only.
        if (_tenantContext.TenantId != Guid.Empty)
        {
            await _hubContext.Clients
                .Group(TenantGroup)
                .SendAsync("NotifyAppointmentCancelled", appointmentId, reason);
        }
    }
}
