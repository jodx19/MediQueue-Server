using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MediQueue.Application.Interfaces;
using MediQueue.Infrastructure.ExternalServices;
using MediQueue.IntegrationTests.Infrastructure;
using Xunit;

namespace MediQueue.IntegrationTests.Api;

public class PublicAssistantTests : IClassFixture<TestWebAppFactory>
{
    private readonly TestWebAppFactory _factory;

    public PublicAssistantTests(TestWebAppFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task RoutePolicy_AllowsOnlyExactPostChatPath_OverHttp()
    {
        using var client = _factory.CreateClient();

        using var getRes = await client.GetAsync("/api/public/assistant/chat");
        getRes.StatusCode.Should().NotBe(HttpStatusCode.OK);

        using var wrongPathReq = new HttpRequestMessage(HttpMethod.Post, "/api/public/other")
        {
            Content = JsonContent.Create(new { message = "test" })
        };
        wrongPathReq.Headers.Host = "mediqueue-api.runasp.net";
        using var wrongPathRes = await client.SendAsync(wrongPathReq);
        wrongPathRes.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public void ResolveProviderEndpoint_AutoDetectsFreeProvidersFromApiKeyPrefix()
    {
        var (geminiUrl, geminiModel) = OpenAiCompatibleAssistantService.ResolveProviderEndpoint(
            "AIzaSyDummyGeminiKey123",
            new PublicAssistantOptions());
        geminiUrl.Should().Contain("generativelanguage.googleapis.com");
        geminiModel.Should().Be("gemini-3.5-flash-lite");

        var (aqGeminiUrl, aqGeminiModel) = OpenAiCompatibleAssistantService.ResolveProviderEndpoint(
            "AQ.DummyGeminiKey123",
            new PublicAssistantOptions());
        aqGeminiUrl.Should().Contain("generativelanguage.googleapis.com");
        aqGeminiModel.Should().Be("gemini-3.5-flash-lite");

        var (groqUrl, groqModel) = OpenAiCompatibleAssistantService.ResolveProviderEndpoint(
            "gsk_dummyGroqKey123",
            new PublicAssistantOptions());
        groqUrl.Should().Contain("api.groq.com");
        groqModel.Should().Be("llama-3.3-70b-versatile");

        var (orUrl, orModel) = OpenAiCompatibleAssistantService.ResolveProviderEndpoint(
            "sk-or-v1-dummyKey123",
            new PublicAssistantOptions());
        orUrl.Should().Contain("openrouter.ai");
        orModel.Should().Contain(":free");

        var custom = new PublicAssistantOptions
        {
            BaseUrl = "https://custom.endpoint/v1",
            Model = "my-custom-model"
        };
        var (customUrl, customModel) = OpenAiCompatibleAssistantService.ResolveProviderEndpoint("AIzaCustomOverrides", custom);
        customUrl.Should().Be("https://custom.endpoint/v1");
        customModel.Should().Be("my-custom-model");
    }

    [Fact]
    public async Task OpenAiCompatibleAssistantService_ForwardsOpenEndedQuestionAndHistoryToResolvedProvider()
    {
        Uri? capturedUri = null;
        string? capturedAuth = null;
        string? capturedBody = null;

        var handler = new StubHttpMessageHandler(async (req, _) =>
        {
            capturedUri = req.RequestUri;
            capturedAuth = req.Headers.Authorization?.ToString();
            capturedBody = req.Content is null ? null : await req.Content.ReadAsStringAsync();

            const string completion = """
                {
                  "choices": [
                    {
                      "message": {
                        "content": "{\"badge\":\"تخطيط العيادة\",\"text\":\"عيادة الأسنان ذات 3 أطباء يناسبها باقة Pro بسعر 299 ج.م/شهر بعد تجربة 14 يوماً مجاناً.\",\"actions\":[{\"label\":\"ابدأ تجربة Pro\",\"route\":\"/register-clinic\",\"primary\":true}]}"
                      }
                    }
                  ]
                }
                """;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(completion, Encoding.UTF8, "application/json")
            };
        });

        var options = Options.Create(new PublicAssistantOptions { ApiKey = "AIzaTestFreeGeminiKey" });
        var svc = new OpenAiCompatibleAssistantService(
            new HttpClient(handler),
            options,
            NullLogger<OpenAiCompatibleAssistantService>.Instance);

        var reply = await svc.ChatAsync(new PublicAssistantChatRequest
        {
            Message = "عندي عيادة أسنان 3 دكاترة، ترشح لي إيه؟",
            Audience = "clinic",
            Lang = "ar",
            History = [new PublicAssistantHistoryItem { Sender = "user", Text = "أهلاً" }]
        });

        capturedUri!.ToString().Should().Be("https://generativelanguage.googleapis.com/v1beta/openai/chat/completions");
        capturedAuth.Should().Be("Bearer AIzaTestFreeGeminiKey");

        using var sentDoc = JsonDocument.Parse(capturedBody!);
        sentDoc.RootElement.GetProperty("model").GetString().Should().Be("gemini-3.5-flash-lite");
        var sentMessages = sentDoc.RootElement.GetProperty("messages");
        sentMessages[sentMessages.GetArrayLength() - 1]
            .GetProperty("content")
            .GetString()
            .Should()
            .Contain("عندي عيادة أسنان 3 دكاترة");

        reply.UsedLiveModel.Should().BeTrue();
        reply.Badge.Should().Be("تخطيط العيادة");
        reply.Text.Should().Contain("Pro");
        reply.Actions.Should().ContainSingle(a => a.Route == "/register-clinic");
    }

    [Fact]
    public void ParseCompletionResponse_StripsMarkdownFencesAndUnsafeRoutes()
    {
        var fenced = """
            {
              "choices": [
                {
                  "message": {
                    "content": "```json\n{\"badge\":\"الباقات\",\"text\":\"تبدأ الباقات بتجربة 14 يوم مجاناً.\",\"actions\":[{\"label\":\"سجّل الآن\",\"route\":\"/register-clinic\",\"primary\":true},{\"label\":\"مسار خطير\",\"route\":\"/super-admin\",\"primary\":false}]}\n```"
                  }
                }
              ]
            }
            """;

        var parsed = OpenAiCompatibleAssistantService.ParseCompletionResponse(fenced, isEnglish: false);
        parsed.UsedLiveModel.Should().BeTrue();
        parsed.Badge.Should().Be("الباقات");
        parsed.Text.Should().Contain("14 يوم");
        parsed.Actions.Should().ContainSingle(a => a.Route == "/register-clinic");
    }

    [Fact]
    public async Task Chat_WithEmptyOrOverlongMessage_ReturnsBadRequest()
    {
        using var client = _factory.CreateClient();

        using var emptyRes = await client.PostAsJsonAsync("/api/public/assistant/chat", new { message = "   " });
        emptyRes.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        using var longRes = await client.PostAsJsonAsync("/api/public/assistant/chat", new { message = new string('a', 601) });
        longRes.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Chat_WhenApiKeyMissing_ReturnsGracefulFallbackEvenOnSharedHostingHost()
    {
        using var client = _factory.CreateClient();
        using var req = new HttpRequestMessage(HttpMethod.Post, "/api/public/assistant/chat")
        {
            Content = JsonContent.Create(new { message = "كيف أسجل عيادتي؟", audience = "clinic", lang = "ar" })
        };
        req.Headers.Host = "mediqueue-api.runasp.net";

        using var res = await client.SendAsync(req);
        res.StatusCode.Should().Be(HttpStatusCode.OK);

        var body = await res.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("isSuccess").GetBoolean().Should().BeTrue();
        body.GetProperty("data").GetProperty("usedLiveModel").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task Chat_WithConfiguredStubLiveAssistant_ReturnsLiveModelReply()
    {
        await using var customFactory = _factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IPublicAssistantService>();
                services.AddSingleton<IPublicAssistantService>(new FakeLiveAssistantService());
            });
        });

        using var client = customFactory.CreateClient();
        using var res = await client.PostAsJsonAsync("/api/public/assistant/chat", new
        {
            message = "What makes MediQueue special?",
            audience = "clinic",
            lang = "en"
        });

        res.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await res.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("isSuccess").GetBoolean().Should().BeTrue();
        var data = body.GetProperty("data");
        data.GetProperty("usedLiveModel").GetBoolean().Should().BeTrue();
        data.GetProperty("text").GetString().Should().Contain("MediQueue");
    }

    private sealed class FakeLiveAssistantService : IPublicAssistantService
    {
        public Task<PublicAssistantReply> ChatAsync(
            PublicAssistantChatRequest request,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new PublicAssistantReply
            {
                Badge = "AI Assistant",
                Text = "MediQueue combines 9-tab EMR, SignalR queue sync, and EGP billing.",
                UsedLiveModel = true,
                Actions = [new PublicAssistantAction { Label = "Start Trial", Route = "/register-clinic", Primary = true }]
            });
    }

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;

        public StubHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
            => _handler = handler;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => _handler(request, cancellationToken);
    }
}
