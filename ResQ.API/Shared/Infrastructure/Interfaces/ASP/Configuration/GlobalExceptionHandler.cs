using System.Diagnostics;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace ResQ.API.Shared.Infrastructure.Interfaces.ASP.Configuration;

/// <summary>
/// Turns exceptions that escape the controllers into controlled JSON responses. The response is written
/// by the ASP.NET Core pipeline, so the CORS headers are kept and the browser can read the error.
/// Technical details go to the log only; the client receives a generic message and a trace id.
/// </summary>
public sealed class GlobalExceptionHandler(ILogger<GlobalExceptionHandler> logger) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext context, Exception exception, CancellationToken cancellationToken)
    {
        var (status, title, detail) = exception switch
        {
            DbUpdateConcurrencyException => (StatusCodes.Status409Conflict, "Concurrent modification",
                "The resource changed while it was being saved. Reload it and try again."),
            DbUpdateException => (StatusCodes.Status409Conflict, "Data conflict",
                "The change conflicts with data that already exists."),
            BadHttpRequestException badRequest => (badRequest.StatusCode, "Invalid request",
                "The request could not be read."),
            OperationCanceledException when context.RequestAborted.IsCancellationRequested =>
                (499, "Request cancelled", "The request was cancelled by the client."),
            _ => (StatusCodes.Status500InternalServerError, "Internal server error",
                "An unexpected error occurred. Try again later.")
        };

        var traceId = Activity.Current?.Id ?? context.TraceIdentifier;
        if (status >= StatusCodes.Status500InternalServerError)
            logger.LogError(exception, "Unhandled exception on {Method} {Path}. TraceId {TraceId}",
                context.Request.Method, context.Request.Path, traceId);
        else
            logger.LogWarning(exception, "Request {Method} {Path} failed with {Status}. TraceId {TraceId}",
                context.Request.Method, context.Request.Path, status, traceId);

        if (context.Response.HasStarted) return false;

        context.Response.StatusCode = status;
        var problem = new ProblemDetails
        {
            Status = status,
            Title = title,
            Detail = detail,
            Instance = context.Request.Path
        };
        problem.Extensions["message"] = detail;
        problem.Extensions["traceId"] = traceId;

        await context.Response.WriteAsJsonAsync(problem, (System.Text.Json.JsonSerializerOptions?)null,
            "application/problem+json", cancellationToken);
        return true;
    }
}
