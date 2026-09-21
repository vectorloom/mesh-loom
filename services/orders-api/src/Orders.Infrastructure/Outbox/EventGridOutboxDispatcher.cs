using System.Text.Json;
using Azure.Messaging;
using Azure.Messaging.EventGrid;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Orders.Infrastructure.Outbox;

/// <summary>
/// Polls EventGridOutboxMessages for undispatched rows and delivers them via
/// EventGridPublisherClient, marking each dispatched on success. This is the only place in
/// Orders.Api that actually calls Event Grid over the network -- EventGridIntegrationEventBus
/// (Integration.EventBus) only ever writes the outbox row (see docs/coding-standards.md,
/// "Transactional outbox, not a bare dual write"). A row left undispatched after a failed send
/// is picked up again on the next poll cycle, so a transient emulator/network failure is a
/// retry, not a lost event; DbContext is resolved per cycle via IServiceScopeFactory since this
/// BackgroundService is a singleton and DbContext is scoped. Respects the host's shutdown
/// CancellationToken (docs/coding-standards.md, "Graceful shutdown") -- an in-flight poll cycle
/// finishes, no new delay is started once cancellation is requested.
/// </summary>
public class EventGridOutboxDispatcher(
    IServiceScopeFactory scopeFactory,
    EventGridPublisherClient publisherClient,
    ILogger<EventGridOutboxDispatcher> logger) : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await DispatchPendingAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Event Grid outbox dispatch cycle failed; will retry next poll.");
            }

            try
            {
                await Task.Delay(PollInterval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                // Host is shutting down -- exit the loop instead of starting another cycle.
            }
        }
    }

    private async Task DispatchPendingAsync(CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OrdersDbContext>();

        var pending = await db.EventGridOutboxMessages
            .Where(m => m.DispatchedAtUtc == null)
            .OrderBy(m => m.OccurredAtUtc)
            .Take(20)
            .ToListAsync(cancellationToken);

        if (pending.Count == 0)
        {
            return;
        }

        foreach (var message in pending)
        {
            var eventType = EventGridEventTypeRegistry.Resolve(message.EventType);
            var data = JsonSerializer.Deserialize(message.PayloadJson, eventType)
                ?? throw new InvalidOperationException(
                    $"Could not deserialize Event Grid outbox message {message.EventId} as {message.EventType}.");

            var cloudEvent = new CloudEvent("mesh-loom/orders-api", message.EventType, data)
            {
                Id = message.EventId.ToString(),
                Time = message.OccurredAtUtc,
            };

            try
            {
                await publisherClient.SendEventAsync(cloudEvent, cancellationToken);
                message.DispatchedAtUtc = DateTimeOffset.UtcNow;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Failed to dispatch Event Grid outbox message {EventId}; will retry.", message.EventId);
                // DispatchedAtUtc stays null -- the next poll cycle retries this row.
            }
        }

        await db.SaveChangesAsync(cancellationToken);
    }
}
