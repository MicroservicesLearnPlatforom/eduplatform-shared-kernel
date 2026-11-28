using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using StackExchange.Redis;

namespace EduPlatform.SharedKernel.Auth;

// S-07: central revocation of access tokens across all services.
//
// Access tokens are self-contained JWTs (15 min). Without a shared check, a token stays valid in every
// service until it expires, even after logout, freeze or "sign out everywhere". identity-service writes
// two kinds of entries to Redis; every service checks them right after the JWT signature was validated:
//   revoked:jti:{jti}      -> this single token is dead          (logout on this device)
//   revoked:user:{userId}  -> unix seconds; every token of this user issued BEFORE that moment is dead
//                             (sign out everywhere, theft detection, account frozen/deleted)
// The per-user cutoff works without knowing the other devices' token ids.
//
// Failure mode: if Redis is unreachable the check lets requests through (fail-open) and logs a warning,
// so a Redis outage never takes the whole platform down. Tokens then fall back to their 15-min lifetime.

public interface ITokenRevocationStore
{
    /// <summary>Revokes one access token (by its jti) until it would have expired anyway.</summary>
    Task RevokeTokenAsync(string jti, TimeSpan ttl, CancellationToken ct = default);

    /// <summary>Revokes every access token of the user issued before <paramref name="revokedAt"/>.
    /// <paramref name="ttl"/> must be at least the access-token lifetime.</summary>
    Task RevokeAllForUserAsync(Guid userId, DateTimeOffset revokedAt, TimeSpan ttl, CancellationToken ct = default);

    /// <summary>True when the token was revoked individually or by a per-user cutoff.</summary>
    Task<bool> IsRevokedAsync(string? jti, Guid userId, DateTimeOffset? issuedAt, CancellationToken ct = default);
}

public sealed class TokenRevocationOptions
{
    /// <summary>Redis connection string. Read from ConnectionStrings:Redis by default.</summary>
    public string? RedisConnectionString { get; set; }

    /// <summary>Key prefix shared by the writer (identity) and all readers. Must be identical everywhere.</summary>
    public string KeyPrefix { get; set; } = "eduplatform:revoked:";
}

public static class TokenRevocationRules
{
    // Strict "<": a token issued in the same second as the cutoff stays valid, so a user who signs out
    // everywhere and logs in again immediately is not locked out. identity issues the tokens AND writes
    // the cutoff, so both timestamps come from the same clock.
    public static bool IsBeforeCutoff(DateTimeOffset issuedAt, long cutoffUnixSeconds)
        => issuedAt.ToUnixTimeSeconds() < cutoffUnixSeconds;

    // "iat" is a NumericDate (seconds since epoch). Missing/invalid -> null (only the jti check applies).
    public static DateTimeOffset? ReadIssuedAt(ClaimsPrincipal principal)
    {
        var value = principal.FindFirst("iat")?.Value;
        return long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds)
            ? DateTimeOffset.FromUnixTimeSeconds(seconds)
            : null;
    }

    public static Guid ReadUserId(ClaimsPrincipal principal)
    {
        var value = principal.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? principal.FindFirst("sub")?.Value;
        return Guid.TryParse(value, out var id) ? id : Guid.Empty;
    }
}

public sealed class RedisTokenRevocationStore : ITokenRevocationStore, IDisposable
{
    private static readonly TimeSpan WarningInterval = TimeSpan.FromMinutes(1);

    // Connects in the background at startup; requests never wait for the connection to be established.
    private readonly Task<ConnectionMultiplexer> _connect;
    private readonly string _prefix;
    private readonly ILogger<RedisTokenRevocationStore> _logger;
    private long _lastWarningTicks;

    public RedisTokenRevocationStore(IOptions<TokenRevocationOptions> options, ILogger<RedisTokenRevocationStore> logger)
    {
        var connection = options.Value.RedisConnectionString
            ?? throw new InvalidOperationException("TokenRevocation: Redis connection string missing.");
        _prefix = options.Value.KeyPrefix;
        _logger = logger;

        // AbortOnConnectFail = false: the service starts even if Redis is not up yet and reconnects later.
        var config = ConfigurationOptions.Parse(connection);
        config.AbortOnConnectFail = false;
        config.ConnectTimeout = 2000;
        config.SyncTimeout = 1000;
        config.AsyncTimeout = 1000;
        // Do not queue commands while disconnected: a Redis outage must not slow down every request.
        config.BacklogPolicy = BacklogPolicy.FailFast;
        _connect = ConnectionMultiplexer.ConnectAsync(config);
    }

    private string JtiKey(string jti) => $"{_prefix}jti:{jti}";
    private string UserKey(Guid userId) => $"{_prefix}user:{userId:D}";

    // Writers (identity) may wait for the connection; readers must not.
    public async Task RevokeTokenAsync(string jti, TimeSpan ttl, CancellationToken ct = default)
    {
        var redis = await _connect;
        await redis.GetDatabase().StringSetAsync(JtiKey(jti), "1", ttl);
    }

    public async Task RevokeAllForUserAsync(Guid userId, DateTimeOffset revokedAt, TimeSpan ttl, CancellationToken ct = default)
    {
        var redis = await _connect;
        await redis.GetDatabase().StringSetAsync(
            UserKey(userId), revokedAt.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture), ttl);
    }

    public async Task<bool> IsRevokedAsync(string? jti, Guid userId, DateTimeOffset? issuedAt, CancellationToken ct = default)
    {
        var checkJti = !string.IsNullOrEmpty(jti);
        var checkUser = userId != Guid.Empty && issuedAt is not null;
        if (!checkJti && !checkUser)
            return false;

        try
        {
            var redis = _connect.IsCompletedSuccessfully ? _connect.Result : null;
            if (redis is null || !redis.IsConnected)
            {
                // Fail fast while Redis is down (it reconnects in the background).
                WarnUnavailable(null);
                return false;
            }

            // One round trip (MGET) for both keys.
            var keys = new List<RedisKey>(2);
            if (checkJti) keys.Add(JtiKey(jti!));
            if (checkUser) keys.Add(UserKey(userId));
            var values = await redis.GetDatabase().StringGetAsync(keys.ToArray());

            var index = 0;
            if (checkJti && values[index++].HasValue)
                return true;

            if (checkUser && values[index].HasValue
                && long.TryParse(values[index].ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var cutoff)
                && TokenRevocationRules.IsBeforeCutoff(issuedAt!.Value, cutoff))
                return true;

            return false;
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException or ObjectDisposedException)
        {
            // Fail-open: availability over a check that would otherwise block every request.
            WarnUnavailable(ex);
            return false;
        }
    }

    // At most one warning per minute instead of one per request during an outage.
    private void WarnUnavailable(Exception? ex)
    {
        var now = DateTime.UtcNow.Ticks;
        var last = Interlocked.Read(ref _lastWarningTicks);
        if (now - last < WarningInterval.Ticks || Interlocked.CompareExchange(ref _lastWarningTicks, now, last) != last)
            return;

        _logger.LogWarning(ex, "Token revocation check skipped: Redis unavailable (fail-open)");
    }

    public void Dispose()
    {
        if (_connect.IsCompletedSuccessfully)
            _connect.Result.Dispose();
    }
}

/// <summary>Used when no Redis is configured (e.g. tests). Nothing is ever revoked.</summary>
public sealed class NoOpTokenRevocationStore : ITokenRevocationStore
{
    public NoOpTokenRevocationStore(ILogger<NoOpTokenRevocationStore>? logger = null)
    {
        // Created once (singleton): makes a missing ConnectionStrings:Redis visible in the logs.
        logger?.LogWarning("Token revocation is disabled: ConnectionStrings:Redis is not configured.");
    }

    public Task RevokeTokenAsync(string jti, TimeSpan ttl, CancellationToken ct = default) => Task.CompletedTask;
    public Task RevokeAllForUserAsync(Guid userId, DateTimeOffset revokedAt, TimeSpan ttl, CancellationToken ct = default) => Task.CompletedTask;
    public Task<bool> IsRevokedAsync(string? jti, Guid userId, DateTimeOffset? issuedAt, CancellationToken ct = default) => Task.FromResult(false);
}

public static class TokenRevocationExtensions
{
    /// <summary>
    /// Rejects revoked access tokens (401) in this service. Call once, next to AddJwtBearer.
    /// Hooks into the existing JwtBearer "Bearer" scheme (keeps any OnTokenValidated the service already has).
    /// Redis comes from ConnectionStrings:Redis; without it the check is disabled and a warning is logged.
    /// </summary>
    public static IServiceCollection AddEduPlatformTokenRevocation(
        this IServiceCollection services, IConfiguration configuration, Action<TokenRevocationOptions>? configure = null)
    {
        var redis = configuration.GetConnectionString("Redis");
        services.Configure<TokenRevocationOptions>(o =>
        {
            o.RedisConnectionString = redis;
            configure?.Invoke(o);
        });

        if (string.IsNullOrWhiteSpace(redis))
            services.TryAddSingleton<ITokenRevocationStore, NoOpTokenRevocationStore>();
        else
            services.TryAddSingleton<ITokenRevocationStore, RedisTokenRevocationStore>();

        services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options =>
        {
            options.Events ??= new JwtBearerEvents();
            var previous = options.Events.OnTokenValidated;

            options.Events.OnTokenValidated = async context =>
            {
                await previous(context);
                if (context.Result is not null || context.Principal is null)
                    return; // an earlier handler already decided

                var store = context.HttpContext.RequestServices.GetRequiredService<ITokenRevocationStore>();
                var principal = context.Principal;
                var revoked = await store.IsRevokedAsync(
                    principal.FindFirst("jti")?.Value,
                    TokenRevocationRules.ReadUserId(principal),
                    TokenRevocationRules.ReadIssuedAt(principal),
                    context.HttpContext.RequestAborted);

                if (revoked)
                    context.Fail("Token has been revoked.");
            };
        });

        return services;
    }
}
