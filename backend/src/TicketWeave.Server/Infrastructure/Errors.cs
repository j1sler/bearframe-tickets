using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace TicketWeave.Server.Infrastructure;

/// <summary>An expected failure with a stable code. Messages must never contain secrets or user input.</summary>
public sealed class ApiException(int status, string code, string message) : Exception(message)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
    /// <summary>Tells a program that the same request can work later, and when.</summary>
    public TimeSpan? RetryAfter { get; init; }

    public static ApiException NotFound(string what) => new(404, "not_found", $"{what} not found.");
    public static ApiException Conflict(string code, string message) => new(409, code, message);
    public static ApiException Invalid(string code, string message) => new(422, code, message);
    public static ApiException BadQuery(string message) => new(400, "validation_failed", message);
    public static ApiException Stale() => Conflict("concurrent_change", "Someone else changed this ticket. Reload it and try again.");
    public static ApiException FieldNotAllowed(string field) => new(403, "field_not_allowed", $"Your role may not set {field}.");
}

public sealed class ApiExceptionHandler(IProblemDetailsService problems, ILogger<ApiExceptionHandler> log) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext context, Exception exception, CancellationToken ct)
    {
        // The caller hung up. There is nobody to answer and nothing to report.
        if (context.RequestAborted.IsCancellationRequested) { context.Response.StatusCode = 499; return true; }
        var database = exception as NpgsqlException ?? exception.InnerException as NpgsqlException;
        var (status, code, detail) = exception switch
        {
            ApiException e => (e.Status, e.Code, e.Message),
            BadHttpRequestException e => (e.StatusCode, e.StatusCode == 413 ? "too_large" : "bad_request", "The request could not be read."),
            AntiforgeryValidationException => (400, "csrf_invalid", "The security token is missing or out of date. Reload the page."),
            DbUpdateConcurrencyException => (409, "concurrent_change", ApiException.Stale().Message),
            _ when database is PostgresException { SqlState: PostgresErrorCodes.DeadlockDetected or PostgresErrorCodes.SerializationFailure } => (409, "concurrent_change", "Something else changed at the same time. Try again."),
            _ when database is PostgresException { SqlState: PostgresErrorCodes.QueryCanceled } => (503, "too_slow", "The request took too long."),
            _ when database is not null && IsOutage(database) => (503, "unavailable", "The database is not available."),
            _ => (500, "internal_error", "Unexpected error."),
        };
        // Database messages can quote stored values, so only the type and place are logged.
        if (status >= 500) log.LogError("{Code}: {Type} {SqlState}\n{Stack}", code, exception.GetType().Name, (database as PostgresException)?.SqlState, exception.StackTrace);
        context.Response.StatusCode = status;
        if (exception is ApiException { RetryAfter: { } wait }) RateLimits.SetRetryAfter(context.Response, wait);
        return await problems.TryWriteAsync(new ProblemDetailsContext
        {
            HttpContext = context,
            ProblemDetails = new ProblemDetails { Status = status, Detail = detail, Extensions = { ["code"] = code } },
        });
    }

    /// <summary>No connection, or the server is starting, stopping, full or closed to new connections.</summary>
    private static bool IsOutage(NpgsqlException e) => e is not PostgresException p || p.SqlState[..2] is "08" or "53" or "57" || p.SqlState == PostgresErrorCodes.ObjectNotInPrerequisiteState;

    public static string DefaultCode(int? status) => status switch
    {
        400 => "validation_failed",
        401 => "unauthenticated",
        403 => "forbidden",
        404 => "not_found",
        405 => "method_not_allowed",
        413 => "too_large",
        415 => "unsupported_media_type",
        429 => "rate_limited",
        503 => "unavailable",
        _ => "error",
    };
}
