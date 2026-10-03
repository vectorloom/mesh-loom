using BuildingBlocks.Messaging;
using BuildingBlocks.Messaging.Workers;
using MassTransit;
using Microsoft.Extensions.Options;
using Workers.Payment;
using Workers.Payment.Consumers;

var builder = WebApplication.CreateBuilder(args);

// Serilog, the 30 s graceful shutdown and the Service Bus clients (shared worker host shape).
builder.AddWorkerHost("Workers.Payment");
builder.Services.AddPaymentWorker(builder.Configuration);

builder.Services.AddMassTransit(x =>
{
    x.AddConsumer<ChargePaymentConsumer, ChargePaymentConsumerDefinition>();
    x.AddConsumer<RefundPaymentConsumer, RefundPaymentConsumerDefinition>();

    x.UsingAzureServiceBus((context, cfg) =>
    {
        cfg.UseServiceBusEmulatorHost(context);
        // The saga sends both commands to payment-queue (Milestone 4).
        cfg.WorkerReceiveEndpoint<ChargePaymentConsumer, RefundPaymentConsumer>(
            context,
            context.GetRequiredService<IOptions<WorkerOptions>>().Value.PaymentQueue);
    });
});

builder.Services.AddHealthChecks()
    .AddServiceBusQueueCheck(builder.Configuration["Worker:PaymentQueue"] ?? "payment-queue", tags: ["ready"])
    .AddDownstreamApiChecks(tags: ["ready"]);

var app = builder.Build();

// Health endpoints only: this host exists to run the consumers, not to serve an API.
app.MapWorkerHealthEndpoints();

app.Run();

public partial class Program;
