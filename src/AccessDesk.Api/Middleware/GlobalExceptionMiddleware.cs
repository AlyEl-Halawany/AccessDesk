using System.Text.Json;
using FluentValidation;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using AccessDesk.Application.Common.Interfaces;
using AccessDesk.Domain.Exceptions;

namespace AccessDesk.Api.Middleware;

/// <summary>
/// Translates FluentValidation, domain invariants, authorization failures,
/// optimistic concurrency conflicts, and unexpected errors into RFC 7807 ProblemDetails
/// without leaking stack traces.
/// </summary>
public class GlobalExceptionMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ILogger<GlobalExceptionMiddleware> _logger;

    public GlobalExceptionMiddleware(RequestDelegate next, ILogger<GlobalExceptionMiddleware> logger)
    {
        _next = next;
        _logger = logger;
    }

    public async Task InvokeAsync(HttpContext context, ICorrelationContext correlation)
    {
        try
        {
            await _next(context);
        }
        catch (ValidationException ex)
        {
            var errors = ex.Errors
                .GroupBy(e => e.PropertyName)
                .ToDictionary(
                    g => g.Key,
                    g => g.Select(e => e.ErrorMessage).ToArray());

            var problem = new ValidationProblemDetails(errors)
            {
                Status = StatusCodes.Status400BadRequest,
                Title = "Request validation failed.",
                Detail = "One or more request values did not pass validation.",
                Instance = context.Request.Path
            };
            problem.Extensions["correlationId"] = correlation.CorrelationId;

            context.Response.StatusCode = problem.Status.Value;
            context.Response.ContentType = "application/problem+json";
            await context.Response.WriteAsync(JsonSerializer.Serialize(problem));
        }
        catch (DomainAuthorizationException ex)
        {
            await WriteProblemAsync(context, correlation.CorrelationId, StatusCodes.Status403Forbidden,
                "Action forbidden by domain policy.", ex.Message);
        }
        catch (DomainException ex)
        {
            await WriteProblemAsync(context, correlation.CorrelationId, StatusCodes.Status400BadRequest,
                "Domain rule violation.", ex.Message);
        }
        catch (DbUpdateConcurrencyException)
        {
            await WriteProblemAsync(context, correlation.CorrelationId, StatusCodes.Status409Conflict,
                "The record changed while you were working.", "Reload the current state and retry the operation.");
        }
        catch (DistributedStateUnavailableException ex)
        {
            // The request was well formed and the caller did nothing wrong: the shared state
            // this deployment depends on (revocation, rate limiting, audit sequencing) could
            // not be reached, which is a temporary outage rather than a server fault. It gets
            // 503 and a retry hint, not the 500 the catch-all would produce.
            _logger.LogWarning(ex,
                "Shared state was unavailable on {Method} {Path}", context.Request.Method, context.Request.Path);

            context.Response.Headers.RetryAfter = "5";

            await WriteProblemAsync(context, correlation.CorrelationId, StatusCodes.Status503ServiceUnavailable,
                "Shared state is unavailable.",
                "The request could not be completed because shared state is unreachable. Retry shortly.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unhandled exception on {Method} {Path}", context.Request.Method, context.Request.Path);
            await WriteProblemAsync(context, correlation.CorrelationId, StatusCodes.Status500InternalServerError,
                "An unexpected error occurred.", "The server could not complete the request.");
        }
    }

    private static async Task WriteProblemAsync(
        HttpContext context, string correlationId, int status, string title, string detail)
    {
        var problem = new ProblemDetails
        {
            Status = status,
            Title = title,
            Detail = detail,
            Instance = context.Request.Path
        };
        problem.Extensions["correlationId"] = correlationId;

        context.Response.StatusCode = status;
        context.Response.ContentType = "application/problem+json";
        await context.Response.WriteAsync(JsonSerializer.Serialize(problem));
    }
}
