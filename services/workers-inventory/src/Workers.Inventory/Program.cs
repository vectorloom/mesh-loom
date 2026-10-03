using BuildingBlocks.Messaging;
using BuildingBlocks.Messaging.Workers;
using MassTransit;
using Microsoft.Extensions.Options;
using Workers.Inventory;
using Workers.Inventory.Consumers;

var builder = WebApplication.CreateBuilder(args);

// Serilog, the 30 s graceful shutdown and the Service Bus clients (shared worker host shape).
builder.AddWorkerHost("Workers.Inventory");
builder.Services.AddInventoryWorker(builder.Configuration);

builder.Services.AddMassTransit(x =>
{
    x.AddConsumer<ReserveInventoryConsumer, ReserveInventoryConsumerDefinition>();
    x.AddConsumer<ReleaseInventoryConsumer, ReleaseInventoryConsumerDefinition>();

    x.UsingAzureServiceBus((context, cfg) =>
    {
        cfg.UseServiceBusEmulatorHost(context);

        // The saga sends both commands to inventory-queue (Milestone 4).
        cfg.WorkerReceiveEndpoint<ReserveInventoryConsumer, ReleaseInventoryConsumer>(
            context,
            context.GetRequiredService<IOptions<WorkerOptions>>().Value.InventoryQueue);
    });
});

builder.Services.AddHealthChecks()
    .AddServiceBusQueueCheck(builder.Configuration["Worker:InventoryQueue"] ?? "inventory-queue", tags: ["ready"])
    .AddDownstreamApiChecks(tags: ["ready"]);

var app = builder.Build();

// Health endpoints only: this host exists to run the consumers, not to serve an API.
app.MapWorkerHealthEndpoints();

app.Run();

public partial class Program;
