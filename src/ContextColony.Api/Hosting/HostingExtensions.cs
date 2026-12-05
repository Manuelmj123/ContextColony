using System.Reflection;
using System.Security.Claims;
using System.Threading.RateLimiting;
using ContextColony.Api.Auth;
using ContextColony.Api.Services;
using ContextColony.Api.Validation;
using ContextColony.Application.Abstractions;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Npgsql;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace ContextColony.Api.Hosting;

public static class AppInfo
{
    public static string Version { get; } =
        typeof(AppInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
        ?? typeof(AppInfo).Assembly.GetName().Version?.ToString() ?? "0.0.0";

    public static string PublicUrl(IConfiguration c) => (c["App:PublicUrl"] is { Length: > 0 } u ? u : "http://localhost:8080").TrimEnd('/');
}

public static class RateLimitPolicies
{
    public const string Mcp = "mcp";
    public const string Login = "login";
    public const string Webhook = "webhook";

    /// <summary>
    /// Fixed-window limits. MCP is partitioned per agent (falls back to client IP) so one runaway agent loop cannot
    /// starve the others; login/setup are limited per IP to slow down password guessing.
    /// </summary>
    public static IServiceCollection AddColonyRateLimiting(this IServiceCollection services, IConfiguration configuration)
    {
        var mcpPerMinute = Math.Max(1, configuration.GetValue("Mcp:RateLimitPerMinute", 120));
        var loginPerMinute = Math.Max(1, configuration.GetValue("Auth:LoginRateLimitPerMinute", 10));
        services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            o.OnRejected = async (ctx, ct) =>
            {
                if (ctx.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retry))
                    ctx.HttpContext.Response.Headers.RetryAfter = ((int)retry.TotalSeconds).ToString();
                await ctx.HttpContext.Response.WriteAsJsonAsync(new { title = "Too many requests", status = 429 }, options: null, contentType: "application/problem+json", ct);
            };
            o.AddPolicy(Mcp, http => RateLimitPartition.GetFixedWindowLimiter(
                http.User.FindFirstValue(ClaimTypes.NameIdentifier) is { } id ? "agent:" + id : "ip:" + http.Connection.RemoteIpAddress,
                _ => new FixedWindowRateLimiterOptions { PermitLimit = mcpPerMinute, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
            o.AddPolicy(Login, http => RateLimitPartition.GetFixedWindowLimiter(
                "ip:" + http.Connection.RemoteIpAddress,
                _ => new FixedWindowRateLimiterOptions { PermitLimit = loginPerMinute, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
            o.AddPolicy(Webhook, http => RateLimitPartition.GetFixedWindowLimiter(
                "ip:" + http.Connection.RemoteIpAddress,
                _ => new FixedWindowRateLimiterOptions { PermitLimit = 120, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
        });
        return services;
    }
}

public static class ObservabilityExtensions
{
    /// <summary>Traces + metrics for ASP.NET Core, HttpClient and Npgsql. Exported via OTLP only when an endpoint is configured.</summary>
    public static IServiceCollection AddColonyTelemetry(this IServiceCollection services, IConfiguration configuration, string serviceName)
    {
        var builder = services.AddOpenTelemetry()
            .ConfigureResource(r => r.AddService(serviceName, serviceVersion: AppInfo.Version))
            .WithTracing(t => t.AddAspNetCoreInstrumentation(o => o.Filter = ctx => !ctx.Request.Path.StartsWithSegments("/health"))
                .AddHttpClientInstrumentation()
                .AddNpgsql())
            .WithMetrics(m => m.AddAspNetCoreInstrumentation().AddHttpClientInstrumentation().AddRuntimeMeters().AddMeter("Npgsql"));
        if (!string.IsNullOrWhiteSpace(configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]))
            builder.UseOtlpExporter();
        return services;
    }

    private static MeterProviderBuilder AddRuntimeMeters(this MeterProviderBuilder m) => m.AddMeter("System.Runtime");
}

/// <summary>Readiness: can we reach Postgres?</summary>
public sealed class DatabaseHealthCheck(NpgsqlDataSource dataSource) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default)
    {
        try
        {
            await using var cmd = dataSource.CreateCommand("SELECT 1");
            await cmd.ExecuteScalarAsync(ct);
            return HealthCheckResult.Healthy();
        }
        catch (Exception ex)
        {
            return HealthCheckResult.Unhealthy("Database unreachable", ex);
        }
    }
}

/// <summary>
/// Maps exceptions thrown by services to RFC 7807 responses. Services signal intent with standard exception types
/// (not found / forbidden / invalid argument / rule violation); anything else is a 500 without internals.
/// </summary>
public sealed class ApiExceptionHandler(IProblemDetailsService problemDetails, ILogger<ApiExceptionHandler> logger) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext http, Exception exception, CancellationToken ct)
    {
        var (status, title, detail) = exception switch
        {
            KeyNotFoundException e => (404, "Not found", e.Message),
            UnauthorizedAccessException e => (403, "Forbidden", e.Message),
            ArgumentException e => (400, "Invalid request", e.Message),
            BadHttpRequestException e => (e.StatusCode, "Bad request", e.Message),
            DbUpdateException { InnerException: PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } } => (409, "Conflict", "A record with the same unique value already exists."),
            InvalidOperationException e when e.Source?.StartsWith("ContextColony", StringComparison.Ordinal) == true => (409, "Conflict", e.Message),
            OperationCanceledException when http.RequestAborted.IsCancellationRequested => (499, "Client closed request", (string?)null),
            _ => (500, "Internal server error", (string?)null),
        };
        if (status == 500) logger.LogError(exception, "Unhandled exception for {Method} {Path}", http.Request.Method, http.Request.Path);
        http.Response.StatusCode = status;
        return await problemDetails.TryWriteAsync(new ProblemDetailsContext
        {
            HttpContext = http,
            Exception = exception,
            ProblemDetails = new ProblemDetails { Status = status, Title = title, Detail = detail },
        });
    }
}

public static class StartupTasks
{
    /// <summary>
    /// Unattended bootstrap for scripted deployments: if the database has no users and
    /// <c>Auth:BootstrapAdminEmail</c>/<c>Auth:BootstrapAdminPassword</c> are set, create that admin and a "Default" workspace.
    /// </summary>
    public static async Task BootstrapAdminAsync(this IServiceProvider services, IConfiguration configuration, ILogger logger)
    {
        var email = configuration["Auth:BootstrapAdminEmail"];
        var password = configuration["Auth:BootstrapAdminPassword"];
        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(password)) return;

        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IColonyDbContext>();
        if (await db.Users.AnyAsync()) return;

        var v = new Validator();
        var normalizedEmail = v.Email("Auth:BootstrapAdminEmail", email);
        v.Password("Auth:BootstrapAdminPassword", password);
        if (!v.IsValid)
        {
            logger.LogError("Bootstrap admin not created: invalid Auth:BootstrapAdminEmail or Auth:BootstrapAdminPassword (min 8 chars).");
            return;
        }
        var accounts = scope.ServiceProvider.GetRequiredService<AccountService>();
        var user = accounts.NewUser(normalizedEmail, "Administrator", password, isAdmin: true);
        db.Users.Add(user);
        var ws = await accounts.NewWorkspaceAsync("Default", "Created by unattended bootstrap", user.Id, CancellationToken.None);
        await db.SaveChangesAsync();
        await scope.ServiceProvider.GetRequiredService<IAuditLogger>()
            .LogAsync(new ActorContext(Domain.Enums.ActorType.System, "bootstrap", ws.Id), "setup.bootstrap", "user", user.Id.ToString(), new { user.Email });
        logger.LogInformation("Bootstrap admin {Email} and workspace 'Default' created.", user.Email);
    }
}
