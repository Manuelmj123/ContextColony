using System.Text.Json.Serialization;
using ContextColony.Api.Auth;
using ContextColony.Api.Endpoints;
using ContextColony.Api.Hosting;
using ContextColony.Api.Mcp;
using ContextColony.Api.Realtime;
using ContextColony.Api.Services;
using ContextColony.Infrastructure;
using ContextColony.Mcp;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.HttpOverrides;
using Serilog;
using Serilog.Formatting.Compact;

var builder = WebApplication.CreateBuilder(args);
var config = builder.Configuration;

// ---------- Logging: Serilog console (compact JSON for log shippers when Logging:Json=true) ----------
builder.Services.AddSerilog((services, lc) =>
{
    lc.ReadFrom.Configuration(config).ReadFrom.Services(services).Enrich.FromLogContext()
        .MinimumLevel.Override("Microsoft.AspNetCore", Serilog.Events.LogEventLevel.Warning)
        .MinimumLevel.Override("Microsoft.EntityFrameworkCore", Serilog.Events.LogEventLevel.Warning);
    if (config.GetValue("Logging:Json", false)) lc.WriteTo.Console(new RenderedCompactJsonFormatter());
    else lc.WriteTo.Console(outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {SourceContext}: {Message:lj}{NewLine}{Exception}");
});
builder.Services.AddColonyTelemetry(config, "contextcolony-api");

// ---------- Core services ----------
builder.Services.AddColonyInfrastructure(config);
var workersEnabled = config.GetValue("Workers:Enabled", true);
if (workersEnabled) builder.Services.AddColonyWorkers(config); // set Workers__Enabled=false when scaling out dedicated Worker containers

builder.Services.AddScoped<AccountService>();
builder.Services.AddScoped<StatsService>();
builder.Services.AddHttpContextAccessor();
builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<ApiExceptionHandler>();
builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
    o.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.Never;
});
builder.Services.AddHealthChecks().AddCheck<DatabaseHealthCheck>("database", tags: ["ready"]);
builder.Services.AddColonyAuth();
builder.Services.AddColonyRateLimiting(config);

// Behind a reverse proxy (Caddy, nginx, Azure Container Apps) the original scheme/IP arrive in X-Forwarded-* headers.
// The container is expected to be reachable only through the proxy, so all proxies are trusted by default.
builder.Services.Configure<ForwardedHeadersOptions>(o =>
{
    o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedHost;
    if (config.GetValue("App:TrustAllProxies", true))
    {
        o.KnownIPNetworks.Clear();
        o.KnownProxies.Clear();
    }
});

// CORS only for the Vite dev server (in production the dashboard is served from this same origin).
var devOrigins = config.GetSection("App:DevCorsOrigins").Get<string[]>()
                 ?? (config["App:DevCorsOrigins"]?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? []);
if (devOrigins.Length > 0)
    builder.Services.AddCors(o => o.AddDefaultPolicy(p => p.WithOrigins(devOrigins).AllowAnyHeader().AllowAnyMethod().AllowCredentials()));

builder.Services.AddSignalR().AddJsonProtocol(o =>
{
    o.PayloadSerializerOptions.PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase;
    o.PayloadSerializerOptions.Converters.Add(new JsonStringEnumConverter());
});
builder.Services.AddHostedService<PostgresEventListener>();

// ---------- MCP (Streamable HTTP) ----------
// Stateless mode: no server-side session, every JSON-RPC request is self-contained and authenticated by its bearer key.
// That means any Api replica can serve any request (no sticky sessions) — the right trade-off for a tool-only server
// that never needs server→client requests (sampling/elicitation).
builder.Services.AddScoped<IMcpActorAccessor, HttpMcpActorAccessor>();
builder.Services.AddMcpServer(o => ColonyMcp.Configure(o, AppInfo.Version))
    .WithHttpTransport(o => o.Stateless = true)
    .WithColonyTools();

var app = builder.Build();

// ---------- Startup tasks ----------
if (config.GetValue("Database:AutoMigrate", true)) await app.Services.MigrateColonyDatabaseAsync();
await app.Services.BootstrapAdminAsync(config, app.Logger);

// ---------- Pipeline ----------
app.UseForwardedHeaders();
app.UseSerilogRequestLogging(o => o.GetLevel = (ctx, _, ex) =>
    ex is not null || ctx.Response.StatusCode >= 500 ? Serilog.Events.LogEventLevel.Error
    : ctx.Request.Path.StartsWithSegments("/health") ? Serilog.Events.LogEventLevel.Verbose
    : Serilog.Events.LogEventLevel.Information);
app.UseExceptionHandler();
app.UseStatusCodePages();
if (devOrigins.Length > 0) app.UseCors();
app.UseDefaultFiles();
app.UseStaticFiles(); // the Docker image copies the built dashboard into wwwroot; absent in dev → no-op
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();

app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false }).AllowAnonymous();
app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = c => c.Tags.Contains("ready") }).AllowAnonymous();

app.MapSetupAndAuthEndpoints();
app.MapSystemEndpoints();
app.MapWebhookEndpoints();
var workspace = app.MapGroup("/api/workspaces/{ws:guid}").AddEndpointFilter<WorkspaceAccessFilter>();
app.MapWorkspaceEndpoints(workspace);
workspace.MapRepositoryEndpoints();
workspace.MapJobAndGraphEndpoints();
workspace.MapKnowledgeEndpoints();
workspace.MapSearchEndpoints();
workspace.MapAgentEndpoints();

app.MapHub<EventsHub>("/hubs/events");
app.MapMcp("/mcp").RequireAuthorization(AuthConstants.AgentPolicy).RequireRateLimiting(RateLimitPolicies.Mcp);

// SPA fallback: unknown non-API paths serve the dashboard's index.html (client-side routing); API paths get a JSON 404.
app.MapFallback(async ctx =>
{
    var path = ctx.Request.Path;
    var index = app.Environment.WebRootFileProvider.GetFileInfo("index.html");
    if (path.StartsWithSegments("/api") || path.StartsWithSegments("/mcp") || path.StartsWithSegments("/hubs") || path.StartsWithSegments("/health")
        || !HttpMethods.IsGet(ctx.Request.Method) || !index.Exists)
    {
        ctx.Response.StatusCode = StatusCodes.Status404NotFound;
        await ctx.Response.WriteAsJsonAsync(new { title = "Not found", status = 404 }, options: null, contentType: "application/problem+json");
        return;
    }
    ctx.Response.ContentType = "text/html; charset=utf-8";
    ctx.Response.Headers.CacheControl = "no-cache";
    await ctx.Response.SendFileAsync(index);
}).AllowAnonymous();

app.Run();

/// <summary>Exposed for WebApplicationFactory-based integration tests.</summary>
public partial class Program;
