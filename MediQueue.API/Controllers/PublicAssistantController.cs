using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using MediQueue.Application.Interfaces;

namespace MediQueue.API.Controllers;

/// <summary>
/// Stateless public Landing Page AI assistant endpoint ("Ask Here").
/// Never accesses tenant clinical or patient records.
/// </summary>
[ApiController]
[Route("api/public/assistant")]
[AllowAnonymous]
[Produces("application/json")]
public class PublicAssistantController : ControllerBase
{
    private const int MaxMessageLength = 600;
    private readonly IPublicAssistantService _assistantService;

    public PublicAssistantController(IPublicAssistantService assistantService)
    {
        _assistantService = assistantService;
    }

    [HttpPost("chat")]
    [EnableRateLimiting("PublicAssistantPolicy")]
    [ProducesResponseType(typeof(PublicAssistantReply), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult<PublicAssistantReply>> Chat(
        [FromBody] PublicAssistantChatRequest? request,
        CancellationToken ct)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.Message))
            return BadRequest("Message is required.");

        if (request.Message.Trim().Length > MaxMessageLength)
            return BadRequest($"Message must not exceed {MaxMessageLength} characters.");

        var reply = await _assistantService.ChatAsync(request, ct);
        return Ok(reply);
    }
}
