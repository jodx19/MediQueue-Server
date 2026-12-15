using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using MediQueue.API.Models;

namespace MediQueue.API.Middleware;

/// <summary>
/// Standardized, information-leak-free tenant error responses conforming to
/// <see cref="ApiResponse{T}"/> serialization. Never exposes internal tenant IDs,
/// raw untrusted host/subdomain inputs, expiry dates, cache keys, or exceptions.
/// </summary>
internal static class TenantErrorResponses
{
    public static Task WriteInvalidHostAsync(HttpContext context)
        => WriteFailureAsync(
            context,
            StatusCodes.Status400BadRequest,
            message: "Invalid tenant host.",
            error: "Unable to resolve a valid clinic from the request host.");

    public static Task WriteClinicNotFoundAsync(HttpContext context)
        => WriteFailureAsync(
            context,
            StatusCodes.Status404NotFound,
            message: "Clinic not found.",
            error: "The requested clinic could not be found.");

    public static Task WriteTenantAccessRestrictedAsync(HttpContext context)
        => WriteFailureAsync(
            context,
            StatusCodes.Status402PaymentRequired,
            message: "Clinic access is restricted. Please renew your subscription or contact support.",
            error: "Active clinic subscription is required.");

    public static Task WriteTenantForbiddenAsync(HttpContext context)
        => WriteFailureAsync(
            context,
            StatusCodes.Status403Forbidden,
            message: "Tenant access denied.",
            error: "Your account is not authorized for this clinic context.");

    public static Task WriteResolutionErrorAsync(HttpContext context)
        => WriteFailureAsync(
            context,
            StatusCodes.Status500InternalServerError,
            message: "Tenant resolution failed.",
            error: "Internal server error during tenant resolution.");

    private static async Task WriteFailureAsync(
        HttpContext context,
        int statusCode,
        string message,
        string error)
    {
        context.Response.StatusCode = statusCode;
        var payload = ApiResponse<object>.Failure(error, message);
        await context.Response.WriteAsJsonAsync(payload, context.RequestAborted);
    }
}

