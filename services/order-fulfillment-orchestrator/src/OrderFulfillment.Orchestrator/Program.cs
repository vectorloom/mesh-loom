using Azure.Messaging.ServiceBus;
using BuildingBlocks.Messaging;
using BuildingBlocks.Messaging.Workers;
using BuildingBlocks.Observability;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Builder;
using Microsoft.Azure.Functions.Worker.OpenTelemetry;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OpenTelemetry.Trace;
using OrderFulfillment.Orchestrator;
using OrderFulfillment.Orchestrator.Clients;
using OrderFulfillment.Orchestrator.Messaging;
using OrderFulfillment.Orchestrator.Saga;

var builder = FunctionsApplication.CreateBuilder(args);

builder.ConfigureFunctionsWebApplication();

// Explicit settings (resilience, saga timeouts), read from the app's own folder: the Functions
// host's working directory isn't the app's. Environment variables still override them.
builder.Configuration.Sources.Insert(0, new Microsoft.Extensions.Configuration.Json.JsonConfigurationSource
{
    Path = Path.Combine(AppContext.BaseDirectory, "appsettings.json"),
    Optional = true,
    ReloadOnChange = false,
});

// Logs, traces and metrics like every other host (BuildingBlocks.Observability), plus the Functions
// worker's own instrumentation, so the worker's spans continue the host's invocation (the host
// itself exports its trigger, orchestration and activity spans: docs/architecture.md section 2d).
// Azure Monitor when APPLICATIONINSIGHTS_CONNECTION_STRING is set, as before Milestone 6.
//
// The Durable Task SDK's own source matters: only when something listens to it does the Durable
// client create its create_orchestration span and hand the host the trace context, and only then
// does the host emit the orchestration and activity spans in the order's trace (checked live in
// Milestone 6: without it the saga left the trace and every command started a new one).
builder.AddObservability("OrderFulfillment.Orchestrator", o =>
{
    o.ConfigureOpenTelemetry = otel => otel.UseFunctionsWorkerDefaults();
    o.ConfigureTracing = tracing => tracing
        .AddSource("Microsoft.DurableTask*")
        .AddProcessor(new FunctionsPlumbingSpanFilter());
});

// One ServiceBusClient for sending, on the same connection string the Service Bus triggers use
// (the ServiceBusConnection setting; UseDevelopmentEmulator=true locally).
builder.Services.AddSingleton(sp => new ServiceBusClient(
    sp.GetRequiredService<IConfiguration>()[OrchestratorSettings.ServiceBusConnection]
    ?? throw new InvalidOperationException($"{OrchestratorSettings.ServiceBusConnection} is not configured.")));
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<ICommandSender, ServiceBusCommandSender>();

builder.Services.AddOptions<FulfillmentOptions>()
    .Bind(builder.Configuration.GetSection(FulfillmentOptions.SectionName))
    .Validate(o => o.StepTimeout > TimeSpan.Zero && o.CompensationTimeout > TimeSpan.Zero, "Fulfillment timeouts must be positive.")
    .Validate(o => o.HistoryRetention > TimeSpan.Zero, "Fulfillment:HistoryRetention must be positive.");
builder.Services.AddSingleton<FulfillmentStarter>();
builder.Services.AddSingleton<ReplyRelay>();

// The status activity's client: X-Internal-Api-Key (InternalAuth:ApiKey), the standard resilience
// pipeline from DownstreamHttp:Resilience and the 2 s connect timeout, as the workers have.
builder.Services.AddDownstreamApiClient<OrdersApiClient>(OrchestratorSettings.OrdersApiBaseUrlKey, builder.Configuration);

builder.Services.AddHealthChecks()
    .AddServiceBusQueueCheck(OrchestratorSettings.FulfillmentRepliesQueue, tags: ["ready"])
    .AddDownstreamApiCheck("orders-api", OrchestratorSettings.OrdersApiBaseUrlKey, ["ready"]);

builder.Build().Run();
