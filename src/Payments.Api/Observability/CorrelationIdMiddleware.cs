using Payments.Core.Observability;
using Serilog.Context;

namespace Payments.Api.Observability;

/// <summary>
/// Reads X-Correlation-Id from the request (or creates one), echoes it in the response,
/// adds it to every log line of the request and makes it available to the outbox.
/// </summary>
public class CorrelationIdMiddleware
{
    private readonly RequestDelegate _next;

    public CorrelationIdMiddleware(RequestDelegate next) => _next = next;

    public async Task InvokeAsync(HttpContext context)
    {
        var correlationId = CorrelationContext.Normalize(context.Request.Headers[CorrelationContext.HeaderName]);

        context.Response.Headers[CorrelationContext.HeaderName] = correlationId;
        CorrelationContext.Current = correlationId;

        using (LogContext.PushProperty(CorrelationContext.LogProperty, correlationId))
        {
            await _next(context);
        }
    }
}
