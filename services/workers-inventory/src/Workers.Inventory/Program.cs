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
    x.AddConsumer<OrderPlacedConsumer, OrderPlacedConsumerDefinition>();

    x.UsingAzureServiceBus((context, cfg) =>
    {
        cfg.UseServiceBusEmulatorHost(context);

        // TODO(Milestone 4): temporary stand-in. The saga takes over order-placed-trigger; this
        // explicit endpoint (and OrderPlacedConsumer's place on it) goes away then.
        cfg.WorkerReceiveEndpoint<OrderPlacedConsumer>(
            context,
            context.GetRequiredService<IOptions<WorkerOptions>>().Value.OrderPlacedQueue);
    });
});

builder.Services.AddHealthChecks()
    .AddServiceBusQueueCheck(builder.Configuration["Worker:OrderPlacedQueue"] ?? "order-placed-trigger", tags: ["ready"])
    .AddDownstreamApiChecks(tags: ["ready"]);

var app = builder.Build();

// Health endpoints only: this host exists to run the consumer, not to serve an API.
app.MapWorkerHealthEndpoints();

app.Run();

public partial class Program;
