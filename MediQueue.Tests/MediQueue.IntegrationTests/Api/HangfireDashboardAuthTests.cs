using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;
using FluentAssertions;
using Hangfire;
using Hangfire.Dashboard;
using Hangfire.InMemory;
using Hangfire.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using MediQueue.API.Middleware;
using MediQueue.Infrastructure.Persistence.Context;
using Xunit;

namespace MediQueue.IntegrationTests.Api;

public class HangfireDashboardAuthTests
{
    [Theory]
    [InlineData(null, "StrongProdPass!123")]
    [InlineData("", "StrongProdPass!123")]
    [InlineData("   ", "StrongProdPass!123")]
    [InlineData("prod-hangfire-user", null)]
    [InlineData("prod-hangfire-user", "")]
    [InlineData("prod-hangfire-user", "   ")]
    [InlineData("<hangfire-admin-username>", "StrongProdPass!123")]
    [InlineData("prod-hangfire-user", "REPLACE_WITH_PASSWORD")]
    public async Task ProductionStartup_Fails_WhenHangfireCredentialsAreMissingWhitespaceOrPlaceholder(
        string? username,
        string? password)
    {
        await using var factory = new HangfireStartupTestFactory(
            Environments.Production,
            username,
            password);

        Action act = () => _ = factory.CreateClient();

        act.Should().Throw<Exception>(
            "Production startup must fail fast when Hangfire dashboard credentials are missing, whitespace, or placeholder");
    }

    [Fact]
    public async Task ProductionStartup_WithValidCredentials_Succeeds_RejectsDefaults_AndAcceptsConfiguredCredentials()
    {
        const string prodUser = "ops-hf-admin";
        const string prodPass = "V3ryStr0ng!HfPass#2026";

        await using var factory = new HangfireStartupTestFactory(
            Environments.Production,
            prodUser,
            prodPass);

        using var client = factory.CreateHttpsClient();

        // 1. Unauthenticated request is challenged with 401 Basic auth.
        using (var unauthRes = await client.GetAsync("/hangfire"))
        {
            unauthRes.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }

        // 2. Old default credentials must NOT be accepted in Production.
        foreach (var (u, p) in new[] { ("admin", "admin123!"), ("admin", "admin") })
        {
            using var defaultReq = CreateBasicRequest("/hangfire", u, p);
            using var defaultRes = await client.SendAsync(defaultReq);
            defaultRes.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }

        // 3. Configured Production credentials are accepted.
        using (var validReq = CreateBasicRequest("/hangfire", prodUser, prodPass))
        using (var validRes = await client.SendAsync(validReq))
        {
            validRes.StatusCode.Should().Be(HttpStatusCode.OK);
        }
    }

    [Fact]
    public async Task DevelopmentStartup_WithoutExplicitHangfireCredentials_RemainsCompatibleAndAllowsDashboard()
    {
        await using var factory = new HangfireStartupTestFactory(
            Environments.Development,
            username: null,
            password: null);

        using var client = factory.CreateClient();
        using var response = await client.GetAsync("/hangfire");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public void HangfireBasicAuthFilter_InProduction_RejectsEmptyFilterCredentialsAndOldDefaults()
    {
        var filterWithEmptyCreds = new HangfireBasicAuthFilter(string.Empty, string.Empty);

        var prodServices = new ServiceCollection()
            .AddSingleton<IWebHostEnvironment>(new StubWebHostEnvironment(Environments.Production))
            .BuildServiceProvider();

        // Even if someone supplies an empty Basic header ("Basic Og==" -> ":") or old defaults, empty filter credentials fail closed.
        foreach (var headerValue in new[]
                 {
                     "Basic Og==",
                     ToBasicHeader("admin", "admin123!"),
                     ToBasicHeader("admin", "admin")
                 })
        {
            var httpContext = new DefaultHttpContext { RequestServices = prodServices };
            httpContext.Request.Headers.Authorization = headerValue;
            var dashboardCtx = new AspNetCoreDashboardContext(new IsolatedJobStorage(), new DashboardOptions(), httpContext);

            filterWithEmptyCreds.Authorize(dashboardCtx).Should().BeFalse();
            httpContext.Response.StatusCode.Should().Be(StatusCodes.Status401Unauthorized);
        }

        // Configured filter accepts matching Production credentials and rejects defaults.
        var configuredFilter = new HangfireBasicAuthFilter("real-ops", "RealSecret#99");

        var wrongCtx = new DefaultHttpContext { RequestServices = prodServices };
        wrongCtx.Request.Headers.Authorization = ToBasicHeader("admin", "admin123!");
        configuredFilter.Authorize(new AspNetCoreDashboardContext(new IsolatedJobStorage(), new DashboardOptions(), wrongCtx))
            .Should().BeFalse();

        var okCtx = new DefaultHttpContext { RequestServices = prodServices };
        okCtx.Request.Headers.Authorization = ToBasicHeader("real-ops", "RealSecret#99");
        configuredFilter.Authorize(new AspNetCoreDashboardContext(new IsolatedJobStorage(), new DashboardOptions(), okCtx))
            .Should().BeTrue();
    }

    private static HttpRequestMessage CreateBasicRequest(string path, string username, string password)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, path);
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{password}"));
        req.Headers.Authorization = new AuthenticationHeaderValue("Basic", encoded);
        return req;
    }

    private static string ToBasicHeader(string username, string password)
        => "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{password}"));

    private sealed class StubWebHostEnvironment : IWebHostEnvironment
    {
        public StubWebHostEnvironment(string environmentName) => EnvironmentName = environmentName;
        public string EnvironmentName { get; set; }
        public string ApplicationName { get; set; } = "MediQueue.API";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;
        public string WebRootPath { get; set; } = AppContext.BaseDirectory;
        public Microsoft.Extensions.FileProviders.IFileProvider WebRootFileProvider { get; set; } = null!;
    }

    private sealed class HangfireStartupTestFactory : WebApplicationFactory<Program>
    {
        private readonly string _environmentName;
        private readonly string? _hangfireUser;
        private readonly string? _hangfirePass;
        private readonly string _dbName = $"MediQueueHf_{Guid.NewGuid():N}";

        public HangfireStartupTestFactory(string environmentName, string? username, string? password)
        {
            _environmentName = environmentName;
            _hangfireUser = username;
            _hangfirePass = password;
        }

        public HttpClient CreateHttpsClient()
            => CreateClient(new WebApplicationFactoryClientOptions
            {
                BaseAddress = new Uri("https://localhost"),
                AllowAutoRedirect = false
            });

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment(_environmentName);

            builder.UseSetting("JwtSettings:SecretKey", "TestSuperSecretKeyThatIsLongEnoughForHmacSha256!");
            builder.UseSetting("JwtSettings:Issuer", "MediQueueHfTest");
            builder.UseSetting("JwtSettings:Audience", "MediQueueHfTestClient");
            builder.UseSetting("JwtSettings:ExpiryMinutes", "60");
            builder.UseSetting("ConnectionStrings:DefaultConnection", "Server=(localdb)\\mssqllocaldb;Database=MediQueueHfTest;Trusted_Connection=true;");
            builder.UseSetting("ConnectionStrings:Redis", "");
            builder.UseSetting("AzureStorage:ConnectionString", "");
            builder.UseSetting("SeedingSettings:EnableSeeding", "false");

            builder.UseSetting("Hangfire:DashboardUsername", _hangfireUser);
            builder.UseSetting("Hangfire:DashboardPassword", _hangfirePass);

            builder.ConfigureAppConfiguration((_, config) =>
            {
                var overrides = new Dictionary<string, string?>
                {
                    ["JwtSettings:SecretKey"] = "TestSuperSecretKeyThatIsLongEnoughForHmacSha256!",
                    ["JwtSettings:Issuer"] = "MediQueueHfTest",
                    ["JwtSettings:Audience"] = "MediQueueHfTestClient",
                    ["JwtSettings:ExpiryMinutes"] = "60",
                    ["ConnectionStrings:DefaultConnection"] = "Server=(localdb)\\mssqllocaldb;Database=MediQueueHfTest;Trusted_Connection=true;",
                    ["ConnectionStrings:Redis"] = "",
                    ["AzureStorage:ConnectionString"] = "",
                    ["SeedingSettings:EnableSeeding"] = "false",
                    ["Hangfire:DashboardUsername"] = _hangfireUser,
                    ["Hangfire:DashboardPassword"] = _hangfirePass
                };
                config.AddInMemoryCollection(overrides);
            });

            builder.ConfigureServices(services =>
            {
                var descriptor = services.SingleOrDefault(
                    d => d.ServiceType == typeof(DbContextOptions<ClinicDbContext>));
                if (descriptor != null)
                    services.Remove(descriptor);

                services.RemoveAll<JobStorage>();
                services.RemoveAll<IGlobalConfiguration>();
                foreach (var h in services.Where(d =>
                             d.ServiceType == typeof(IHostedService)
                             && (d.ImplementationType?.Name.Contains("BackgroundJobServer") ?? false)).ToList())
                    services.Remove(h);

                var testStorage = new InMemoryStorage();
                services.AddSingleton<JobStorage>(testStorage);
                services.AddSingleton<IGlobalConfiguration>(_ => GlobalConfiguration.Configuration);
                GlobalConfiguration.Configuration.UseStorage(testStorage);

                foreach (var d in services.Where(d =>
                             d.ServiceType.IsGenericType
                             && d.ServiceType.Name.StartsWith("IDbContextOptionsConfiguration")
                             && d.ServiceType.GenericTypeArguments[0] == typeof(ClinicDbContext)).ToList())
                    services.Remove(d);

                services.AddDbContext<ClinicDbContext>(options =>
                {
                    options.UseInMemoryDatabase(_dbName);
                });
            });
        }
    }

    private sealed class IsolatedJobStorage : JobStorage
    {
        public override IMonitoringApi GetMonitoringApi() => throw new NotSupportedException();
        public override IStorageConnection GetConnection() => throw new NotSupportedException();
    }
}
