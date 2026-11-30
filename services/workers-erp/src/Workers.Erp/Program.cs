using BuildingBlocks.Messaging;
using BuildingBlocks.Messaging.Workers;
using MassTransit;
using Microsoft.Extensions.Options;
using Workers.Erp;
using Workers.Erp.Consumers;

var builder = WebApplication.CreateBuilder(args);

// Serilog, the 30 s graceful shutdown and the Service Bus clients (shared worker host shape).
builder.AddWorkerHost("Workers.Erp");
builder.Services.AddErpWorker(builder.Configuration);

builder.Services.AddMassTransit(x =>
{
    x.AddConsumer<SubmitOrderToErpConsumer, SubmitOrderToErpConsumerDefinition>();

    x.UsingAzureServiceBus((context, cfg) =>
    {
        cfg.UseServiceBusEmulatorHost(context);
        // The saga sends SubmitOrderToErp here once an order is Completed (Milestone 7b).
        cfg.WorkerReceiveEndpoint<SubmitOrderToErpConsumer>(
            context,
            context.GetRequiredService<IOptions<WorkerOptions>>().Value.ErpQueue);
    });
});

builder.Services.AddHealthChecks()
    .AddServiceBusQueueCheck(builder.Configuration["Worker:ErpQueue"] ?? "erp-queue", tags: ["ready"])
    .AddDownstreamApiChecks(tags: ["ready"]);

var app = builder.Build();

// Health endpoints only: this host exists to run the consumer, not to serve an API.
app.MapWorkerHealthEndpoints();

app.Run();

public partial class Program;
