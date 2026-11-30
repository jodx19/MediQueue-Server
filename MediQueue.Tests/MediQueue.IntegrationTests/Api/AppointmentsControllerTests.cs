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
    public async Task CreateAppointment_AsAdmin_Returns400_WhenInvalid()
    {
        var client = _factory.CreateAuthenticatedClient("Admin");
        var payload = new { }; // Missing required fields

        var response = await client.PostAsJsonAsync("/api/appointments", payload);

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
        // Route id and body id must match, otherwise the controller returns "ID mismatch" before the handler runs.
        var payload = new { AppointmentId = unknownId, Reason = "Patient cancelled the visit" };

        var response = await client.PostAsJsonAsync($"/api/appointments/{unknownId}/cancel", payload);

        // The handler returns Result.Failure("... was not found."), which the controller maps to 422.
        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await response.Content.ReadAsStringAsync()).Should().Contain("was not found");
    }

    [Fact]
    public async Task ConfirmAppointment_AsAdmin_Returns422_WhenAppointmentNotFound()
    {
        // The confirm route is PUT and AdminOnly in the current API.
        var client = _factory.CreateAuthenticatedClient("Admin");
        var response = await client.PutAsync(
            $"/api/appointments/{Guid.NewGuid()}/confirm", null);

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await response.Content.ReadAsStringAsync()).Should().Contain("was not found");
    }

    [Theory]
    [InlineData("Receptionist")]
    [InlineData("Doctor")]
    [InlineData("Patient")]
    public async Task ConfirmAppointment_WithRoleOutsideAdminOnlyPolicy_Returns403(string role)
    {
        // The AdminOnly policy requires the Admin role, so every other role must be forbidden.
        var client = _factory.CreateAuthenticatedClient(role);
        var response = await client.PutAsync($"/api/appointments/{Guid.NewGuid()}/confirm", null);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }
}
