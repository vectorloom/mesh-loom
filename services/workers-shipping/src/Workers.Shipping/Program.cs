using BuildingBlocks.Messaging;
using BuildingBlocks.Messaging.Workers;
using MassTransit;
using Microsoft.Extensions.Options;
using Workers.Shipping;
using Workers.Shipping.Consumers;

var builder = WebApplication.CreateBuilder(args);

// Serilog, the 30 s graceful shutdown and the Service Bus clients (shared worker host shape).
builder.AddWorkerHost("Workers.Shipping");
builder.Services.AddShippingWorker(builder.Configuration);

builder.Services.AddMassTransit(x =>
{
    x.AddConsumer<ArrangeShipmentConsumer, ArrangeShipmentConsumerDefinition>();
    x.AddConsumer<CancelShipmentConsumer, CancelShipmentConsumerDefinition>();

    x.UsingAzureServiceBus((context, cfg) =>
    {
        cfg.UseServiceBusEmulatorHost(context);
        // The saga sends both commands to shipping-queue (CancelShipment since Milestone 4b).
        cfg.WorkerReceiveEndpoint<ArrangeShipmentConsumer, CancelShipmentConsumer>(
            context,
            context.GetRequiredService<IOptions<WorkerOptions>>().Value.ShippingQueue);
    });
});

builder.Services.AddHealthChecks()
    .AddServiceBusQueueCheck(builder.Configuration["Worker:ShippingQueue"] ?? "shipping-queue", tags: ["ready"])
    .AddDownstreamApiChecks(tags: ["ready"]);

var app = builder.Build();

// Health endpoints only: this host exists to run the consumer, not to serve an API.
app.MapWorkerHealthEndpoints();

app.Run();

public partial class Program;
