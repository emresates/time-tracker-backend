using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace LifeTracker.Api.Common;

public sealed record ApiResponse<T>(bool Success, T Data, string? Message = null)
{
    public static ApiResponse<T> Ok(T data) => new(true, data);
}

public sealed record Page<T>(IReadOnlyList<T> Items, int PageNumber, int PageSize, int TotalCount)
{
    public int TotalPages => (int)Math.Ceiling(TotalCount / (double)PageSize);
    public bool HasNextPage => PageNumber < TotalPages;
    public bool HasPreviousPage => PageNumber > 1;
}

public sealed class ApiException(int status, string code, string message) : Exception(message)
{
    public int Status { get; } = status;
    public string Code { get; } = code;

    public static ApiException Invalid(string message) => new(400, "validation_error", message);
    public static ApiException Missing() => new(404, "not_found", "Resource not found.");
    public static ApiException Unauthorized() => new(401, "invalid_credentials", "Authentication failed.");
    public static ApiException Conflict(string code, string message) => new(409, code, message);
    public static ApiException QuotaExceeded(string message) => new(400, "quota_exceeded", message);
    public static ApiException RateLimited() => new(429, "rate_limited", "Too many attempts. Try again later.");
}

public sealed class ApiExceptionHandler : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext context, Exception exception, CancellationToken ct)
    {
        var problem = exception switch
        {
            ApiException known => known,
            DbUpdateConcurrencyException => ApiException.Conflict("version_conflict", "Resource changed. Reload and retry."),
            DbUpdateException { InnerException: PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } }
                => ApiException.Conflict("duplicate_resource", "A conflicting resource already exists."),
            _ => new ApiException(500, "internal_error", "An unexpected error occurred.")
        };

        context.Response.StatusCode = problem.Status;
        var service = context.RequestServices.GetRequiredService<IProblemDetailsService>();
        return await service.TryWriteAsync(new ProblemDetailsContext
        {
            HttpContext = context,
            ProblemDetails = new ProblemDetails
            {
                Status = problem.Status,
                Detail = problem.Message,
                Extensions = { ["errorCode"] = problem.Code }
            }
        });
    }
}

public static class ApiJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
    };
}
