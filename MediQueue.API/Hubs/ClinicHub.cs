// e:\ITI\MY-Projects\MediQueue EMR Clinic System\MediQueue.Server\MediQueue.API\Hubs\ClinicHub.cs
using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;

namespace MediQueue.API.Hubs;

[Authorize]
public class ClinicHub : Hub
{
    private readonly ILogger<ClinicHub> _logger;

    public ClinicHub(ILogger<ClinicHub> logger)
    {
        _logger = logger;
    }

    public static string TenantGroup(Guid tenantId) => $"tenant:{tenantId}";
    public static string DoctorGroup(Guid tenantId, Guid doctorId) => $"tenant:{tenantId}:doctor:{doctorId}";
    public static string PatientGroup(Guid tenantId, Guid patientId) => $"tenant:{tenantId}:patient:{patientId}";
    public static string AdminGroup(Guid tenantId) => $"tenant:{tenantId}:admin";

    private bool TryGetTenantId(out Guid tenantId)
    {
        var raw = Context.User?.FindFirst("TenantId")?.Value;
        return Guid.TryParse(raw, out tenantId) && tenantId != Guid.Empty;
    }

    private string? GetRole() => Context.User?.FindFirst(ClaimTypes.Role)?.Value;

    private bool TryGetClaimGuid(string claimName, string altClaimName, out Guid value)
    {
        var raw = Context.User?.FindFirst(claimName)?.Value
               ?? Context.User?.FindFirst(altClaimName)?.Value;
        return Guid.TryParse(raw, out value) && value != Guid.Empty;
    }

    public override async Task OnConnectedAsync()
    {
        var connectionId = Context.ConnectionId;
        var userId = Context.UserIdentifier ?? "anonymous";

        // Multi-tenant isolation: assign each connection to its tenant-scoped
        // SignalR group so broadcasts never leak cross-tenant. The "TenantId"
        // claim is emitted by TokenService.GenerateJwtToken (PascalCase).
        if (!TryGetTenantId(out var tenantId) ||
            string.Equals(GetRole(), "SuperAdmin", StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogWarning(
                "SignalR connection rejected: missing or invalid TenantId claim. ConnectionId={ConnectionId}, UserId={UserId}",
                connectionId, userId);
            Context.Abort();
            return;
        }

        await Groups.AddToGroupAsync(
            Context.ConnectionId,
            TenantGroup(tenantId));

        _logger.LogInformation(
            "SignalR client connected. ConnectionId={ConnectionId}, UserId={UserId}, TenantId={TenantId}",
            connectionId, userId, tenantId);

        await base.OnConnectedAsync();
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        var connectionId = Context.ConnectionId;
        var userId = Context.UserIdentifier ?? "anonymous";

        var hasTenant = TryGetTenantId(out var tenantId);
        if (hasTenant)
        {
            await Groups.RemoveFromGroupAsync(
                Context.ConnectionId,
                TenantGroup(tenantId));
        }

        if (exception is not null)
        {
            _logger.LogWarning(exception,
                "SignalR client disconnected with error. ConnectionId={ConnectionId}, UserId={UserId}, TenantId={TenantId}",
                connectionId, userId, hasTenant ? tenantId.ToString() : "(none)");
        }
        else
        {
            _logger.LogInformation(
                "SignalR client disconnected gracefully. ConnectionId={ConnectionId}, UserId={UserId}, TenantId={TenantId}",
                connectionId, userId, hasTenant ? tenantId.ToString() : "(none)");
        }

        await base.OnDisconnectedAsync(exception);
    }

    public async Task JoinDoctorGroup(string doctorId)
    {
        if (!TryGetTenantId(out var tenantId))
            throw new HubException("Missing or invalid tenant context.");

        if (!Guid.TryParse(doctorId, out var requestedDoctorId) || requestedDoctorId == Guid.Empty)
            throw new HubException("Invalid doctor identifier.");

        var role = GetRole();
        if (!string.Equals(role, "Doctor", StringComparison.OrdinalIgnoreCase) ||
            !TryGetClaimGuid("DoctorId", "doctorId", out var claimDoctorId) ||
            claimDoctorId != requestedDoctorId)
        {
            _logger.LogWarning(
                "SignalR JoinDoctorGroup denied. UserId={UserId}, TenantId={TenantId}, Role={Role}",
                Context.UserIdentifier ?? "anonymous", tenantId, role ?? "(none)");
            throw new HubException("Unauthorized to join doctor group.");
        }

        await Groups.AddToGroupAsync(Context.ConnectionId, DoctorGroup(tenantId, requestedDoctorId));
    }

    public async Task JoinPatientGroup(string patientId)
    {
        if (!TryGetTenantId(out var tenantId))
            throw new HubException("Missing or invalid tenant context.");

        if (!Guid.TryParse(patientId, out var requestedPatientId) || requestedPatientId == Guid.Empty)
            throw new HubException("Invalid patient identifier.");

        var role = GetRole();
        if (!string.Equals(role, "Patient", StringComparison.OrdinalIgnoreCase) ||
            !TryGetClaimGuid("PatientId", "patientId", out var claimPatientId) ||
            claimPatientId != requestedPatientId)
        {
            _logger.LogWarning(
                "SignalR JoinPatientGroup denied. UserId={UserId}, TenantId={TenantId}, Role={Role}",
                Context.UserIdentifier ?? "anonymous", tenantId, role ?? "(none)");
            throw new HubException("Unauthorized to join patient group.");
        }

        await Groups.AddToGroupAsync(Context.ConnectionId, PatientGroup(tenantId, requestedPatientId));
    }

    public async Task JoinAdminGroup()
    {
        if (!TryGetTenantId(out var tenantId))
            throw new HubException("Missing or invalid tenant context.");

        var role = GetRole();
        if (!string.Equals(role, "Admin", StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogWarning(
                "SignalR JoinAdminGroup denied. UserId={UserId}, TenantId={TenantId}, Role={Role}",
                Context.UserIdentifier ?? "anonymous", tenantId, role ?? "(none)");
            throw new HubException("Unauthorized to join admin group.");
        }

        await Groups.AddToGroupAsync(Context.ConnectionId, AdminGroup(tenantId));
    }

    public async Task LeaveGroup(string groupName)
    {
        if (!TryGetTenantId(out var tenantId))
            throw new HubException("Missing or invalid tenant context.");

        if (string.IsNullOrWhiteSpace(groupName))
            throw new HubException("Invalid group name.");

        var tenantPrefix = $"{TenantGroup(tenantId)}:";
        if (!groupName.StartsWith(tenantPrefix, StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogWarning(
                "SignalR LeaveGroup denied for non-tenant group. UserId={UserId}, TenantId={TenantId}",
                Context.UserIdentifier ?? "anonymous", tenantId);
            throw new HubException("Unauthorized to leave the specified group.");
        }

        await Groups.RemoveFromGroupAsync(Context.ConnectionId, groupName);
    }

    public async Task NotifyAppointmentConfirmed(Guid appointmentId, string patientName)
    {
        if (!TryGetTenantId(out var tenantId)) return;
        await Clients.Group(TenantGroup(tenantId))
            .SendAsync("NotifyAppointmentConfirmed", appointmentId, patientName);
    }

    public async Task NotifyAppointmentCancelled(Guid appointmentId, string reason)
    {
        if (!TryGetTenantId(out var tenantId)) return;
        await Clients.Group(TenantGroup(tenantId))
            .SendAsync("NotifyAppointmentCancelled", appointmentId, reason);
    }

    public async Task NotifyAppointmentRescheduled(Guid appointmentId, DateTime newDateTime)
    {
        if (!TryGetTenantId(out var tenantId)) return;
        await Clients.Group(TenantGroup(tenantId))
            .SendAsync("NotifyAppointmentRescheduled", appointmentId, newDateTime);
    }

    public async Task NotifySlotUpdated(Guid doctorId, DateOnly date)
    {
        if (!TryGetTenantId(out var tenantId)) return;
        await Clients.Group(TenantGroup(tenantId))
            .SendAsync("NotifySlotUpdated", doctorId, date.ToString("yyyy-MM-dd"));
    }

    public async Task NotifyPrescriptionReady(Guid patientId, Guid visitId)
    {
        if (!TryGetTenantId(out var tenantId))
            throw new HubException("Missing or invalid tenant context.");

        var role = GetRole();
        if (!string.Equals(role, "Doctor", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(role, "Admin", StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogWarning(
                "SignalR NotifyPrescriptionReady denied. UserId={UserId}, TenantId={TenantId}, Role={Role}",
                Context.UserIdentifier ?? "anonymous", tenantId, role ?? "(none)");
            throw new HubException("Unauthorized to notify prescription readiness.");
        }

        await Clients.Group(PatientGroup(tenantId, patientId))
            .SendAsync("NotifyPrescriptionReady", patientId, visitId);
    }
}
