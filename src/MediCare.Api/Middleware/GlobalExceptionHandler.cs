using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace MediCare.Infrastructure;

public sealed class GlobalExceptionHandler(
    ILogger<GlobalExceptionHandler> logger) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(
        HttpContext httpContext,
        Exception exception,
        CancellationToken cancellationToken)
    {
        var (status, title) = exception switch
        {
            UnauthorizedAccessException => (StatusCodes.Status403Forbidden, "Access denied"),
            KeyNotFoundException => (StatusCodes.Status404NotFound, "Resource not found"),
            ArgumentException => (StatusCodes.Status400BadRequest, "Invalid request"),
            DbUpdateConcurrencyException => (StatusCodes.Status409Conflict, "Concurrent update conflict"),
            ExternalServiceTimeoutException =>
                (StatusCodes.Status504GatewayTimeout, "External service timed out"),
            ExternalServiceUnavailableException =>
                (StatusCodes.Status503ServiceUnavailable, "External service unavailable"),
            _ => (StatusCodes.Status500InternalServerError, "Unexpected server error")
        };

        if (status >= 500)
        {
            logger.LogError(
                "Request failed with {ExceptionType}. CorrelationId: {CorrelationId}",
                exception.GetType().Name,
                httpContext.TraceIdentifier);
        }
        else
        {
            logger.LogWarning(
                "Request rejected with status {StatusCode} and {ExceptionType}. CorrelationId: {CorrelationId}",
                status,
                exception.GetType().Name,
                httpContext.TraceIdentifier);
        }

        httpContext.Response.StatusCode = status;
        httpContext.Response.ContentType = "application/problem+json";
        await httpContext.Response.WriteAsJsonAsync(new ProblemDetails
        {
            Status = status,
            Title = title,
            Detail = status >= 500
                ? "The server could not complete the request."
                : exception.Message
        }, cancellationToken);
        return true;
    }
}
