using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace MediQueue.Application.Interfaces;

/// <summary>
/// Stateless, tenant-free public AI assistant used on the Landing Page ("Ask Here")
/// to answer open-ended questions about MediQueue features, plans, onboarding, and patient flows.
/// </summary>
public interface IPublicAssistantService
{
    Task<PublicAssistantReply> ChatAsync(
        PublicAssistantChatRequest request,
        CancellationToken cancellationToken = default);
}

public class PublicAssistantChatRequest
{
    public string Message { get; set; } = string.Empty;
    public string? Audience { get; set; }
    public string? Lang { get; set; }
    public List<PublicAssistantHistoryItem>? History { get; set; }
}

public class PublicAssistantHistoryItem
{
    public string Sender { get; set; } = string.Empty;
    public string Text { get; set; } = string.Empty;
}

public class PublicAssistantAction
{
    public string Label { get; set; } = string.Empty;
    public string? Route { get; set; }
    public Dictionary<string, string>? QueryParams { get; set; }
    public string? Anchor { get; set; }
    public bool Primary { get; set; }
}

public class PublicAssistantReply
{
    public string Text { get; set; } = string.Empty;
    public string? Badge { get; set; }
    public List<PublicAssistantAction> Actions { get; set; } = [];
    public bool UsedLiveModel { get; set; }
}
