using Azure.Messaging.ServiceBus;
using Azure.Monitor.OpenTelemetry.Exporter;
using BuildingBlocks.Messaging;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Builder;
using Microsoft.Azure.Functions.Worker.OpenTelemetry;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OpenTelemetry;
using OrderFulfillment.Orchestrator;
using OrderFulfillment.Orchestrator.Messaging;
using Serilog;

var builder = FunctionsApplication.CreateBuilder(args);

builder.ConfigureFunctionsWebApplication();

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

builder.Services.AddHealthChecks()
    .AddServiceBusQueueCheck(OrchestratorSettings.FulfillmentRepliesQueue, tags: ["ready"]);

if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("APPLICATIONINSIGHTS_CONNECTION_STRING")))
{
    builder.Services.AddOpenTelemetry()
        .UseFunctionsWorkerDefaults()
        .UseAzureMonitorExporter();
}

builder.Build().Run();
