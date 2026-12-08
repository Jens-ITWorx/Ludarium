using Ludarium.Application;
using Ludarium.Infrastructure;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;

namespace Ludarium.Api;

public sealed class ApiExceptionHandler(ILogger<ApiExceptionHandler> logger) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext context, Exception exception,
        CancellationToken cancellationToken)
    {
        var (status, title) = exception switch
        {
            ArgumentException or MediaValidationException or ArtworkValidationException or GameDataVaultValidationException or FirmwareValidationException =>
                (StatusCodes.Status400BadRequest, "The request was not accepted"),
            KeyNotFoundException => (StatusCodes.Status404NotFound, "The requested resource was not found"),
            ResourceConflictException or ConcurrencyException or SnapshotPreconditionException or GameDataIntegrityException or FirmwareIntegrityException =>
                (StatusCodes.Status409Conflict, "The request conflicts with current state"),
            _ => (StatusCodes.Status500InternalServerError, "An unexpected error occurred")
        };
        if (status >= 500) logger.LogError(exception, "Unhandled API request failure");
        else if (logger.IsEnabled(LogLevel.Information))
            logger.LogInformation("API request rejected with {StatusCode}: {Message}", status, exception.Message);
        context.Response.StatusCode = status;
        await context.Response.WriteAsJsonAsync(new ProblemDetails
        {
            Status = status,
            Title = title,
            Detail = status >= 500 ? "The operation could not be completed." : exception.Message,
            Instance = context.Request.Path
        }, cancellationToken);
        return true;
    }
}
