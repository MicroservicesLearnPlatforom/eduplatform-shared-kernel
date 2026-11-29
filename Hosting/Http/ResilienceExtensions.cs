using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http.Resilience;
using Polly;

namespace EduPlatform.SharedKernel.Http;

/// <summary>
/// S-03: every service-to-service HttpClient gets timeout, retry and circuit breaker (before: most had none and
/// waited up to 100 s for a hanging service - the classic cascading failure).
/// </summary>
public static class ResilienceExtensions
{
    /// <summary>
    /// Standard resilience pipeline: per-attempt timeout (default 5 s), total timeout (default 15 s),
    /// up to 3 retries with jittered backoff for transient errors (5xx, 408, 429, network) and a circuit breaker.
    /// Only safe methods (GET/HEAD/OPTIONS...) are retried, unless the caller sends an idempotency key and opts in
    /// with <paramref name="retryUnsafeMethods"/> (like the wallet escrow calls).
    /// </summary>
    public static IHttpClientBuilder AddEduPlatformResilience(
        this IHttpClientBuilder builder,
        TimeSpan? attemptTimeout = null,
        TimeSpan? totalTimeout = null,
        bool retryUnsafeMethods = false)
    {
        var attempt = attemptTimeout ?? TimeSpan.FromSeconds(5);
        var total = totalTimeout ?? TimeSpan.FromSeconds(15);
        if (total < attempt) total = attempt;

        // the resilience pipeline owns the timeouts - HttpClient's own 100 s default must not cut in first
        builder.ConfigureHttpClient(c => c.Timeout = total + TimeSpan.FromSeconds(5));

        builder.AddStandardResilienceHandler(o =>
        {
            o.AttemptTimeout.Timeout = attempt;
            o.TotalRequestTimeout.Timeout = total;
            // Polly rule: the breaker's sampling window must be at least twice the attempt timeout
            var sampling = TimeSpan.FromTicks(Math.Max(TimeSpan.FromSeconds(30).Ticks, attempt.Ticks * 2));
            o.CircuitBreaker.SamplingDuration = sampling;
            if (!retryUnsafeMethods)
            {
                // POST/PUT/PATCH/DELETE are not retried: a retry could apply the same change twice
                var transient = o.Retry.ShouldHandle;
                o.Retry.ShouldHandle = args =>
                    args.Context.GetRequestMessage()?.Method is { } method && !IsSafe(method)
                        ? ValueTask.FromResult(false)
                        : transient(args);
            }
        });
        return builder;
    }

    private static bool IsSafe(HttpMethod method)
        => method == HttpMethod.Get || method == HttpMethod.Head || method == HttpMethod.Options || method == HttpMethod.Trace;
}
