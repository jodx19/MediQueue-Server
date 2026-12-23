using Hangfire;
using Hangfire.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using MediQueue.Infrastructure.Persistence.Context;

namespace MediQueue.IntegrationTests.Infrastructure;

public class TestWebAppFactory : WebApplicationFactory<Program>
{
    [ThreadStatic]
    private static bool _loggingFirstChance;

    // Preserved for CI startup diagnostics (.github/workflows/ci.yml reads /tmp/fce.txt on failure).
    static TestWebAppFactory()
    {
        AppDomain.CurrentDomain.FirstChanceException += (_, e) =>
        {
            if (_loggingFirstChance)
                return;

            try
            {
                _loggingFirstChance = true;
                var dir = System.IO.Path.GetDirectoryName("/tmp/fce.txt");
                if (!string.IsNullOrEmpty(dir) && System.IO.Directory.Exists(dir))
                {
                    System.IO.File.AppendAllText(
                        "/tmp/fce.txt",
                        e.Exception.GetType().FullName + ": " + e.Exception.Message + "\n");
                }
            }
            catch
            {
            }
            finally
            {
                _loggingFirstChance = false;
            }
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
        builder.UseSetting("AzureStorage:ConnectionString", "");

        builder.ConfigureServices(services =>
        {
            var descriptor = services.SingleOrDefault(
                d => d.ServiceType == typeof(DbContextOptions<ClinicDbContext>));
            if (descriptor != null)
                services.Remove(descriptor);

            // Prevent Hangfire from connecting to SQL Server / PostgreSQL or starting a background
            // server during integration tests (uses Hangfire.Core abstractions with no new packages).
            services.RemoveAll<JobStorage>();
            services.RemoveAll<IGlobalConfiguration>();
            foreach (var h in services.Where(d =>
                         d.ServiceType == typeof(IHostedService)
                         && (d.ImplementationType?.Name.Contains("BackgroundJobServer") ?? false)).ToList())
                services.Remove(h);

            var testStorage = new IsolatedTestJobStorage();
            services.AddSingleton<JobStorage>(testStorage);
            services.AddSingleton<IGlobalConfiguration>(_ => GlobalConfiguration.Configuration);
            GlobalConfiguration.Configuration.UseStorage(testStorage);

            // EF Core 9 keeps the app's provider (SQL Server / PostgreSQL) in per-context option
            // configurations. Remove them too so only the InMemory provider is registered.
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
                ["AzureStorage:ConnectionString"] = "",
            });
        });
    }

    public HttpClient CreateAuthenticatedClient(
        string role = "Admin",
        params System.Security.Claims.Claim[] extraClaims)
    {
        var client = CreateClient();
        var token = GenerateTestToken(role, extraClaims);
        client.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static string GenerateTestToken(
        string role,
        System.Security.Claims.Claim[]? extraClaims = null)
    {
        var tokenHandler = new System.IdentityModel.Tokens.Jwt.JwtSecurityTokenHandler();
        var key = System.Text.Encoding.UTF8.GetBytes("TestSuperSecretKeyThatIsLongEnoughForHmacSha256!");
        var claims = new List<System.Security.Claims.Claim>
        {
            new(System.Security.Claims.ClaimTypes.NameIdentifier, Guid.NewGuid().ToString()),
            new(System.Security.Claims.ClaimTypes.Role, role),
            new(System.Security.Claims.ClaimTypes.Name, $"test-{role.ToLower()}@mediqueue.com"),
        };
        if (extraClaims is { Length: > 0 })
            claims.AddRange(extraClaims);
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

    private sealed class IsolatedTestJobStorage : JobStorage
    {
        public override IMonitoringApi GetMonitoringApi() => throw new NotSupportedException("Hangfire storage is disabled in integration tests.");
        public override IStorageConnection GetConnection() => throw new NotSupportedException("Hangfire storage is disabled in integration tests.");
    }
}
