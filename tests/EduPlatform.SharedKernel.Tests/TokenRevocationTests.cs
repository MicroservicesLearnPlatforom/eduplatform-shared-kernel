using System.Security.Claims;
using EduPlatform.SharedKernel.Auth;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace EduPlatform.SharedKernel.Tests;

// S-07: revoked access tokens must be rejected by every service right after JWT validation.
public class TokenRevocationTests
{
    private sealed class FakeStore : ITokenRevocationStore
    {
        public HashSet<string> RevokedJtis { get; } = new();
        public Dictionary<Guid, long> Cutoffs { get; } = new();

        public Task RevokeTokenAsync(string jti, TimeSpan ttl, CancellationToken ct = default)
        {
            RevokedJtis.Add(jti);
            return Task.CompletedTask;
        }

        public Task RevokeAllForUserAsync(Guid userId, DateTimeOffset revokedAt, TimeSpan ttl, CancellationToken ct = default)
        {
            Cutoffs[userId] = revokedAt.ToUnixTimeSeconds();
            return Task.CompletedTask;
        }

        public Task<bool> IsRevokedAsync(string? jti, Guid userId, DateTimeOffset? issuedAt, CancellationToken ct = default)
            => Task.FromResult(
                (jti is not null && RevokedJtis.Contains(jti))
                || (issuedAt is not null && Cutoffs.TryGetValue(userId, out var cutoff)
                    && TokenRevocationRules.IsBeforeCutoff(issuedAt.Value, cutoff)));
    }

    private static readonly DateTimeOffset IssuedAt = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

    private static ClaimsPrincipal Principal(Guid userId, string jti, DateTimeOffset? iat = null)
    {
        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, userId.ToString()), new("jti", jti) };
        if (iat is not null)
            claims.Add(new Claim("iat", iat.Value.ToUnixTimeSeconds().ToString()));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "Bearer"));
    }

    // Runs OnTokenValidated exactly as JwtBearer does after a valid signature.
    private static async Task<TokenValidatedContext> Validate(
        FakeStore store, ClaimsPrincipal principal, Func<TokenValidatedContext, Task>? existingHandler = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<ITokenRevocationStore>(store); // registered first -> TryAdd keeps it
        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
                .AddJwtBearer(o =>
                {
                    if (existingHandler is not null)
                        o.Events = new JwtBearerEvents { OnTokenValidated = existingHandler };
                });
        services.AddEduPlatformTokenRevocation(new ConfigurationBuilder().Build());

        var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptionsMonitor<JwtBearerOptions>>().Get(JwtBearerDefaults.AuthenticationScheme);

        var http = new DefaultHttpContext { RequestServices = provider };
        var scheme = new AuthenticationScheme(JwtBearerDefaults.AuthenticationScheme, null, typeof(JwtBearerHandler));
        var context = new TokenValidatedContext(http, scheme, options) { Principal = principal };

        await options.Events.OnTokenValidated(context);
        return context;
    }

    [Fact]
    public async Task Valid_token_passes()
    {
        var context = await Validate(new FakeStore(), Principal(Guid.NewGuid(), "jti-1", IssuedAt));
        Assert.Null(context.Result);
    }

    [Fact]
    public async Task Token_revoked_by_jti_is_rejected()
    {
        var store = new FakeStore();
        store.RevokedJtis.Add("jti-1");

        var context = await Validate(store, Principal(Guid.NewGuid(), "jti-1", IssuedAt));

        Assert.NotNull(context.Result?.Failure);
    }

    [Fact]
    public async Task Token_issued_before_user_cutoff_is_rejected()
    {
        var userId = Guid.NewGuid();
        var store = new FakeStore();
        store.Cutoffs[userId] = IssuedAt.AddMinutes(1).ToUnixTimeSeconds();

        var context = await Validate(store, Principal(userId, "other-device", IssuedAt));

        Assert.NotNull(context.Result?.Failure);
    }

    [Fact]
    public async Task Token_issued_after_user_cutoff_passes()
    {
        // e.g. the user signed out everywhere and logged in again afterwards
        var userId = Guid.NewGuid();
        var store = new FakeStore();
        store.Cutoffs[userId] = IssuedAt.AddMinutes(-1).ToUnixTimeSeconds();

        var context = await Validate(store, Principal(userId, "new-login", IssuedAt));

        Assert.Null(context.Result);
    }

    [Fact]
    public async Task Existing_OnTokenValidated_handler_still_runs()
    {
        var called = false;
        var context = await Validate(new FakeStore(), Principal(Guid.NewGuid(), "jti-1", IssuedAt), _ =>
        {
            called = true;
            return Task.CompletedTask;
        });

        Assert.True(called);
        Assert.Null(context.Result);
    }

    [Fact]
    public void Cutoff_is_strict_so_a_login_in_the_same_second_survives()
    {
        Assert.False(TokenRevocationRules.IsBeforeCutoff(IssuedAt, IssuedAt.ToUnixTimeSeconds()));
        Assert.True(TokenRevocationRules.IsBeforeCutoff(IssuedAt, IssuedAt.ToUnixTimeSeconds() + 1));
    }

    [Fact]
    public void Missing_iat_returns_null()
    {
        Assert.Null(TokenRevocationRules.ReadIssuedAt(Principal(Guid.NewGuid(), "jti")));
        Assert.Equal(IssuedAt, TokenRevocationRules.ReadIssuedAt(Principal(Guid.NewGuid(), "jti", IssuedAt)));
    }

    [Fact]
    public async Task Without_redis_nothing_is_revoked()
    {
        var store = new NoOpTokenRevocationStore();
        Assert.False(await store.IsRevokedAsync("jti", Guid.NewGuid(), IssuedAt));
    }
}
