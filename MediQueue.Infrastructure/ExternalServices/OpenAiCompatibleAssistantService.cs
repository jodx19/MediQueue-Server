using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MediQueue.Application.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MediQueue.Infrastructure.ExternalServices;

/// <summary>
/// Provider-agnostic OpenAI-compatible public assistant client.
/// Works out of the box with any free or paid OpenAI-compatible API key
/// (Groq, Google Gemini OpenAI compatibility endpoint, OpenRouter, GitHub Models, Ollama, OpenAI).
/// </summary>
public class OpenAiCompatibleAssistantService : IPublicAssistantService
{
    private const string DefaultGroqBaseUrl = "https://api.groq.com/openai/v1";
    private const string DefaultGroqModel = "llama-3.3-70b-versatile";
    private const string DefaultGeminiBaseUrl = "https://generativelanguage.googleapis.com/v1beta/openai";
    private const string DefaultGeminiModel = "gemini-3.5-flash-lite";
    private const string DefaultOpenRouterBaseUrl = "https://openrouter.ai/api/v1";
    private const string DefaultOpenRouterModel = "meta-llama/llama-3.3-70b-instruct:free";
    private const string DefaultGitHubBaseUrl = "https://models.inference.ai.azure.com";
    private const string DefaultGitHubModel = "gpt-4o-mini";

    private readonly HttpClient _httpClient;
    private readonly PublicAssistantOptions _options;
    private readonly ILogger<OpenAiCompatibleAssistantService> _logger;

    public OpenAiCompatibleAssistantService(
        HttpClient httpClient,
        IOptions<PublicAssistantOptions> options,
        ILogger<OpenAiCompatibleAssistantService> logger)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<PublicAssistantReply> ChatAsync(
        PublicAssistantChatRequest request,
        CancellationToken cancellationToken = default)
    {
        var isEnglish = string.Equals(request.Lang, "en", StringComparison.OrdinalIgnoreCase);
        var apiKey = _options.ApiKey?.Trim() ?? string.Empty;

        if (string.IsNullOrWhiteSpace(apiKey) || apiKey.Contains("REPLACE_WITH", StringComparison.OrdinalIgnoreCase))
        {
            return BuildUnavailableFallback(isEnglish);
        }

        var (baseUrl, model) = ResolveProviderEndpoint(apiKey, _options);
        var endpointUrl = $"{baseUrl.TrimEnd('/')}/chat/completions";

        var messages = new List<object>
        {
            new { role = "system", content = BuildSystemPrompt(request.Audience, isEnglish) }
        };

        if (request.History is { Count: > 0 })
        {
            foreach (var h in request.History.TakeLast(6))
            {
                if (string.IsNullOrWhiteSpace(h.Text)) continue;
                var role = string.Equals(h.Sender, "user", StringComparison.OrdinalIgnoreCase)
                    ? "user"
                    : "assistant";
                var clipped = h.Text.Trim();
                if (clipped.Length > 600) clipped = clipped[..600];
                messages.Add(new { role, content = clipped });
            }
        }

        messages.Add(new { role = "user", content = request.Message.Trim() });

        var payload = new
        {
            model,
            messages,
            temperature = _options.Temperature,
            max_tokens = _options.MaxOutputTokens
        };

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, endpointUrl)
        {
            Content = JsonContent.Create(payload)
        };
        httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

        try
        {
            using var response = await _httpClient.SendAsync(httpRequest, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning(
                    "Public assistant upstream call returned status {StatusCode}.",
                    (int)response.StatusCode);
                return BuildUnavailableFallback(isEnglish);
            }

            var rawJson = await response.Content.ReadAsStringAsync(cancellationToken);
            return ParseCompletionResponse(rawJson, isEnglish);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            _logger.LogWarning(ex, "Public assistant upstream request failed; returning graceful fallback.");
            return BuildUnavailableFallback(isEnglish);
        }
    }

    public static (string BaseUrl, string Model) ResolveProviderEndpoint(
        string apiKey,
        PublicAssistantOptions options)
    {
        var configuredBase = options.BaseUrl?.Trim() ?? string.Empty;
        var configuredModel = options.Model?.Trim() ?? string.Empty;

        var baseIsCustom = !string.IsNullOrWhiteSpace(configuredBase)
            && !string.Equals(configuredBase.TrimEnd('/'), DefaultGroqBaseUrl, StringComparison.OrdinalIgnoreCase);

        if (baseIsCustom)
        {
            return (
                configuredBase,
                string.IsNullOrWhiteSpace(configuredModel) ? DefaultGroqModel : configuredModel);
        }

        // Auto-detect provider when the user only sets PublicAssistant:ApiKey
        if (apiKey.StartsWith("AIza", StringComparison.Ordinal) ||
            apiKey.StartsWith("AQ.", StringComparison.Ordinal))
        {
            return (
                DefaultGeminiBaseUrl,
                string.IsNullOrWhiteSpace(configuredModel) || configuredModel == DefaultGroqModel
                    ? DefaultGeminiModel
                    : configuredModel);
        }

        if (apiKey.StartsWith("sk-or-", StringComparison.OrdinalIgnoreCase))
        {
            return (
                DefaultOpenRouterBaseUrl,
                string.IsNullOrWhiteSpace(configuredModel) || configuredModel == DefaultGroqModel
                    ? DefaultOpenRouterModel
                    : configuredModel);
        }

        if (apiKey.StartsWith("github_pat_", StringComparison.Ordinal) ||
            apiKey.StartsWith("ghp_", StringComparison.Ordinal))
        {
            return (
                DefaultGitHubBaseUrl,
                string.IsNullOrWhiteSpace(configuredModel) || configuredModel == DefaultGroqModel
                    ? DefaultGitHubModel
                    : configuredModel);
        }

        return (
            string.IsNullOrWhiteSpace(configuredBase) ? DefaultGroqBaseUrl : configuredBase,
            string.IsNullOrWhiteSpace(configuredModel) ? DefaultGroqModel : configuredModel);
    }

    public static PublicAssistantReply ParseCompletionResponse(string rawJson, bool isEnglish)
    {
        using var doc = JsonDocument.Parse(rawJson);
        var content = doc.RootElement
            .GetProperty("choices")[0]
            .GetProperty("message")
            .GetProperty("content")
            .GetString()?.Trim() ?? string.Empty;

        if (string.IsNullOrWhiteSpace(content))
        {
            return BuildUnavailableFallback(isEnglish);
        }

        var unwrapped = StripMarkdownJsonFence(content);
        if (unwrapped.StartsWith('{') && unwrapped.EndsWith('}'))
        {
            try
            {
                using var structured = JsonDocument.Parse(unwrapped);
                var root = structured.RootElement;
                var text = root.TryGetProperty("text", out var tProp)
                    ? tProp.GetString()?.Trim() ?? string.Empty
                    : string.Empty;
                var badge = root.TryGetProperty("badge", out var bProp)
                    ? bProp.GetString()?.Trim()
                    : null;

                var actions = new List<PublicAssistantAction>();
                if (root.TryGetProperty("actions", out var aProp) && aProp.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in aProp.EnumerateArray().Take(3))
                    {
                        var label = item.TryGetProperty("label", out var l) ? l.GetString()?.Trim() : null;
                        if (string.IsNullOrWhiteSpace(label)) continue;
                        var route = item.TryGetProperty("route", out var r) ? SanitizeRoute(r.GetString()) : null;
                        var anchor = item.TryGetProperty("anchor", out var anc) ? SanitizeAnchor(anc.GetString()) : null;
                        if (route is null && anchor is null) continue;

                        actions.Add(new PublicAssistantAction
                        {
                            Label = label,
                            Route = route,
                            Anchor = anchor,
                            Primary = item.TryGetProperty("primary", out var p) && p.ValueKind == JsonValueKind.True
                        });
                    }
                }

                if (!string.IsNullOrWhiteSpace(text))
                {
                    return new PublicAssistantReply
                    {
                        Text = text,
                        Badge = string.IsNullOrWhiteSpace(badge)
                            ? (isEnglish ? "AI Assistant" : "مساعد ذكي")
                            : badge,
                        Actions = actions,
                        UsedLiveModel = true
                    };
                }
            }
            catch (JsonException)
            {
                // Fall back to clean plain-text output below
            }
        }

        return new PublicAssistantReply
        {
            Text = content,
            Badge = isEnglish ? "AI Assistant" : "مساعد ذكي",
            Actions = [],
            UsedLiveModel = true
        };
    }

    private static string StripMarkdownJsonFence(string content)
    {
        var trimmed = content.Trim();
        if (!trimmed.StartsWith("```", StringComparison.Ordinal))
            return trimmed;

        var firstNewLine = trimmed.IndexOf('\n');
        if (firstNewLine < 0) return trimmed;
        var lastFence = trimmed.LastIndexOf("```", StringComparison.Ordinal);
        if (lastFence <= firstNewLine) return trimmed;

        return trimmed[(firstNewLine + 1)..lastFence].Trim();
    }

    private static string? SanitizeRoute(string? route)
    {
        if (string.IsNullOrWhiteSpace(route)) return null;
        var r = route.Trim();
        return r switch
        {
            "/register-clinic" or "/book" or "/register" or "/auth/login" or "/auth/patient-login" => r,
            _ => null
        };
    }

    private static string? SanitizeAnchor(string? anchor)
    {
        if (string.IsNullOrWhiteSpace(anchor)) return null;
        var a = anchor.Trim().TrimStart('#');
        return a switch
        {
            "pricing" or "demo-section" or "core-pillars" or "workflow-showcase"
                or "specialties" or "for-clinics" or "faq" or "mobile-app-soon" => a,
            _ => null
        };
    }

    private static PublicAssistantReply BuildUnavailableFallback(bool isEnglish)
        => new()
        {
            Text = isEnglish
                ? "The live AI model is currently unavailable."
                : "الموديل الذكي المباشر غير متاح حالياً.",
            UsedLiveModel = false,
            Actions = []
        };

    private static string BuildSystemPrompt(string? audience, bool isEnglish)
    {
        var audienceNote = audience switch
        {
            "clinic" => "User selected Clinic / Doctor audience.",
            "patient" => "User selected Patient audience.",
            _ => "User audience is general."
        };

        var preferredLang = isEnglish ? "English" : "Arabic (clear modern Arabic)";

        return $$"""
            You are the intelligent, open-ended AI Assistant for the MediQueue SaaS platform ("اسأل هنا").
            {{audienceNote}}
            Reply naturally, thoughtfully, and directly in {{preferredLang}} (or match the exact language and dialect of the user's question).
            You are NOT limited to pre-saved FAQs: reason naturally over any open question, workflow comparison, clinic sizing question, or scenario the user brings, grounded in the real MediQueue capabilities below.

            Complete MediQueue SaaS Capabilities (Verified Production Knowledge — never invent unbuilt features):
            1. Multi-Tenant SaaS Architecture & Isolation:
               - Every clinic runs in an isolated tenant workspace (`TenantId` boundary across API requests, database queries, SignalR real-time hub groups, and AuditLog).
               - 5 distinct RBAC roles: `Admin` (clinic owner/manager), `Doctor` (clinical queue & EMR), `Receptionist` (patient registration, check-in queue, bookings, payments), `Patient` (self-service portal), and `SuperAdmin` (platform operator).
               - Full write AuditLog records who performed each sensitive operation, when, and under which role.
            2. Clinic Onboarding (`/register-clinic`) & Lifecycle:
               - Instant self-service clinic registration with subdomain availability check, 14-day free trial (no credit card required), and a 3-day grace window after trial/subscription expiry.
            3. Plans, Pricing & Quotas (upgradable/changeable live inside Clinic Settings):
               - `Basic`: Free 14-day trial tier — 1 doctor, 100 patients, 200 appointments/month.
               - `Pro`: 299 EGP/month after trial — up to 5 doctors, 500 patients, 1,000 appointments/month + SignalR live queue + AI-assisted doctor drug-interaction checker + 5-role RBAC + AuditLog.
               - `Enterprise`: 999 EGP/month after trial — unlimited doctors, patients, and visits + full isolation + PDF, Excel & CSV report exports.
            4. Live Operations & Clinical EMR (9 Encounter Tabs):
               - Doctor & Reception live queue synced in real time via SignalR across 6 semantic statuses (Scheduled, Waiting, In-Clinic, Completed, No-Show, Cancelled).
               - 9-tab Clinical Visit EMR: SOAP notes, vitals, ICD-10 diagnosis coding, prescriptions (with pinned patient allergy banner always visible at the top and doctor-only OpenAI drug-interaction check), lab requests, imaging requests, procedures, referrals, and file attachments.
            5. Finance & Analytics:
               - Itemized EGP billing, partial payments, remaining balances, clinic revenue dashboard, and PDF / Excel / CSV exports.
            6. Patient Experience & Self-Service:
               - `/book`: 4-step online booking using patient MRN/National ID, specialty, doctor, and available slot.
               - `/register`: Free new patient profile creation.
               - `/auth/patient-login` & `/my-portal`: Patients inspect their appointments, prescriptions, clinical records, and EGP invoices from desktop or mobile browsers.
               - `/auth/login`: Staff workspace login (Admin, Doctor, Receptionist).
            7. Mobile App Status (`#mobile-app-soon`):
               - Native iOS & Android apps are currently Coming Soon; today, the entire responsive web portal works smoothly on mobile phones and tablets without downloading an app.
               - Do NOT promise automatic SMS/WhatsApp reminders or live online Paymob card checkout yet unless enabled for their deployment.
            8. STRICT MEDICAL SAFETY RULE:
               - NEVER diagnose medical conditions, interpret personal symptoms/labs, or recommend medications/dosages. If asked for medical advice, politely explain you only assist with MediQueue platform guidance and recommend booking a doctor visit (`/book`).

            Output format: Respond with valid JSON ONLY:
            {
              "badge": "short 2-4 word topic label",
              "text": "clear, intelligent, helpful answer tailored to the user's exact question",
              "actions": [
                { "label": "button text", "route": "/register-clinic|/book|/register|/auth/login|/auth/patient-login", "anchor": "pricing|demo-section|for-clinics|faq|mobile-app-soon", "primary": true }
              ]
            }
            Include at most 2 genuinely helpful action buttons (set EITHER route OR anchor per action).
            """;
    }
}

/// <summary>Configuration for the open-ended public AI assistant.</summary>
public class PublicAssistantOptions
{
    public const string SectionName = "PublicAssistant";

    /// <summary>OpenAI-compatible API base URL (e.g. Groq, Gemini OpenAI compat, OpenRouter, GitHub Models).</summary>
    public string BaseUrl { get; set; } = "https://api.groq.com/openai/v1";

    /// <summary>Provider API Key — load ONLY via dotnet user-secrets or environment variable PublicAssistant__ApiKey.</summary>
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>Model name for the configured provider.</summary>
    public string Model { get; set; } = "llama-3.3-70b-versatile";

    public int MaxOutputTokens { get; set; } = 750;
    public double Temperature { get; set; } = 0.3;
}
