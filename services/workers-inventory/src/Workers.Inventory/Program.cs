using BuildingBlocks.Messaging;
using MassTransit;
using Microsoft.Extensions.Options;
using Serilog;
using Workers.Inventory;
using Workers.Inventory.Consumers;

var builder = WebApplication.CreateBuilder(args);

builder.Host.UseSerilog((context, services, configuration) => configuration
    .ReadFrom.Configuration(context.Configuration)
    .ReadFrom.Services(services)
    .Enrich.FromLogContext()
    .Enrich.WithProperty("Service", "Workers.Inventory")
    .WriteTo.Console()
    .WriteTo.Seq(context.Configuration["Seq:ServerUrl"] ?? "http://localhost:5341"));

// Graceful shutdown (docs/coding-standards.md): give an in-flight message up to 30s to finish.
// MassTransit stops the receive endpoint first; if a consumer still can't finish, its
// ConsumeContext.CancellationToken fires (every HTTP call receives it) and the message's lock
// is abandoned, so Service Bus redelivers it instead of it being lost.
builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromSeconds(30));

builder.Services.AddServiceBusClients();
builder.Services.AddInventoryWorker(builder.Configuration);

builder.Services.AddMassTransit(x =>
{
    x.AddConsumer<OrderPlacedConsumer, OrderPlacedConsumerDefinition>();

    x.UsingAzureServiceBus((context, cfg) =>
    {
        cfg.UseServiceBusEmulatorHost(context);

        var queue = context.GetRequiredService<IOptions<WorkerOptions>>().Value.OrderPlacedQueue;

        // TODO(Milestone 4): temporary stand-in. The saga takes over order-placed-trigger; this
        // explicit endpoint (and OrderPlacedConsumer's place on it) goes away then.
        cfg.ReceiveEndpoint(queue, e =>
        {
            // The queue is declared in Config.json; don't create topics/subscriptions for
            // OrderPlaced.
            e.ConfigureConsumeTopology = false;

            // Service Bus native dead-lettering instead of MassTransit's "_error"/"_skipped"
            // queues: a message that faults after the in-process retries is moved to this
            // queue's $DeadLetterQueue (see DeadLetterAlertFilter), and one redelivered past
            // MaxDeliveryCount (Config.json) is dead-lettered by Service Bus itself -- one place
            // to look, matching the runbook in docs/architecture.md.
            e.ConfigureDeadLetterQueueErrorTransport();
            e.ConfigureDeadLetterQueueDeadLetterTransport();

            e.ConfigureConsumer<OrderPlacedConsumer>(context);
        });
    });
});

builder.Services.AddHealthChecks()
    .AddServiceBusQueueCheck(builder.Configuration["Worker:OrderPlacedQueue"] ?? "order-placed-trigger", tags: ["ready"])
    .AddDownstreamApiChecks(tags: ["ready"]);

var app = builder.Build();

// Health endpoints only -- this host exists to run the consumer, not to serve an API.
app.MapHealthChecks("/health", new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions
{
    Predicate = _ => false,
});
app.MapHealthChecks("/health/ready", new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions
{
    Predicate = check => check.Tags.Contains("ready"),
});

app.Run();

public partial class Program;
