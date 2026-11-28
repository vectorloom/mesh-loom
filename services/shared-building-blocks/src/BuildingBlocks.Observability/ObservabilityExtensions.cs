using System.Reflection;
using Azure.Monitor.OpenTelemetry.Exporter;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Serilog;

namespace BuildingBlocks.Observability;

/// <summary>
/// The one observability entry point every host calls (Milestone 6): Serilog for logs,
/// OpenTelemetry for traces and metrics, health checks as telemetry. It replaces the Serilog block
/// that had been copied into nine places.
/// </summary>
public static class ObservabilityExtensions
{
    /// <summary>How often the health check publisher runs every check (and so how fresh the
    /// health metric is). The first run is 5 s after start.</summary>
    public static readonly TimeSpan HealthPublishPeriod = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Adds logs, traces, metrics and health telemetry for the service called
    /// <paramref name="serviceName"/>: the Serilog "Service" property and the OpenTelemetry
    /// service.name are both this value.
    /// <list type="bullet">
    /// <item><b>Logs:</b> Serilog to the console and Seq (Seq:ServerUrl), enriched from the
    /// LogContext and with "Service". Every event carries the current TraceId and SpanId (Serilog
    /// captures them from Activity.Current; the Seq sink writes them as @TraceId/@SpanId). When
    /// telemetry is exported (OTLP or Azure Monitor), Serilog also hands each event to the
    /// OpenTelemetry logger provider, which sends it there.</item>
    /// <item><b>Traces:</b> ASP.NET Core (without /health and /health/ready), HttpClient (without
    /// calls to another service's /health), MassTransit, the Azure SDK senders (Service Bus, Event
    /// Grid), EF Core (without statement text), and our own "MeshLoom" and "MeshLoom.*" sources. The default
    /// sampler, parent-based always-on: every trace is kept, and a span whose parent wasn't
    /// recorded (a filtered health request) isn't either. In Azure, set OTEL_TRACES_SAMPLER and
    /// OTEL_TRACES_SAMPLER_ARG for parent-based ratio sampling; nothing here overrides them.</item>
    /// <item><b>Metrics:</b> .NET runtime, ASP.NET Core, HttpClient, and every "MeshLoom.*"
    /// meter (health, business metrics).</item>
    /// <item><b>Exporters:</b> chosen from configuration by <see cref="TelemetryExporters"/>.</item>
    /// </list>
    /// </summary>
    /// <param name="configure">Host-specific additions: the Functions worker adds
    /// UseFunctionsWorkerDefaults; tests add in-memory exporters.</param>
    public static TBuilder AddObservability<TBuilder>(this TBuilder builder, string serviceName, Action<ObservabilityOptions>? configure = null)
        where TBuilder : IHostApplicationBuilder
    {
        var options = new ObservabilityOptions();
        configure?.Invoke(options);
        var exporters = TelemetryExporters.From(builder.Configuration);

        // Whether incoming traceparent is continued (default yes; a public-facing host in Azure
        // turns it off, see IncomingTraceContext).
        if (builder.Configuration.GetValue(IncomingTraceContext.AcceptKey, true))
        {
            IncomingTraceContext.RestoreDefault();
        }
        else
        {
            builder.Services.AddSingleton(IncomingTraceContext.Ignore());
        }

        // The Azure SDKs publish their spans through ActivitySource only with this switch on.
        AppContext.SetSwitch("Azure.Experimental.EnableActivitySource", true);

        AddSerilog(builder, serviceName, exporters);

        var otel = builder.Services.AddOpenTelemetry()
            .ConfigureResource(resource => resource
                .AddService(serviceName, serviceVersion: ServiceVersion())
                .AddAttributes([new("deployment.environment", builder.Environment.EnvironmentName)]))
            .WithTracing(tracing =>
            {
                tracing
                    .AddSource(MeshLoomTelemetry.Name, MeshLoomTelemetry.Name + ".*")
                    .AddSource("MassTransit")
                    .AddSource(AzureSdkSources)
                    .AddAspNetCoreInstrumentation(o => o.Filter = context => !IsHealthPath(context.Request.Path))
                    .AddHttpClientInstrumentation(o => o.FilterHttpRequestMessage = request => !IsHealthPath(request.RequestUri?.AbsolutePath))
                    .AddEntityFrameworkCoreInstrumentation()

                    // Before every exporter, so what they see is already filtered and cleaned.
                    .AddProcessor(new TelemetryHygieneProcessor())
                    .AddProcessor(new BackgroundClientSpanFilter());

                options.ConfigureTracing?.Invoke(tracing);

                if (exporters.Otlp)
                {
                    tracing.AddOtlpExporter();
                }

                if (exporters.AzureMonitorConnectionString is { } connectionString)
                {
                    tracing.AddAzureMonitorTraceExporter(o => o.ConnectionString = connectionString);
                }
            })
            .WithMetrics(metrics =>
            {
                metrics
                    .AddMeter(MeshLoomTelemetry.Name + ".*")
                    .AddRuntimeInstrumentation()
                    .AddAspNetCoreInstrumentation()
                    .AddHttpClientInstrumentation();

                options.ConfigureMetrics?.Invoke(metrics);

                if (exporters.Otlp)
                {
                    metrics.AddOtlpExporter();
                }

                if (exporters.AzureMonitorConnectionString is { } connectionString)
                {
                    metrics.AddAzureMonitorMetricExporter(o => o.ConnectionString = connectionString);
                }
            });

        if (exporters.ExportsLogs)
        {
            otel.WithLogging(
                logging =>
                {
                    logging.AddProcessor(new LogHygieneProcessor());
                    options.ConfigureLogging?.Invoke(logging);

                    if (exporters.Otlp)
                    {
                        logging.AddOtlpExporter();
                    }

                    if (exporters.AzureMonitorConnectionString is { } connectionString)
                    {
                        logging.AddAzureMonitorLogExporter(o => o.ConnectionString = connectionString);
                    }
                },
                logger =>
                {
                    logger.IncludeScopes = true;
                    logger.IncludeFormattedMessage = true;
                });
        }

        options.ConfigureOpenTelemetry?.Invoke(otel);

        builder.Services.AddHealthChecks();
        builder.Services.AddSingleton<IHealthCheckPublisher, HealthCheckTelemetryPublisher>();
        builder.Services.Configure<HealthCheckPublisherOptions>(o =>
        {
            o.Delay = TimeSpan.FromSeconds(5);
            o.Period = HealthPublishPeriod;
        });

        return builder;
    }

    /// <summary>The Azure SDK ActivitySources traced: the two senders. Their receivers and the
    /// administration clients are left out: Workers.Notification's 50 s long-poll and MassTransit's
    /// topology checks would only add noise, and the consume side is already traced by
    /// MassTransit and the Functions host.</summary>
    public static readonly string[] AzureSdkSources =
    [
        "Azure.Messaging.ServiceBus.ServiceBusSender",
        "Azure.Messaging.EventGrid.Namespaces.EventGridSenderClient",
    ];

    /// <summary>/health and /health/ready, on any service: polled every 15 s by compose's
    /// healthchecks and by the workers' readiness checks, so tracing them is noise.</summary>
    public static bool IsHealthPath(string? path) =>
        path is not null
        && (path.EndsWith("/health", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith("/health/ready", StringComparison.OrdinalIgnoreCase));

    private static bool IsHealthPath(PathString path) => IsHealthPath(path.Value);

    private static void AddSerilog(IHostApplicationBuilder builder, string serviceName, TelemetryExporters exporters)
    {
        if (exporters.ExportsLogs)
        {
            // Serilog forwards to the registered logger providers (writeToProviders below), so the
            // framework's own console, debug and event-source providers must go, or every line would
            // print twice. The OpenTelemetry provider is added after this, by WithLogging.
            builder.Logging.ClearProviders();
        }

        // One logger per host (preserveStaticLogger), not the process-wide Log.Logger: test hosts
        // running side by side would otherwise write into each other's sinks (Milestone 5).
        builder.Services.AddSerilog(
            (services, configuration) => configuration
                .ReadFrom.Configuration(services.GetRequiredService<IConfiguration>())
                .ReadFrom.Services(services)
                .Enrich.FromLogContext()
                .Enrich.WithProperty("Service", serviceName)
                .Enrich.With(new LogEventRedactionEnricher())
                .WriteTo.Console(outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj} {TraceId}{NewLine}{Exception}")
                .WriteTo.Seq(services.GetRequiredService<IConfiguration>()[TelemetryExporters.SeqServerUrlKey] ?? "http://localhost:5341"),
            preserveStaticLogger: true,
            writeToProviders: exporters.ExportsLogs);
    }

    private static string ServiceVersion()
    {
        var version = Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";
        var plus = version.IndexOf('+');
        return plus > 0 ? version[..plus] : version;
    }
}

/// <summary>Host-specific additions to <see cref="ObservabilityExtensions.AddObservability"/>.</summary>
public sealed class ObservabilityOptions
{
    /// <summary>Runs after the shared OpenTelemetry setup (the Functions worker: UseFunctionsWorkerDefaults).</summary>
    public Action<OpenTelemetryBuilder>? ConfigureOpenTelemetry { get; set; }

    /// <summary>Extra tracing configuration, before the configured exporters (tests: an in-memory exporter).</summary>
    public Action<TracerProviderBuilder>? ConfigureTracing { get; set; }

    /// <summary>Extra metrics configuration, before the configured exporters.</summary>
    public Action<MeterProviderBuilder>? ConfigureMetrics { get; set; }

    /// <summary>Extra OpenTelemetry logging configuration, after the hygiene processor and before
    /// the configured exporters. Only runs when logs are exported (OTLP or Azure Monitor).</summary>
    public Action<LoggerProviderBuilder>? ConfigureLogging { get; set; }
}
