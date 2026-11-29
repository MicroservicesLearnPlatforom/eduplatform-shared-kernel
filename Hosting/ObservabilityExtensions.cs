using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Prometheus;
using Serilog;
using Serilog.Formatting.Compact;

namespace EduPlatform.SharedKernel.Hosting;

/// <summary>
/// E-05: the same logging, tracing and metrics in every service (before: 7 services had none of it).
/// <list type="bullet">
/// <item>Serilog: readable console output in Development, one JSON object per line elsewhere; every line carries
///   <c>Service</c> and - inside a request - <c>CorrelationId</c> (see <see cref="Http.CorrelationIdMiddleware"/>).</item>
/// <item>OpenTelemetry tracing for ASP.NET Core, HttpClient and MassTransit: W3C trace context flows across
///   services and TraceId/SpanId appear in every log line. Exported via OTLP when
///   <c>OTEL_EXPORTER_OTLP_ENDPOINT</c> is set (docker compose: Jaeger, UI on http://localhost:16686).</item>
/// <item>Prometheus metrics on <c>/metrics</c> (prometheus-net, scraped by monitoring/prometheus.yml).</item>
/// </list>
/// </summary>
public static class ObservabilityExtensions
{
    public static WebApplicationBuilder AddEduPlatformObservability(this WebApplicationBuilder builder, string serviceName)
    {
        builder.Host.UseSerilog((ctx, services, cfg) =>
        {
            cfg.ReadFrom.Configuration(ctx.Configuration)
               .ReadFrom.Services(services)
               .Enrich.FromLogContext()
               .Enrich.WithProperty("Service", serviceName);

            if (ctx.HostingEnvironment.IsDevelopment())
                cfg.WriteTo.Console(outputTemplate:
                    "[{Timestamp:HH:mm:ss} {Level:u3}] {Service} {CorrelationId} {SourceContext}: {Message:lj}{NewLine}{Exception}");
            else
                cfg.WriteTo.Console(new RenderedCompactJsonFormatter());
        });

        builder.Services.AddOpenTelemetry()
            .ConfigureResource(r => r.AddService(serviceName))
            .WithTracing(t =>
            {
                t.AddAspNetCoreInstrumentation(o =>
                     o.Filter = ctx => !ctx.Request.Path.StartsWithSegments("/health")
                                       && !ctx.Request.Path.StartsWithSegments("/metrics"))
                 .AddHttpClientInstrumentation()
                 .AddSource("MassTransit");
                // endpoint, protocol and headers come from the standard OTEL_EXPORTER_OTLP_* variables
                if (!string.IsNullOrWhiteSpace(builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]))
                    t.AddOtlpExporter();
            });

        return builder;
    }

    /// <summary>Request logging (one line per request) + Prometheus endpoint and HTTP metrics.</summary>
    public static WebApplication UseEduPlatformObservability(this WebApplication app)
    {
        app.UseSerilogRequestLogging(o =>
            o.GetLevel = (ctx, _, ex) =>
                ex is not null || ctx.Response.StatusCode >= 500 ? Serilog.Events.LogEventLevel.Error
                : ctx.Request.Path.StartsWithSegments("/health") || ctx.Request.Path.StartsWithSegments("/metrics")
                    ? Serilog.Events.LogEventLevel.Verbose
                    : Serilog.Events.LogEventLevel.Information);
        app.UseMetricServer("/metrics");
        app.UseHttpMetrics();
        return app;
    }
}
