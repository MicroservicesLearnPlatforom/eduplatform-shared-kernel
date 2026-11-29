using Xunit;
using Microsoft.Extensions.Configuration;
using System.Net;
using EduPlatform.SharedKernel.Auth;
using EduPlatform.SharedKernel.Hosting;
using EduPlatform.SharedKernel.Http;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace EduPlatform.SharedKernel.Tests;

// Paket 2 (1.7.0): the building blocks every service gets from AddEduPlatformDefaults.
public class ServiceDefaultsTests
{
    private const string Key = "internal-key-for-tests-0123456789abcdef";
    private const string Secret = "jwt-secret-for-tests-0123456789abcdef!!";

    private static async Task<WebApplication> StartAppAsync(
        string environment = "Development",
        string secret = Secret,
        Action<WebApplicationBuilder>? configure = null,
        Action<WebApplication>? endpoints = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = environment });
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["JwtSettings:Secret"] = secret,
            ["JwtSettings:Issuer"] = "EduPlatform.Identity",
            ["JwtSettings:Audience"] = "EduPlatform.Client",
            ["InternalApi:Key"] = Key,
        });
        builder.AddEduPlatformDefaults("test-service");
        configure?.Invoke(builder);

        var app = builder.Build();
        app.UseEduPlatformDefaults();
        endpoints?.Invoke(app);
        await app.StartAsync();
        return app;
    }

    private static HttpRequestMessage Internal(string path, string key = Key)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add(InternalApiAuthDefaults.HeaderName, key);
        return request;
    }

    // ── B-02: internal key ────────────────────────────────────────────────────

    [Fact]
    public async Task InternalKey_OpensInternalEndpoints_ButNotAdminEndpoints()
    {
        await using var app = await StartAppAsync(endpoints: a =>
        {
            a.MapGet("/internal", () => "ok").RequireAuthorization(InternalApiAuthDefaults.PolicyName);
            a.MapGet("/admin", () => "ok").RequireAuthorization(p => p.RequireRole("Admin"));
        });
        var client = app.GetTestClient();

        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Internal("/internal"))).StatusCode);
        // the old copies granted the Admin role - the key opened every admin endpoint
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(Internal("/admin"))).StatusCode);
    }

    [Fact]
    public async Task WrongInternalKey_IsRejected()
    {
        await using var app = await StartAppAsync(endpoints: a =>
            a.MapGet("/internal", () => "ok").RequireAuthorization(InternalApiAuthDefaults.PolicyName));

        var response = await app.GetTestClient().SendAsync(Internal("/internal", key: Key + "x"));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task InternalEndpoint_WithoutKey_IsRejected()
    {
        await using var app = await StartAppAsync(endpoints: a =>
            a.MapGet("/internal", () => "ok").RequireAuthorization(InternalApiAuthDefaults.PolicyName));

        var response = await app.GetTestClient().GetAsync("/internal");

        Assert.NotEqual(HttpStatusCode.OK, response.StatusCode);
    }

    [Theory]
    [InlineData("abc", "abc", true)]
    [InlineData("abc", "abd", false)]
    [InlineData("abc", "", false)]
    [InlineData("", "", false)]
    public void KeyMatches_IsExactAndNeverMatchesAnEmptyKey(string provided, string expected, bool match)
        => Assert.Equal(match, InternalApiKeyAuthenticationHandler.KeyMatches(provided, expected));

    // ── B-01: fail fast on placeholders ───────────────────────────────────────

    [Fact]
    public async Task PlaceholderSecret_StopsTheServiceInProduction()
    {
        var ex = await Assert.ThrowsAsync<OptionsValidationException>(() =>
            StartAppAsync("Production", secret: "CHANGE_ME_IN_PRODUCTION_use_env_variable_min_32_chars_long!!"));

        Assert.Contains("placeholder", ex.Message);
    }

    [Fact]
    public async Task PlaceholderSecret_IsAcceptedInDevelopment()
    {
        await using var app = await StartAppAsync("Development", secret: "CHANGE_ME_IN_PRODUCTION_use_env_variable_min_32_chars_long!!");
        Assert.NotNull(app);
    }

    [Fact]
    public async Task ShortSecret_StopsTheService()
    {
        await Assert.ThrowsAsync<OptionsValidationException>(() => StartAppAsync("Production", secret: "too-short"));
    }

    // ── S-04: live vs. ready ──────────────────────────────────────────────────

    [Fact]
    public async Task Live_StaysHealthy_WhenADependencyIsDown_ButReadyFails()
    {
        await using var app = await StartAppAsync(configure: b =>
            b.Services.AddHealthChecks()
                .AddCheck("database", () => HealthCheckResult.Unhealthy("db down"), tags: new[] { HealthCheckExtensions.ReadyTag }));
        var client = app.GetTestClient();

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/live")).StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("/health/ready")).StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("/health")).StatusCode);
    }

    [Fact]
    public async Task Ready_IsOk_WhenAllDependenciesAreUp()
    {
        await using var app = await StartAppAsync(configure: b =>
            b.Services.AddHealthChecks()
                .AddCheck("database", () => HealthCheckResult.Healthy(), tags: new[] { HealthCheckExtensions.ReadyTag }));

        Assert.Equal(HttpStatusCode.OK, (await app.GetTestClient().GetAsync("/health/ready")).StatusCode);
    }

    // ── E-05: correlation id + metrics ────────────────────────────────────────

    [Fact]
    public async Task CorrelationId_IsEchoed_AndUnsafeValuesAreReplaced()
    {
        await using var app = await StartAppAsync(endpoints: a => a.MapGet("/ping", () => "pong"));
        var client = app.GetTestClient();

        var ok = new HttpRequestMessage(HttpMethod.Get, "/ping");
        ok.Headers.Add("X-Correlation-ID", "abc-123");
        Assert.Equal("abc-123", (await client.SendAsync(ok)).Headers.GetValues("X-Correlation-ID").Single());

        var evil = new HttpRequestMessage(HttpMethod.Get, "/ping");
        evil.Headers.TryAddWithoutValidation("X-Correlation-ID", new string('a', 500));
        var replaced = (await client.SendAsync(evil)).Headers.GetValues("X-Correlation-ID").Single();
        Assert.True(Guid.TryParse(replaced, out _));
    }

    [Fact]
    public async Task Metrics_AreServed()
    {
        await using var app = await StartAppAsync();

        var response = await app.GetTestClient().GetAsync("/metrics");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    // ── S-05: migration switch ────────────────────────────────────────────────

    [Theory]
    [InlineData(null, true, false)]
    [InlineData("OnStartup", true, false)]
    [InlineData("Only", true, true)]
    [InlineData("Skip", false, false)]
    public async Task MigrationSwitch(string? mode, bool expectMigrated, bool expectExit)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        if (mode is not null)
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Database:Migrations"] = mode });
        await using var app = builder.Build();
        var migrated = false;

        var exit = await app.RunEduPlatformMigrationsAsync(_ => { migrated = true; return Task.CompletedTask; });

        Assert.Equal(expectMigrated, migrated);
        Assert.Equal(expectExit, exit);
    }

    // ── S-03: resilience ──────────────────────────────────────────────────────

    private sealed class CountingHandler : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        }
    }

    private static (HttpClient Client, CountingHandler Handler) ResilientClient(bool retryUnsafe = false)
    {
        var handler = new CountingHandler();
        var services = new ServiceCollection();
        services.AddHttpClient("test", c => c.BaseAddress = new Uri("http://downstream/"))
            .ConfigurePrimaryHttpMessageHandler(() => handler)
            .AddEduPlatformResilience(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(30), retryUnsafe);
        var client = services.BuildServiceProvider().GetRequiredService<IHttpClientFactory>().CreateClient("test");
        return (client, handler);
    }

    [Fact]
    public async Task Get_IsRetriedOnTransientErrors()
    {
        var (client, handler) = ResilientClient();

        var response = await client.GetAsync("x");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(4, handler.Calls); // 1 + 3 retries
    }

    [Fact]
    public async Task Post_IsNotRetried_UnlessIdempotentOptIn()
    {
        var (client, handler) = ResilientClient();
        await client.PostAsync("x", new StringContent("{}"));
        Assert.Equal(1, handler.Calls);

        var (optIn, optInHandler) = ResilientClient(retryUnsafe: true);
        await optIn.PostAsync("x", new StringContent("{}"));
        Assert.Equal(4, optInHandler.Calls);
    }
}
