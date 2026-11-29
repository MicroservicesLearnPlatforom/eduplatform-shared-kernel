using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace EduPlatform.SharedKernel.Hosting;

/// <summary>JWT validation settings, section <c>JwtSettings</c> (same keys as before: Secret, Issuer, Audience).</summary>
public sealed class JwtSettings
{
    public const string SectionName = "JwtSettings";
    public string Secret { get; set; } = string.Empty;
    public string Issuer { get; set; } = string.Empty;
    public string Audience { get; set; } = string.Empty;
}

/// <summary>Shared service-to-service key, section <c>InternalApi</c> (key <c>InternalApi:Key</c>).</summary>
public sealed class InternalApiSettings
{
    public const string SectionName = "InternalApi";
    public string Key { get; set; } = string.Empty;
}

/// <summary>
/// B-01: fail fast. A missing secret or a publicly known placeholder ("CHANGE_ME...") stops the service at
/// startup instead of running "fine" with a key everybody knows. Placeholders are only accepted in Development
/// (docker compose and dotnet run locally) and in the "Testing" environment of integration tests.
/// </summary>
public static class PlatformSettingsRules
{
    public const int MinSecretLength = 32;

    public static bool AllowsPlaceholders(IHostEnvironment env) => env.IsDevelopment() || env.IsEnvironment("Testing");

    public static bool IsPlaceholder(string? value)
        => !string.IsNullOrEmpty(value)
           && (value.Contains("CHANGE_ME", StringComparison.OrdinalIgnoreCase)
               || value.Contains("CHANGE-ME", StringComparison.OrdinalIgnoreCase)
               || value.Contains("your-secret", StringComparison.OrdinalIgnoreCase));

    public static IEnumerable<string> Validate(string name, string? secret, bool allowPlaceholder)
    {
        if (string.IsNullOrWhiteSpace(secret))
        {
            yield return $"{name} is missing.";
            yield break;
        }
        if (secret.Length < MinSecretLength)
            yield return $"{name} must be at least {MinSecretLength} characters.";
        if (!allowPlaceholder && IsPlaceholder(secret))
            yield return $"{name} is still the placeholder value - set the real secret (environment variable / secret store).";
    }
}

internal sealed class JwtSettingsValidator : IValidateOptions<JwtSettings>
{
    private readonly IHostEnvironment _env;
    public JwtSettingsValidator(IHostEnvironment env) => _env = env;

    public ValidateOptionsResult Validate(string? name, JwtSettings options)
    {
        var errors = PlatformSettingsRules.Validate("JwtSettings:Secret", options.Secret, PlatformSettingsRules.AllowsPlaceholders(_env)).ToList();
        if (string.IsNullOrWhiteSpace(options.Issuer)) errors.Add("JwtSettings:Issuer is missing.");
        if (string.IsNullOrWhiteSpace(options.Audience)) errors.Add("JwtSettings:Audience is missing.");
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}

internal sealed class InternalApiSettingsValidator : IValidateOptions<InternalApiSettings>
{
    private readonly IHostEnvironment _env;
    public InternalApiSettingsValidator(IHostEnvironment env) => _env = env;

    public ValidateOptionsResult Validate(string? name, InternalApiSettings options)
    {
        var errors = PlatformSettingsRules.Validate("InternalApi:Key", options.Key, PlatformSettingsRules.AllowsPlaceholders(_env)).ToList();
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
