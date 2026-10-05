using BuildingBlocks.Messaging.Workers;
using Workers.Notification;
using Workers.Notification.EventGrid;

var builder = WebApplication.CreateBuilder(args);

// Serilog and the 30 s graceful shutdown (the shared worker host shape, without Service Bus:
// this worker pulls from the Event Grid namespace topic instead).
builder.AddWorkerHostCore("Workers.Notification");
builder.Services.AddNotificationWorker(builder.Configuration);

builder.Services.AddHealthChecks()
    .AddCheck<UnknownLockTokenAcknowledgeHealthCheck>(UnknownLockTokenAcknowledgeHealthCheck.Name, tags: ["ready"]);

var app = builder.Build();

// Health endpoints only: this host exists to run the pull loop, not to serve an API.
app.MapWorkerHealthEndpoints();

app.Run();

public partial class Program;
