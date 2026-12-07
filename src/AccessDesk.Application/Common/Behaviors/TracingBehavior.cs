using System.Diagnostics;
using MediatR;
using AccessDesk.Application.Common.Interfaces;
using AccessDesk.Application.Common.Observability;

namespace AccessDesk.Application.Common.Behaviors;

/// <summary>
/// Gives every handler its own span, so a trace shows the decision and not only the HTTP
/// request that carried it.
/// <para>
/// The span is a no-op when nothing is listening, which is the default: tracing is off unless a
/// collector is configured, and the cost of leaving this registered is a null check.
/// </para>
/// <para>
/// It runs outermost, before validation, because "the request was rejected by a validator" is a
/// decision an operator may be looking for, and a span that starts after validation would hide
/// it.
/// </para>
/// </summary>
public sealed class TracingBehavior<TRequest, TResponse> : IPipelineBehavior<TRequest, TResponse>
    where TRequest : notnull
{
    private readonly ICorrelationContext _correlation;

    public TracingBehavior(ICorrelationContext correlation) => _correlation = correlation;

    public async Task<TResponse> Handle(
        TRequest request,
        RequestHandlerDelegate<TResponse> next,
        CancellationToken ct)
    {
        using var activity = AccessDeskActivitySources.ApplicationSource.StartActivity(
            "mediatr " + typeof(TRequest).Name, ActivityKind.Internal);

        if (activity is null)
            return await next();

        activity.SetTag("mediatr.request", typeof(TRequest).Name);

        if (_correlation.CorrelationIdOrNull is { Length: > 0 } correlationId)
            activity.SetTag(AccessDeskActivitySources.CorrelationTagName, correlationId);

        try
        {
            return await next();
        }
        catch (Exception ex)
        {
            activity.SetStatus(ActivityStatusCode.Error, ex.Message);
            activity.AddException(ex);
            throw;
        }
    }
}
