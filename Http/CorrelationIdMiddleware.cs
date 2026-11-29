using Microsoft.AspNetCore.Http;

namespace EduPlatform.SharedKernel.Http;

// -------------------------------------------------------
// CorrelationIdMiddleware — generates or forwards a unique
// X-Correlation-ID header for every inbound HTTP request.
// Why: without a stable trace ID, correlating logs across
//      multiple microservices is extremely difficult.
// How: placed near the top of the middleware pipeline; stores
//      the ID in CorrelationContext so outbound HTTP clients
//      (via InternalAuthHandler) can forward it downstream.
// -------------------------------------------------------
public class CorrelationIdMiddleware
{
    private const string HeaderName = "X-Correlation-ID";
    private readonly RequestDelegate _next;

    public CorrelationIdMiddleware(RequestDelegate next)
    {
        _next = next;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        // Reuse the incoming correlation ID (from gateway/client) or
        // generate a new one so every request has a stable trace ID.
        var incoming = context.Request.Headers[HeaderName].FirstOrDefault();
        // the value ends up in every log line: accept only short, plain ids from outside
        var correlationId = IsSafe(incoming) ? incoming! : Guid.NewGuid().ToString();

        CorrelationContext.Current = correlationId;
        context.Response.Headers[HeaderName] = correlationId;

        // E-05: every log line written during this request carries the id (Serilog LogContext)
        using (Serilog.Context.LogContext.PushProperty("CorrelationId", correlationId))
            await _next(context);

        // Clear so the AsyncLocal doesn't bleed into thread-pool reuse.
        CorrelationContext.Current = null;
    }

    internal static bool IsSafe(string? value)
        => !string.IsNullOrEmpty(value)
           && value.Length <= 64
           && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ':');
}
