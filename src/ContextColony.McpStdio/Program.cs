// contextcolony-mcp — ContextColony MCP server over stdio.
//
// Why stdio in addition to Streamable HTTP? Some setups prefer the agent to spawn a local process: no port to expose,
// no TLS, and the process lifetime is tied to the agent session. The agent launches this binary (typically via
// `docker exec -i contextcolony contextcolony-mcp`) and speaks JSON-RPC over stdin/stdout.
//
// IMPORTANT: stdout carries the protocol. Every log line goes to stderr, and nothing else may write to stdout.

using System.Reflection;
using ContextColony.Application.Abstractions;
using ContextColony.Infrastructure;
using ContextColony.Mcp;
using ContextColony.McpStdio;
using ContextColony.Mcp.Security;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory, // find appsettings.json next to the binary regardless of the caller's cwd
});

builder.Logging.ClearProviders();
builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);

var apiKey = Environment.GetEnvironmentVariable(StdioMcpActorAccessor.ApiKeyVariable)?.Trim();
if (string.IsNullOrEmpty(apiKey))
    return Fail($"{StdioMcpActorAccessor.ApiKeyVariable} is not set. Create an agent in the ContextColony dashboard (Agents page) and pass its key, e.g. docker exec -i -e {StdioMcpActorAccessor.ApiKeyVariable}=cc_... contextcolony contextcolony-mcp");
if (!ApiKeys.IsWellFormed(apiKey))
    return Fail($"{StdioMcpActorAccessor.ApiKeyVariable} does not look like a ContextColony agent key (expected 'cc_' followed by 40 characters).");
if (string.IsNullOrWhiteSpace(builder.Configuration.GetConnectionString("Colony")))
    return Fail("ConnectionStrings__Colony is not set (inside the ContextColony container it is provided automatically).");

var version = typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0";

builder.Services.AddColonyInfrastructure(builder.Configuration); // no workers, no migrations: this process only serves tools
builder.Services.AddSingleton(new StdioApiKey(apiKey));
builder.Services.AddScoped<IMcpActorAccessor, StdioMcpActorAccessor>();
builder.Services.AddMcpServer(o => ColonyMcp.Configure(o, version))
    .WithStdioServerTransport()
    .WithColonyTools();

var host = builder.Build();

// Fail fast with a clear message instead of letting the agent discover a broken server one tool call at a time.
try
{
    await using var scope = host.Services.CreateAsyncScope();
    var actor = await scope.ServiceProvider.GetRequiredService<IMcpActorAccessor>().GetActorAsync();
    if (actor is null) return Fail("The API key was not found or has been revoked.");
    host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("contextcolony-mcp")
        .LogInformation("ContextColony MCP (stdio) ready for agent {Agent} in workspace {Workspace}", actor.Name, actor.WorkspaceId);
}
catch (Exception ex)
{
    return Fail("Cannot connect to the ContextColony database: " + ex.Message);
}

await host.RunAsync();
return 0;

static int Fail(string message)
{
    Console.Error.WriteLine("contextcolony-mcp: " + message);
    return 1;
}
