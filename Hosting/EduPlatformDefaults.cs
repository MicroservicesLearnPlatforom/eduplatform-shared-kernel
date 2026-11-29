using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using EduPlatform.SharedKernel.Auth;
using EduPlatform.SharedKernel.Http;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Models;

namespace EduPlatform.SharedKernel.Hosting;

/// <summary>Service-specific switches for <see cref="EduPlatformDefaults.AddEduPlatformDefaults"/>.</summary>
public sealed class EduPlatformDefaultsOptions
{
    /// <summary>JWT + internal key. Off only for services without any HTTP API for users (email).</summary>
    public bool UseAuthentication { get; set; } = true;

    /// <summary>Paths where SignalR sends the token as <c>?access_token=</c> (WebSockets cannot set headers), e.g. "/hubs".</summary>
    public List<string> QueryStringTokenPaths { get; } = new();

    /// <summary>Last word on the JWT bearer options (e.g. identity: ClockSkew = 0).</summary>
    public Action<JwtBearerOptions>? ConfigureJwtBearer { get; set; }

    /// <summary>Additional authorization policies; the "InternalOnly" policy is always registered.</summary>
    public Action<AuthorizationOptions>? ConfigureAuthorization { get; set; }

    /// <summary>Swagger is served in Development or with <c>Swagger:Enabled=true</c> (E-06: never by accident in Production).</summary>
    public string? SwaggerTitle { get; set; }
}

/// <summary>
/// E-06: one place for what every service needs - instead of 20 Program.cs files that each do it a bit differently.
/// <code>
/// var builder = WebApplication.CreateBuilder(args);
/// builder.AddEduPlatformDefaults("course-service");
/// builder.Services.AddControllers();
/// builder.Services.AddCourseInfrastructure(builder.Configuration);
/// builder.Services.AddHealthChecks().AddEduPlatformDbContextCheck&lt;CourseDbContext&gt;();
/// var app = builder.Build();
/// app.UseEduPlatformDefaults();
/// if (await app.RunEduPlatformMigrationsAsync(sp => sp.GetRequiredService&lt;CourseDbContext&gt;().Database.MigrateAsync())) return;
/// app.MapControllers();
/// app.Run();
/// </code>
/// </summary>
public static class EduPlatformDefaults
{
    public static WebApplicationBuilder AddEduPlatformDefaults(
        this WebApplicationBuilder builder,
        string serviceName,
        Action<EduPlatformDefaultsOptions>? configure = null)
    {
        var options = new EduPlatformDefaultsOptions { SwaggerTitle = serviceName };
        configure?.Invoke(options);
        builder.Services.AddSingleton(options);

        builder.AddEduPlatformObservability(serviceName);
        builder.Services.AddEduPlatformExceptionHandling();
        builder.Services.AddHttpContextAccessor();
        // S-04: live/ready base checks; services add theirs with builder.Services.AddHealthChecks().AddEduPlatformDbContextCheck<T>()
        builder.Services.AddEduPlatformHealthChecks(builder.Configuration);

        if (options.UseAuthentication)
            AddAuthentication(builder, options);

        if (IsSwaggerEnabled(builder.Environment, builder.Configuration))
            AddSwagger(builder.Services, options.SwaggerTitle ?? serviceName);

        return builder;
    }

    /// <summary>
    /// Fixed middleware order: errors -> correlation id -> logging/metrics -> swagger -> (service middleware)
    /// -> authentication -> authorization -> health endpoints.
    /// </summary>
    public static WebApplication UseEduPlatformDefaults(this WebApplication app, Action<WebApplication>? beforeAuthentication = null)
    {
        var options = app.Services.GetRequiredService<EduPlatformDefaultsOptions>();

        app.UseEduPlatformExceptionHandling();
        app.UseMiddleware<CorrelationIdMiddleware>();
        app.UseEduPlatformObservability();

        if (IsSwaggerEnabled(app.Environment, app.Configuration))
        {
            app.UseSwagger();
            app.UseSwaggerUI();
            app.MapGet("/", () => Results.Redirect("/swagger")).ExcludeFromDescription();
        }

        beforeAuthentication?.Invoke(app);

        if (options.UseAuthentication)
        {
            app.UseAuthentication();
            app.UseAuthorization();
        }

        app.MapEduPlatformHealthChecks();
        return app;
    }

    /// <summary>
    /// S-05 switch <c>Database:Migrations</c> = OnStartup (default) | Only (apply + seed, then exit - the
    /// "&lt;service&gt;-migrate" container in compose) | Skip. Returns true when the process should exit.
    /// </summary>
    public static async Task<bool> RunEduPlatformMigrationsAsync(this WebApplication app, Func<IServiceProvider, Task> migrate)
    {
        var mode = app.Configuration["Database:Migrations"] ?? "OnStartup";
        var only = string.Equals(mode, "Only", StringComparison.OrdinalIgnoreCase);
        var skip = string.Equals(mode, "Skip", StringComparison.OrdinalIgnoreCase);

        if (only || !skip)
        {
            using var scope = app.Services.CreateScope();
            await migrate(scope.ServiceProvider);
        }

        if (only)
            app.Logger.LogInformation("Database migrations applied (Database:Migrations=Only), exiting.");
        return only;
    }

    public static bool IsSwaggerEnabled(IHostEnvironment env, IConfiguration configuration)
        => env.IsDevelopment() || configuration.GetValue<bool>("Swagger:Enabled");

    private static void AddAuthentication(WebApplicationBuilder builder, EduPlatformDefaultsOptions options)
    {
        var services = builder.Services;

        // B-01: validated at startup - missing values or placeholders (outside Development) stop the service
        services.AddSingleton<IValidateOptions<JwtSettings>, JwtSettingsValidator>();
        services.AddOptions<JwtSettings>().BindConfiguration(JwtSettings.SectionName).ValidateOnStart();
        services.AddSingleton<IValidateOptions<InternalApiSettings>, InternalApiSettingsValidator>();
        services.AddOptions<InternalApiSettings>().BindConfiguration(InternalApiSettings.SectionName).ValidateOnStart();

        services.AddAuthentication(o =>
            {
                o.DefaultAuthenticateScheme = InternalApiAuthDefaults.BearerOrInternalScheme;
                o.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
            })
            .AddPolicyScheme(InternalApiAuthDefaults.BearerOrInternalScheme, "Bearer or internal API key", o =>
                o.ForwardDefaultSelector = ctx =>
                    ctx.Request.Headers.ContainsKey(InternalApiAuthDefaults.HeaderName)
                        ? InternalApiAuthDefaults.Scheme
                        : JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer()
            .AddScheme<InternalApiKeyAuthenticationOptions, InternalApiKeyAuthenticationHandler>(InternalApiAuthDefaults.Scheme, _ => { });

        services.AddOptions<InternalApiKeyAuthenticationOptions>(InternalApiAuthDefaults.Scheme)
            .Configure<IOptions<InternalApiSettings>>((o, s) => o.ApiKey = s.Value.Key);

        services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
            .Configure<IOptions<JwtSettings>>((o, s) =>
            {
                var jwt = s.Value;
                // claims keep the names identity issued ("sub", "email", role = ClaimTypes.Role); identity also
                // writes ClaimTypes.NameIdentifier, which ICurrentUserService implementations read
                o.MapInboundClaims = false;
                o.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuerSigningKey = true,
                    IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwt.Secret)),
                    ValidateIssuer = true,
                    ValidIssuer = jwt.Issuer,
                    ValidateAudience = true,
                    ValidAudience = jwt.Audience,
                    ValidateLifetime = true,
                    NameClaimType = JwtRegisteredClaimNames.Sub,
                    RoleClaimType = ClaimTypes.Role
                };

                if (options.QueryStringTokenPaths.Count > 0)
                {
                    o.Events ??= new JwtBearerEvents();
                    var previous = o.Events.OnMessageReceived;
                    o.Events.OnMessageReceived = async ctx =>
                    {
                        await previous(ctx);
                        var token = ctx.Request.Query["access_token"];
                        if (!string.IsNullOrEmpty(token)
                            && options.QueryStringTokenPaths.Any(p => ctx.HttpContext.Request.Path.StartsWithSegments(p)))
                            ctx.Token = token;
                    };
                }

                options.ConfigureJwtBearer?.Invoke(o);
            });

        services.AddAuthorization(o =>
        {
            o.AddEduPlatformInternalPolicy();
            options.ConfigureAuthorization?.Invoke(o);
        });

        // S-07: revoked access tokens (logout, sign out everywhere, freeze/delete) are rejected in every service
        services.AddEduPlatformTokenRevocation(builder.Configuration);
    }

    private static void AddSwagger(IServiceCollection services, string title)
    {
        services.AddEndpointsApiExplorer();
        services.AddSwaggerGen(c =>
        {
            c.SwaggerDoc("v1", new OpenApiInfo { Title = title, Version = "v1" });
            c.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
            {
                Description = "JWT Authorization header. Example: \"Bearer {token}\"",
                Name = "Authorization",
                In = ParameterLocation.Header,
                Type = SecuritySchemeType.ApiKey,
                Scheme = "Bearer"
            });
            c.AddSecurityRequirement(new OpenApiSecurityRequirement
            {
                {
                    new OpenApiSecurityScheme { Reference = new OpenApiReference { Type = ReferenceType.SecurityScheme, Id = "Bearer" } },
                    Array.Empty<string>()
                }
            });
            // several services have DTOs with the same name in different namespaces
            c.CustomSchemaIds(t => t.FullName?.Replace('+', '.'));
        });
    }
}
