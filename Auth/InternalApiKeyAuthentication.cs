using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace EduPlatform.SharedKernel.Auth;

/// <summary>
/// B-02: service-to-service calls carry the shared <c>X-Internal-Key</c> header (sent by the SharedKernel
/// <see cref="Http.InternalAuthHandler"/>). One handler for all services instead of ten slightly different copies.
/// <para>
/// The internal caller is authenticated as "internal service" ONLY - no Admin role (the old copies granted Admin,
/// so the key opened every admin endpoint). Internal endpoints require <see cref="PolicyName"/> explicitly.
/// </para>
/// </summary>
public static class InternalApiAuthDefaults
{
    public const string Scheme = "InternalApi";
    public const string HeaderName = "X-Internal-Key";
    public const string PolicyName = "InternalOnly";
    public const string SourceClaim = "auth_source";
    public const string SourceValue = "internal_api";

    /// <summary>Policy scheme that forwards to the internal-key scheme when the header is present, else to JWT.</summary>
    public const string BearerOrInternalScheme = "BearerOrInternal";
}

public sealed class InternalApiKeyAuthenticationOptions : AuthenticationSchemeOptions
{
    public string ApiKey { get; set; } = string.Empty;
}

public sealed class InternalApiKeyAuthenticationHandler
    : AuthenticationHandler<InternalApiKeyAuthenticationOptions>
{
    public InternalApiKeyAuthenticationHandler(
        IOptionsMonitor<InternalApiKeyAuthenticationOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder)
        : base(options, logger, encoder) { }

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue(InternalApiAuthDefaults.HeaderName, out var provided)
            || string.IsNullOrWhiteSpace(provided))
            return Task.FromResult(AuthenticateResult.NoResult());

        if (!KeyMatches(provided.ToString(), Options.ApiKey))
            return Task.FromResult(AuthenticateResult.Fail("Invalid internal API key."));

        var identity = new ClaimsIdentity(Scheme.Name);
        identity.AddClaim(new Claim(InternalApiAuthDefaults.SourceClaim, InternalApiAuthDefaults.SourceValue));

        return Task.FromResult(AuthenticateResult.Success(
            new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
    }

    /// <summary>Constant-time comparison: the time taken does not reveal how many characters matched.</summary>
    public static bool KeyMatches(string provided, string expected)
        => !string.IsNullOrEmpty(expected)
           && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(provided), Encoding.UTF8.GetBytes(expected));
}

public static class InternalApiKeyExtensions
{
    /// <summary>Registers the internal-key scheme; the key comes from <c>InternalApi:Key</c>.</summary>
    public static AuthenticationBuilder AddEduPlatformInternalApiKey(this AuthenticationBuilder builder, string apiKey)
        => builder.AddScheme<InternalApiKeyAuthenticationOptions, InternalApiKeyAuthenticationHandler>(
            InternalApiAuthDefaults.Scheme, o => o.ApiKey = apiKey);

    /// <summary>Policy for internal endpoints: <c>[Authorize(Policy = InternalApiAuthDefaults.PolicyName)]</c>.</summary>
    public static AuthorizationOptions AddEduPlatformInternalPolicy(this AuthorizationOptions options)
    {
        options.AddPolicy(InternalApiAuthDefaults.PolicyName, policy => policy
            .AddAuthenticationSchemes(InternalApiAuthDefaults.Scheme)
            .RequireAuthenticatedUser()
            .RequireClaim(InternalApiAuthDefaults.SourceClaim, InternalApiAuthDefaults.SourceValue));
        return options;
    }
}
