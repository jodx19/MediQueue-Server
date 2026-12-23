using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using MediQueue.API.Hubs;
using MediQueue.API.Services;
using MediQueue.Application.Interfaces;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MediQueue.IntegrationTests.Api;

public class ClinicHubSecurityTests
{
    private static readonly Guid TenantA = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid TenantB = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid DoctorA = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private static readonly Guid DoctorB = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
    private static readonly Guid PatientA = Guid.Parse("cccccccc-cccc-cccc-cccc-cccccccccccc");
    private static readonly Guid PatientB = Guid.Parse("dddddddd-dddd-dddd-dddd-dddddddddddd");
    private static readonly Guid VisitA = Guid.Parse("eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee");

    [Fact]
    public async Task OnConnectedAsync_ValidTenant_JoinsTenantScopedGroup()
    {
        var (hub, context, groups, _) = CreateHub(BuildUser(TenantA, "Receptionist"));

        await hub.OnConnectedAsync();

        context.Aborted.Should().BeFalse();
        groups.Added.Should().ContainSingle().Which.Group.Should().Be($"tenant:{TenantA}");
    }

    [Theory]
    [InlineData(null, "Doctor")]
    [InlineData("", "Doctor")]
    [InlineData("not-a-guid", "Doctor")]
    [InlineData("00000000-0000-0000-0000-000000000000", "Doctor")]
    public async Task OnConnectedAsync_MissingOrInvalidTenantId_AbortsConnection(string? tenantClaim, string role)
    {
        var claims = new List<Claim> { new(ClaimTypes.Role, role) };
        if (tenantClaim is not null)
            claims.Add(new Claim("TenantId", tenantClaim));

        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, "Test"));
        var (hub, context, groups, _) = CreateHub(principal);

        await hub.OnConnectedAsync();

        context.Aborted.Should().BeTrue();
        groups.Added.Should().BeEmpty();
    }

    [Fact]
    public async Task OnConnectedAsync_SuperAdmin_AbortsConnectionEvenWithLegacyTenantClaim()
    {
        var (hub, context, groups, _) = CreateHub(BuildUser(TenantA, "SuperAdmin"));

        await hub.OnConnectedAsync();

        context.Aborted.Should().BeTrue();
        groups.Added.Should().BeEmpty();
    }

    [Fact]
    public async Task JoinDoctorGroup_MatchingDoctorClaim_JoinsTenantScopedDoctorGroup()
    {
        var (hub, _, groups, _) = CreateHub(BuildUser(TenantA, "Doctor", doctorId: DoctorA));

        await hub.JoinDoctorGroup(DoctorA.ToString());

        groups.Added.Should().ContainSingle()
            .Which.Group.Should().Be($"tenant:{TenantA}:doctor:{DoctorA}");
    }

    [Fact]
    public async Task JoinDoctorGroup_MismatchedDoctorId_ThrowsHubException()
    {
        var (hub, _, groups, _) = CreateHub(BuildUser(TenantA, "Doctor", doctorId: DoctorA));

        var act = () => hub.JoinDoctorGroup(DoctorB.ToString());

        await act.Should().ThrowAsync<HubException>();
        groups.Added.Should().BeEmpty();
    }

    [Fact]
    public async Task JoinDoctorGroup_NonDoctorRole_ThrowsHubException()
    {
        var (hub, _, groups, _) = CreateHub(BuildUser(TenantA, "Patient", patientId: PatientA));

        var act = () => hub.JoinDoctorGroup(DoctorA.ToString());

        await act.Should().ThrowAsync<HubException>();
        groups.Added.Should().BeEmpty();
    }

    [Fact]
    public async Task JoinDoctorGroup_InvalidGuid_ThrowsHubException()
    {
        var (hub, _, groups, _) = CreateHub(BuildUser(TenantA, "Doctor", doctorId: DoctorA));

        var act = () => hub.JoinDoctorGroup("invalid");

        await act.Should().ThrowAsync<HubException>();
        groups.Added.Should().BeEmpty();
    }

    [Fact]
    public async Task JoinPatientGroup_MatchingPatientClaim_JoinsTenantScopedPatientGroup()
    {
        var (hub, _, groups, _) = CreateHub(BuildUser(TenantA, "Patient", patientId: PatientA));

        await hub.JoinPatientGroup(PatientA.ToString());

        groups.Added.Should().ContainSingle()
            .Which.Group.Should().Be($"tenant:{TenantA}:patient:{PatientA}");
    }

    [Fact]
    public async Task JoinPatientGroup_MismatchedPatientId_ThrowsHubException()
    {
        var (hub, _, groups, _) = CreateHub(BuildUser(TenantA, "Patient", patientId: PatientA));

        var act = () => hub.JoinPatientGroup(PatientB.ToString());

        await act.Should().ThrowAsync<HubException>();
        groups.Added.Should().BeEmpty();
    }

    [Fact]
    public async Task JoinPatientGroup_DoctorCannotJoinPatientGroup()
    {
        var (hub, _, groups, _) = CreateHub(BuildUser(TenantA, "Doctor", doctorId: DoctorA));

        var act = () => hub.JoinPatientGroup(PatientA.ToString());

        await act.Should().ThrowAsync<HubException>();
        groups.Added.Should().BeEmpty();
    }

    [Fact]
    public async Task JoinAdminGroup_AdminRole_JoinsTenantScopedAdminGroup()
    {
        var (hub, _, groups, _) = CreateHub(BuildUser(TenantA, "Admin"));

        await hub.JoinAdminGroup();

        groups.Added.Should().ContainSingle()
            .Which.Group.Should().Be($"tenant:{TenantA}:admin");
    }

    [Fact]
    public async Task JoinAdminGroup_NonAdminRole_ThrowsHubException()
    {
        var (hub, _, groups, _) = CreateHub(BuildUser(TenantA, "Doctor", doctorId: DoctorA));

        var act = () => hub.JoinAdminGroup();

        await act.Should().ThrowAsync<HubException>();
        groups.Added.Should().BeEmpty();
    }

    [Fact]
    public async Task LeaveGroup_OwnTenantSubGroup_Allowed()
    {
        var (hub, _, groups, _) = CreateHub(BuildUser(TenantA, "Doctor", doctorId: DoctorA));
        var group = $"tenant:{TenantA}:doctor:{DoctorA}";

        await hub.LeaveGroup(group);

        groups.Removed.Should().ContainSingle().Which.Group.Should().Be(group);
    }

    [Theory]
    [InlineData("admin")]
    [InlineData("tenant:11111111-1111-1111-1111-111111111111")]
    [InlineData("tenant:22222222-2222-2222-2222-222222222222:doctor:bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb")]
    [InlineData("patient:dddddddd-dddd-dddd-dddd-dddddddddddd")]
    public async Task LeaveGroup_DisallowedOrCrossTenantGroup_ThrowsHubException(string groupName)
    {
        var (hub, _, groups, _) = CreateHub(BuildUser(TenantA, "Doctor", doctorId: DoctorA));

        var act = () => hub.LeaveGroup(groupName);

        await act.Should().ThrowAsync<HubException>();
        groups.Removed.Should().BeEmpty();
    }

    [Fact]
    public async Task NotifyPrescriptionReady_Doctor_TargetsTenantScopedPatientGroup()
    {
        var (hub, _, _, clients) = CreateHub(BuildUser(TenantA, "Doctor", doctorId: DoctorA));

        await hub.NotifyPrescriptionReady(PatientA, VisitA);

        clients.Sent.Should().ContainSingle();
        clients.Sent[0].Group.Should().Be($"tenant:{TenantA}:patient:{PatientA}");
        clients.Sent[0].Method.Should().Be("NotifyPrescriptionReady");
    }

    [Theory]
    [InlineData("Patient")]
    [InlineData("Receptionist")]
    public async Task NotifyPrescriptionReady_UnauthorizedRole_ThrowsHubException(string role)
    {
        var (hub, _, _, clients) = CreateHub(BuildUser(TenantA, role, patientId: PatientA));

        var act = () => hub.NotifyPrescriptionReady(PatientB, VisitA);

        await act.Should().ThrowAsync<HubException>();
        clients.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task SignalRRealtimeService_ScopesAllGroupsToTenantNamespace()
    {
        var hubContext = new FakeHubContext();
        var service = new SignalRRealtimeService(hubContext, new FakeTenantContext(TenantA));

        await service.SendToPatientAsync(PatientA, "Evt1", new { ok = true });
        await service.SendToDoctorAsync(DoctorA, "Evt2", new { ok = true });
        await service.NotifySlotUpdatedAsync(DoctorA, new DateOnly(2026, 12, 23));
        await service.NotifyPrescriptionReadyAsync(PatientA, VisitA);
        await service.BroadcastAsync("Evt3", new { ok = true });
        await service.NotifyAppointmentCancelledAsync(VisitA, "test");
        await service.SendToGroupAsync("custom", "Evt4", new { ok = true });
        await service.SendToGroupAsync($"tenant:{TenantB}:admin", "ShouldBeBlocked", new { ok = false });

        var sentGroups = hubContext.FakeClients.Sent.ConvertAll(s => s.Group);
        sentGroups.Should().BeEquivalentTo(new[]
        {
            $"tenant:{TenantA}:patient:{PatientA}",
            $"tenant:{TenantA}:doctor:{DoctorA}",
            $"tenant:{TenantA}:doctor:{DoctorA}",
            $"tenant:{TenantA}",
            $"tenant:{TenantA}:patient:{PatientA}",
            $"tenant:{TenantA}",
            $"tenant:{TenantA}",
            $"tenant:{TenantA}:custom"
        });
        sentGroups.Should().NotContain(g => g.Contains(TenantB.ToString()));
    }

    [Fact]
    public async Task SignalRRealtimeService_EmptyTenantContext_DoesNotSendAnything()
    {
        var hubContext = new FakeHubContext();
        var service = new SignalRRealtimeService(hubContext, new FakeTenantContext(Guid.Empty));

        await service.SendToPatientAsync(PatientA, "Evt1", new { });
        await service.SendToDoctorAsync(DoctorA, "Evt2", new { });
        await service.NotifySlotUpdatedAsync(DoctorA, new DateOnly(2026, 12, 23));
        await service.NotifyPrescriptionReadyAsync(PatientA, VisitA);
        await service.BroadcastAsync("Evt3", new { });
        await service.NotifyAppointmentCancelledAsync(VisitA, "test");
        await service.SendToGroupAsync("admin", "Evt4", new { });

        hubContext.FakeClients.Sent.Should().BeEmpty();
    }

    // ── Helpers & Fakes ──────────────────────────────────────────────────────

    private static ClaimsPrincipal BuildUser(
        Guid tenantId,
        string role,
        Guid? doctorId = null,
        Guid? patientId = null)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString()),
            new(ClaimTypes.Role, role),
            new("TenantId", tenantId.ToString())
        };
        if (doctorId.HasValue)
            claims.Add(new Claim("DoctorId", doctorId.Value.ToString()));
        if (patientId.HasValue)
            claims.Add(new Claim("PatientId", patientId.Value.ToString()));

        return new ClaimsPrincipal(new ClaimsIdentity(claims, "Test"));
    }

    private static (ClinicHub Hub, FakeHubCallerContext Context, FakeGroupManager Groups, FakeHubClients Clients)
        CreateHub(ClaimsPrincipal user)
    {
        var context = new FakeHubCallerContext(user);
        var groups = new FakeGroupManager();
        var clients = new FakeHubClients();
        var hub = new ClinicHub(NullLogger<ClinicHub>.Instance)
        {
            Context = context,
            Groups = groups,
            Clients = clients
        };
        return (hub, context, groups, clients);
    }

    private sealed class FakeTenantContext(Guid tenantId) : ITenantContext
    {
        public Guid TenantId { get; } = tenantId;
        public string Subdomain => "clinic-a";
        public bool HasTenant => TenantId != Guid.Empty;
        public TenantResolutionSource Source => TenantResolutionSource.ExplicitHost;
        public MediQueue.Domain.Entities.Tenant? VerifiedTenant => null;
    }

    private sealed class FakeHubCallerContext(ClaimsPrincipal user) : HubCallerContext
    {
        public bool Aborted { get; private set; }
        public override string ConnectionId => "conn-1";
        public override string? UserIdentifier => user.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        public override ClaimsPrincipal? User => user;
        public override IDictionary<object, object?> Items { get; } = new Dictionary<object, object?>();
        public override IFeatureCollection Features { get; } = new FeatureCollection();
        public override CancellationToken ConnectionAborted => CancellationToken.None;
        public override void Abort() => Aborted = true;
    }

    private sealed class FakeGroupManager : IGroupManager
    {
        public List<(string ConnectionId, string Group)> Added { get; } = new();
        public List<(string ConnectionId, string Group)> Removed { get; } = new();

        public Task AddToGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default)
        {
            Added.Add((connectionId, groupName));
            return Task.CompletedTask;
        }

        public Task RemoveFromGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default)
        {
            Removed.Add((connectionId, groupName));
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingClientProxy(string group, List<(string Group, string Method, object?[] Args)> sent) : IClientProxy
    {
        public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default)
        {
            sent.Add((group, method, args));
            return Task.CompletedTask;
        }
    }

    private sealed class FakeHubClients : IHubCallerClients, IHubClients
    {
        public List<(string Group, string Method, object?[] Args)> Sent { get; } = new();
        public IClientProxy All => throw new NotSupportedException("Clients.All must never be called.");
        public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => throw new NotSupportedException();
        public IClientProxy Caller => new RecordingClientProxy("caller", Sent);
        public IClientProxy Client(string connectionId) => new RecordingClientProxy($"client:{connectionId}", Sent);
        public IClientProxy Clients(IReadOnlyList<string> connectionIds) => throw new NotSupportedException();
        public IClientProxy Group(string groupName) => new RecordingClientProxy(groupName, Sent);
        public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => new RecordingClientProxy(groupName, Sent);
        public IClientProxy Groups(IReadOnlyList<string> groupNames) => throw new NotSupportedException();
        public IClientProxy Others => throw new NotSupportedException();
        public IClientProxy OthersInGroup(string groupName) => new RecordingClientProxy(groupName, Sent);
        public IClientProxy User(string userId) => throw new NotSupportedException();
        public IClientProxy Users(IReadOnlyList<string> userIds) => throw new NotSupportedException();
    }

    private sealed class FakeHubContext : IHubContext<ClinicHub>
    {
        public FakeHubClients FakeClients { get; } = new();
        public IHubClients Clients => FakeClients;
        public IGroupManager Groups { get; } = new FakeGroupManager();
    }
}
