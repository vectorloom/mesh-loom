using Azure.Messaging.ServiceBus;
using Azure.Monitor.OpenTelemetry.Exporter;
using BuildingBlocks.Messaging;
using BuildingBlocks.Messaging.Workers;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Builder;
using Microsoft.Azure.Functions.Worker.OpenTelemetry;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OpenTelemetry;
using OrderFulfillment.Orchestrator;
using OrderFulfillment.Orchestrator.Clients;
using OrderFulfillment.Orchestrator.Messaging;
using OrderFulfillment.Orchestrator.Saga;
using Serilog;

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

// Serilog to console and Seq, tagged like the other services, so a saga's log lines sit next to
// the workers' in Seq under the same OrderId.
builder.Services.AddSerilog((services, configuration) => configuration
    .ReadFrom.Configuration(builder.Configuration)
    .Enrich.FromLogContext()
    .Enrich.WithProperty("Service", "OrderFulfillment.Orchestrator")
    .WriteTo.Console()
    .WriteTo.Seq(builder.Configuration["Seq:ServerUrl"] ?? "http://localhost:5341"));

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

if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("APPLICATIONINSIGHTS_CONNECTION_STRING")))
{
    builder.Services.AddOpenTelemetry()
        .UseFunctionsWorkerDefaults()
        .UseAzureMonitorExporter();
}

builder.Build().Run();
