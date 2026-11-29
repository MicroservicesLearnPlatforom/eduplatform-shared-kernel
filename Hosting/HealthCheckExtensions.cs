using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using StackExchange.Redis;

namespace EduPlatform.SharedKernel.Hosting;

/// <summary>
/// S-04: two questions, two endpoints.
/// <list type="bullet">
/// <item><c>/health/live</c> - is the process alive? (only for restarts; never depends on other systems)</item>
/// <item><c>/health/ready</c> - can it serve requests? database, RabbitMQ (MassTransit registers its bus check
///   with the "ready" tag itself) and Redis (Degraded only - the token revocation is fail-open by design,
///   so a Redis outage must not take every service out of rotation).</item>
/// </list>
/// <c>/health</c> stays as an alias of <c>/health/ready</c> for existing Docker HEALTHCHECKs.
/// </summary>
public static class HealthCheckExtensions
{
    public const string LiveTag = "live";
    public const string ReadyTag = "ready";

    public static IHealthChecksBuilder AddEduPlatformHealthChecks(this IServiceCollection services, IConfiguration configuration)
    {
        var builder = services.AddHealthChecks()
            .AddCheck("self", () => HealthCheckResult.Healthy(), tags: new[] { LiveTag });

        if (configuration.GetConnectionString("Redis") is { Length: > 0 } redis)
            builder.Add(new HealthCheckRegistration(
                "redis",
                _ => new RedisPingHealthCheck(redis),
                failureStatus: HealthStatus.Degraded,
                tags: new[] { ReadyTag },
                timeout: TimeSpan.FromSeconds(3)));

        return builder;
    }

    /// <summary>Database readiness: <c>CanConnectAsync</c> on the service's DbContext.</summary>
    public static IHealthChecksBuilder AddEduPlatformDbContextCheck<TContext>(this IHealthChecksBuilder builder)
        where TContext : DbContext
    {
        var name = typeof(TContext).Name;
        builder.AddDbContextCheck<TContext>(name, tags: new[] { ReadyTag });
        // the SQL retry strategy (S-02) would otherwise keep a readiness probe waiting for many seconds
        builder.Services.Configure<HealthCheckServiceOptions>(o =>
        {
            foreach (var registration in o.Registrations.Where(r => r.Name == name))
                registration.Timeout = TimeSpan.FromSeconds(3);
        });
        return builder;
    }

    public static IEndpointRouteBuilder MapEduPlatformHealthChecks(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = r => r.Tags.Contains(LiveTag) });
        var ready = new HealthCheckOptions { Predicate = r => r.Tags.Contains(ReadyTag) || r.Tags.Contains(LiveTag) };
        endpoints.MapHealthChecks("/health/ready", ready);
        endpoints.MapHealthChecks("/health", ready);
        return endpoints;
    }

    // Small own check (no extra package): one shared connection, PING with a short timeout.
    private sealed class RedisPingHealthCheck : IHealthCheck
    {
        private static readonly object Gate = new();
        private static Lazy<Task<ConnectionMultiplexer>>? _connection;
        private readonly string _configuration;

        public RedisPingHealthCheck(string configuration) => _configuration = configuration;

        public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default)
        {
            try
            {
                Lazy<Task<ConnectionMultiplexer>> connection;
                lock (Gate)
                {
                    connection = _connection ??= new Lazy<Task<ConnectionMultiplexer>>(() =>
                    {
                        var options = ConfigurationOptions.Parse(_configuration);
                        options.AbortOnConnectFail = false;
                        options.ConnectTimeout = 2000;
                        return ConnectionMultiplexer.ConnectAsync(options);
                    });
                }

                var mux = await connection.Value;
                if (!mux.IsConnected)
                    return HealthCheckResult.Degraded("Redis not connected (token revocation runs fail-open).");

                var latency = await mux.GetDatabase().PingAsync();
                return HealthCheckResult.Healthy($"PING {latency.TotalMilliseconds:F0} ms");
            }
            catch (Exception ex)
            {
                return HealthCheckResult.Degraded("Redis unreachable (token revocation runs fail-open).", ex);
            }
        }
    }
}
