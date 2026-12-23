using System;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using MediQueue.Application.Common;
using MediQueue.Application.Export.Queries;
using MediQueue.Application.Interfaces;
using MediQueue.Domain.Interfaces;

namespace MediQueue.API.Controllers;

/// <summary>
/// Self-service data export (data portability): a clinic Admin downloads only
/// their own clinic's data as CSV. Restricted to clinic Admins (AdminOnly) so
/// SuperAdmin and non-admin staff/patients cannot export clinic records.
/// </summary>
[ApiController]
[Route("api/[controller]")]
[Authorize(Policy = "AdminOnly")]
[Produces("text/csv")]
public class ExportController : BaseApiController
{
    private readonly ICurrentUserService _currentUser;
    private readonly ITenantRepository _tenantRepo;

    public ExportController(ICurrentUserService currentUser, ITenantRepository tenantRepo)
    {
        _currentUser = currentUser;
        _tenantRepo = tenantRepo;
    }

    /// <summary>Export the clinic's patients as CSV (UTF-8 BOM for Excel Arabic).</summary>
    [HttpGet("patients")]
    [ProducesResponseType(typeof(string), StatusCodes.Status200OK)]
    public async Task<IActionResult> Patients(CancellationToken ct)
        => await ExportCsvAsync(new ExportPatientsCsvQuery(), "patients", ct);

    /// <summary>Export the clinic's appointments as CSV (UTF-8 BOM for Excel Arabic).</summary>
    [HttpGet("appointments")]
    [ProducesResponseType(typeof(string), StatusCodes.Status200OK)]
    public async Task<IActionResult> Appointments(CancellationToken ct)
        => await ExportCsvAsync(new ExportAppointmentsCsvQuery(), "appointments", ct);

    private async Task<IActionResult> ExportCsvAsync(IRequest<Result<string>> query, string entity, CancellationToken ct)
    {
        var result = await Sender.Send(query, ct);
        if (!result.IsSuccess)
            return BadRequest(result.Error);

        var subdomain = "clinic";
        if (_currentUser.TenantId != Guid.Empty)
        {
            var tenant = await _tenantRepo.GetByIdAsync(_currentUser.TenantId, ct);
            if (tenant?.Subdomain is { Length: > 0 } sd)
                subdomain = sd;
        }

        // UTF-8 BOM so Excel renders Arabic correctly when opening the file.
        var payload = Encoding.UTF8.GetBytes('\uFEFF' + result.Value!);

        return File(payload, "text/csv; charset=utf-8",
            $"{entity}-{subdomain}-{DateTime.UtcNow:yyyyMMdd}.csv");
    }
}
