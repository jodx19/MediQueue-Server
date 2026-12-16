using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using MediQueue.IntegrationTests.Infrastructure;
using Xunit;

namespace MediQueue.IntegrationTests.Api;

public class AppointmentsControllerTests : IClassFixture<TestWebAppFactory>
{
    private readonly TestWebAppFactory _factory;

    public AppointmentsControllerTests(TestWebAppFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task GetAppointments_AsAdmin_Returns200()
    {
        var client = _factory.CreateAuthenticatedClient("Admin");
        var response = await client.GetAsync("/api/appointments?page=1&size=10");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task GetAppointments_Unauthenticated_Returns401()
    {
        var client = _factory.CreateClient();
        var response = await client.GetAsync("/api/appointments?page=1&size=10");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task GetAppointments_AsPatient_Returns403()
    {
        var client = _factory.CreateAuthenticatedClient("Patient");
        var response = await client.GetAsync("/api/appointments?page=1&size=10");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task CreateAppointment_AsAdmin_Returns422_WhenInvalid()
    {
        var client = _factory.CreateAuthenticatedClient("Admin");
        var payload = new { }; // Missing required fields

        var response = await client.PostAsJsonAsync("/api/appointments", payload);

        // FluentValidation ValidationException maps to 422 UnprocessableEntity globally.
        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
    }

    [Fact]
    public async Task GetAppointmentById_Unauthenticated_Returns401()
    {
        var client = _factory.CreateClient();
        var response = await client.GetAsync($"/api/appointments/{Guid.NewGuid()}");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task CancelAppointment_AsReceptionist_Returns422_WhenAppointmentNotFound()
    {
        var client = _factory.CreateAuthenticatedClient("Receptionist");
        var unknownId = Guid.NewGuid();
        // Route id and body AppointmentId must match to reach CancelAppointmentCommandHandler.
        var payload = new { AppointmentId = unknownId, Reason = "Patient cancelled the appointment" };

        var response = await client.PostAsJsonAsync(
            $"/api/appointments/{unknownId}/cancel", payload);

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await response.Content.ReadAsStringAsync()).Should().Contain("was not found");
    }

    [Fact]
    public async Task CancelAppointment_AsReceptionist_Returns400_WhenRouteAndBodyIdMismatch()
    {
        var client = _factory.CreateAuthenticatedClient("Receptionist");
        var payload = new { AppointmentId = Guid.NewGuid(), Reason = "Patient cancelled the appointment" };

        var response = await client.PostAsJsonAsync($"/api/appointments/{Guid.NewGuid()}/cancel", payload);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("ID mismatch");
    }

    [Theory]
    [InlineData("Admin")]
    [InlineData("Receptionist")]
    public async Task ConfirmAppointment_WithAllowedRole_Returns422_WhenAppointmentNotFound(string role)
    {
        // Confirm uses PUT and AdminOrReceptionist per agreed release authorization rules.
        var client = _factory.CreateAuthenticatedClient(role);
        var response = await client.PutAsync(
            $"/api/appointments/{Guid.NewGuid()}/confirm", null);

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await response.Content.ReadAsStringAsync()).Should().Contain("was not found");
    }

    [Theory]
    [InlineData("Doctor")]
    [InlineData("Patient")]
    public async Task ConfirmAppointment_WithDeniedRole_Returns403(string role)
    {
        var client = _factory.CreateAuthenticatedClient(role);
        var response = await client.PutAsync(
            $"/api/appointments/{Guid.NewGuid()}/confirm", null);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task ConfirmAppointment_Unauthenticated_Returns401()
    {
        var client = _factory.CreateClient();
        var response = await client.PutAsync(
            $"/api/appointments/{Guid.NewGuid()}/confirm", null);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Receptionist_RemainsForbidden_OnUnrelatedAdminOnlyEndpoint()
    {
        var client = _factory.CreateAuthenticatedClient("Receptionist");
        var response = await client.GetAsync("/api/audit-logs");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }
}
