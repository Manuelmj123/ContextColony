// ContextColony Worker — runs background jobs (indexing, embeddings, consolidation) without serving HTTP.
//
// The Api can run the same workers in-process (Workers:Enabled=true, the default) which is ideal for a single
// container. For larger installs set Workers__Enabled=false on the Api and run N of these: jobs are claimed from the
// Postgres queue with FOR UPDATE SKIP LOCKED, so workers scale horizontally without coordinating with each other,
// and their progress events reach the dashboard through Postgres NOTIFY.

using System.Reflection;
using ContextColony.Infrastructure;
using Npgsql;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Serilog;
using Serilog.Formatting.Compact;

var builder = Host.CreateApplicationBuilder(args);
var config = builder.Configuration;
var version = typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0";

builder.Services.AddSerilog((services, lc) =>
{
    lc.ReadFrom.Configuration(config).ReadFrom.Services(services).Enrich.FromLogContext()
        .MinimumLevel.Override("Microsoft.EntityFrameworkCore", Serilog.Events.LogEventLevel.Warning);
    if (config.GetValue("Logging:Json", false)) lc.WriteTo.Console(new RenderedCompactJsonFormatter());
    else lc.WriteTo.Console(outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {SourceContext}: {Message:lj}{NewLine}{Exception}");
});

var otel = builder.Services.AddOpenTelemetry()
    .ConfigureResource(r => r.AddService("contextcolony-worker", serviceVersion: version))
    .WithTracing(t => t.AddNpgsql().AddSource("ContextColony.*"))
    .WithMetrics(m => m.AddMeter("Npgsql").AddMeter("System.Runtime").AddMeter("ContextColony.*"));
if (!string.IsNullOrWhiteSpace(config["OTEL_EXPORTER_OTLP_ENDPOINT"])) otel.UseOtlpExporter();

builder.Services.AddColonyInfrastructure(config);
builder.Services.AddColonyWorkers(config);

var host = builder.Build();

// Off by default: normally the Api owns migrations. Enable when the worker may start before the Api.
if (config.GetValue("Database:AutoMigrate", false)) await host.Services.MigrateColonyDatabaseAsync();

await host.RunAsync();
