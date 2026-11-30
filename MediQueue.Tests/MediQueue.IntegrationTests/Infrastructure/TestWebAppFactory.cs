using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Hangfire;
using Hangfire.InMemory;
using MediQueue.Infrastructure.Persistence.Context;

namespace MediQueue.IntegrationTests.Infrastructure;

public class TestWebAppFactory : WebApplicationFactory<Program>
{
    // TEMPORARY diagnostics: record first-chance exceptions so CI can show why the host fails to start.
    static TestWebAppFactory()
    {
        AppDomain.CurrentDomain.FirstChanceException += (s, e) =>
        {
            try { System.IO.File.AppendAllText("/tmp/fce.txt", e.Exception.GetType().FullName + ": " + e.Exception.Message + "\n"); } catch { }
        };
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");

        // Settings read while the app registers its services must be supplied as host settings.
        builder.UseSetting("JwtSettings:SecretKey", "TestSuperSecretKeyThatIsLongEnoughForHmacSha256!");
        builder.UseSetting("JwtSettings:Issuer", "MediQueueTest");
        builder.UseSetting("JwtSettings:Audience", "MediQueueTestClient");
        builder.UseSetting("JwtSettings:ExpiryMinutes", "60");

        builder.ConfigureServices(services =>
        {
            var descriptor = services.SingleOrDefault(
                d => d.ServiceType == typeof(DbContextOptions<ClinicDbContext>));
            if (descriptor != null)
                services.Remove(descriptor);

            // Hangfire would otherwise connect to the configured SQL Server / PostgreSQL at startup.
            // The app's AddHangfire callback (SQL Server / PostgreSQL storage) runs when IGlobalConfiguration
            // is resolved, so replace it, the storage, and the background job server host.
            services.RemoveAll<JobStorage>();
            services.RemoveAll<IGlobalConfiguration>();
            foreach (var h in services.Where(d =>
                         d.ServiceType == typeof(Microsoft.Extensions.Hosting.IHostedService)
                         && (d.ImplementationType?.Name.Contains("BackgroundJobServer") ?? false)).ToList())
                services.Remove(h);
            var jobStorage = new InMemoryStorage();
            services.AddSingleton<JobStorage>(jobStorage);
            services.AddSingleton<IGlobalConfiguration>(_ => GlobalConfiguration.Configuration);
            GlobalConfiguration.Configuration.UseStorage(jobStorage);

            // EF Core 9 keeps the app's provider (SQL Server) in per-context option configurations.
            // Remove them too, otherwise two database providers end up registered.
            foreach (var d in services.Where(d =>
                         d.ServiceType.IsGenericType
                         && d.ServiceType.Name.StartsWith("IDbContextOptionsConfiguration")
                         && d.ServiceType.GenericTypeArguments[0] == typeof(ClinicDbContext)).ToList())
                services.Remove(d);

            services.AddDbContext<ClinicDbContext>(options =>
            {
                options.UseInMemoryDatabase("MediQueueTestDb");
            });
            // The app creates the in-memory schema and seeds it during startup; building a second
            // service provider here would freeze the shared Serilog bootstrap logger twice.
        });

        builder.ConfigureAppConfiguration((context, config) =>
        {
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["JwtSettings:SecretKey"] = "TestSuperSecretKeyThatIsLongEnoughForHmacSha256!",
                ["JwtSettings:Issuer"] = "MediQueueTest",
                ["JwtSettings:Audience"] = "MediQueueTestClient",
                ["JwtSettings:ExpiryMinutes"] = "60",
            });
        });
    }

    public HttpClient CreateAuthenticatedClient(string role = "Admin")
    {
        var client = CreateClient();
        var token = GenerateTestToken(role);
        client.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static string GenerateTestToken(string role)
    {
        var tokenHandler = new System.IdentityModel.Tokens.Jwt.JwtSecurityTokenHandler();
        var key = System.Text.Encoding.UTF8.GetBytes("TestSuperSecretKeyThatIsLongEnoughForHmacSha256!");
        var claims = new[]
        {
            new System.Security.Claims.Claim(
                System.Security.Claims.ClaimTypes.NameIdentifier, Guid.NewGuid().ToString()),
            new System.Security.Claims.Claim(
                System.Security.Claims.ClaimTypes.Role, role),
            new System.Security.Claims.Claim(
                System.Security.Claims.ClaimTypes.Name, $"test-{role.ToLower()}@mediqueue.com"),
        };
        var token = new System.IdentityModel.Tokens.Jwt.JwtSecurityToken(
            issuer: "MediQueueTest",
            audience: "MediQueueTestClient",
            claims: claims,
            expires: DateTime.UtcNow.AddHours(1),
            signingCredentials: new Microsoft.IdentityModel.Tokens.SigningCredentials(
                new Microsoft.IdentityModel.Tokens.SymmetricSecurityKey(key),
                Microsoft.IdentityModel.Tokens.SecurityAlgorithms.HmacSha256Signature));
        return tokenHandler.WriteToken(token);
    }
}
