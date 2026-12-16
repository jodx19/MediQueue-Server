using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using MediQueue.IntegrationTests.Infrastructure;
using Xunit;

namespace MediQueue.IntegrationTests.Api;

public class AuthControllerTests : IClassFixture<TestWebAppFactory>
{
    private readonly HttpClient _client;
    private readonly TestWebAppFactory _factory;

    public AuthControllerTests(TestWebAppFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    [Fact]
    public async Task Login_WithMissingFields_ShouldReturn422()
    {
        var response = await _client.PostAsJsonAsync("/api/auth/login", new { });

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
    }

    [Fact]
    public async Task Login_WithWrongPassword_ShouldReturn401()
    {
        var payload = new { Email = "admin@mediqueue.com", Password = "WrongPassword123!" };
        var response = await _client.PostAsJsonAsync("/api/auth/login", payload);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task PatientLogin_WithWrongDob_ShouldReturn401()
    {
        var payload = new { MRN = "MRN-001", DateOfBirth = "1990-01-01" };
        var response = await _client.PostAsJsonAsync("/api/auth/patient-login", payload);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task RefreshToken_WithInvalidToken_ShouldReturn401()
    {
        var payload = new { Token = "invalid-jwt", RefreshToken = "invalid-refresh" };
        var response = await _client.PostAsJsonAsync("/api/auth/refresh-token", payload);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task GetCurrentUser_WithoutAuth_ShouldReturn401()
    {
        var response = await _client.GetAsync("/api/auth/me");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task GetCurrentUser_WithAdminRole_ShouldReturn200()
    {
        var authClient = _factory.CreateAuthenticatedClient("Admin");
        var response = await authClient.GetAsync("/api/auth/me");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task GetCurrentUser_WithPatientRole_ShouldReturn200()
    {
        var authClient = _factory.CreateAuthenticatedClient("Patient");
        var response = await authClient.GetAsync("/api/auth/me");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task GetCurrentUser_ReturnsApiResponseEnvelopeWithCurrentUserClaims()
    {
        var adminClient = _factory.CreateAuthenticatedClient("Admin");
        var adminResponse = await adminClient.GetAsync("/api/auth/me");
        adminResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        var adminEnvelope = await adminResponse.Content.ReadFromJsonAsync<JsonElement>();
        adminEnvelope.GetProperty("isSuccess").GetBoolean().Should().BeTrue();
        var adminData = adminEnvelope.GetProperty("data");
        adminData.GetProperty("userId").GetGuid().Should().NotBeEmpty();
        adminData.GetProperty("username").GetString().Should().Be("test-admin@mediqueue.com");
        adminData.GetProperty("role").GetString().Should().Be("Admin");
        adminData.GetProperty("tenantId").GetGuid().Should().NotBeEmpty();

        var patientClient = _factory.CreateAuthenticatedClient("Patient");
        var patientResponse = await patientClient.GetAsync("/api/auth/me");
        patientResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        var patientEnvelope = await patientResponse.Content.ReadFromJsonAsync<JsonElement>();
        patientEnvelope.GetProperty("isSuccess").GetBoolean().Should().BeTrue();
        var patientData = patientEnvelope.GetProperty("data");
        patientData.GetProperty("userId").GetGuid().Should().NotBeEmpty();
        patientData.GetProperty("username").GetString().Should().Be("test-patient@mediqueue.com");
        patientData.GetProperty("role").GetString().Should().Be("Patient");
        patientData.GetProperty("tenantId").GetGuid().Should().NotBeEmpty();
    }
}
