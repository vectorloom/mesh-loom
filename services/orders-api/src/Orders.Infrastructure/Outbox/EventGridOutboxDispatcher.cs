using System.Diagnostics;
using Azure.Messaging;
using Azure.Messaging.EventGrid.Namespaces;
using Integration.EventBus.EventGrid;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Orders.Infrastructure.Outbox;

/// <summary>
/// Polls EventGridOutboxMessages for undispatched rows and publishes each as a CloudEvent to the
/// Event Grid namespace topic (EventGrid:TopicName) via EventGridSenderClient, marking it
/// dispatched on success. This is the only place in Orders.Api that actually calls Event Grid over
/// the network -- EventGridIntegrationEventBus (Integration.EventBus) only ever writes the outbox
/// row (see docs/coding-standards.md, "Transactional outbox, not a bare dual write"). A row left
/// undispatched after a failed send is picked up again on the next poll cycle, so a transient
/// emulator/network failure is a retry, not a lost event; DbContext is resolved per cycle via
/// IServiceScopeFactory since this BackgroundService is a singleton and DbContext is scoped.
/// Respects the host's shutdown CancellationToken (docs/coding-standards.md, "Graceful
/// shutdown") -- an in-flight poll cycle finishes, no new delay is started once cancellation is
/// requested.
/// </summary>
public class EventGridOutboxDispatcher(
    IServiceScopeFactory scopeFactory,
    EventGridSenderClient senderClient,
    IConfiguration configuration,
    ILogger<EventGridOutboxDispatcher> logger) : BackgroundService
{
    /// <summary>The CloudEvent source of everything Orders.Api publishes.</summary>
    public const string Source = "/services/orders-api";

    /// <summary>The CloudEvents distributed-tracing extension attribute (W3C traceparent).</summary>
    public const string TraceParentAttribute = "traceparent";

    /// <summary>Milestone 6: the publish spans. Every host listens to "MeshLoom.*".</summary>
    public static readonly ActivitySource ActivitySource = new("MeshLoom.Orders.EventGrid");

    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);

    /// <summary>
    /// The CloudEvent for an outbox row: id = the integration event's EventId (stable across
    /// re-sends, so subscribers can deduplicate), the versioned type and "orders/{OrderId}" subject
    /// from the notification, and its JSON data as application/json. With
    /// <paramref name="traceParent"/>, the "traceparent" extension (Milestone 6) carries the trace
    /// context to subscribers: trace context only, the data stays the minimized notification.
    /// </summary>
    public static CloudEvent ToCloudEvent(EventGridNotification notification, string? traceParent = null)
    {
        var cloudEvent = new CloudEvent(Source, notification.Type, BinaryData.FromString(notification.DataJson), "application/json", CloudEventDataFormat.Json)
        {
            Id = notification.EventId.ToString(),
            Subject = notification.Subject,
            Time = notification.OccurredAtUtc,
        };

        if (traceParent is not null)
        {
            cloudEvent.ExtensionAttributes[TraceParentAttribute] = traceParent;
        }

        return cloudEvent;
    }

    /// <summary>
    /// The publish span for one outbox row: a producer span whose parent is the trace context the
    /// row captured when the order was written, so the publish is part of the order's trace even
    /// though it happens later, on a background loop. A row without one (or with an unreadable
    /// one) gets a trace of its own; nothing fails.
    /// </summary>
    public static Activity? StartPublishActivity(EventGridOutboxMessage message, string topic)
    {
        var parent = ActivityContext.TryParse(message.TraceParent, null, isRemote: true, out var context) ? context : default;
        var activity = ActivitySource.StartActivity($"{topic} publish", ActivityKind.Producer, parent);
        if (activity is not null)
        {
            activity.SetTag("messaging.system", "eventgrid");
            activity.SetTag("messaging.operation.type", "send");
            activity.SetTag("messaging.destination.name", topic);
            activity.SetTag("messaging.message.id", message.EventId.ToString());
            activity.SetTag("cloudevents.event_type", message.EventType);
            if (message.Subject is { } subject && subject.StartsWith("orders/", StringComparison.Ordinal))
            {
                activity.SetTag("order.id", subject["orders/".Length..]);
            }
        }

        return activity;
    }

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
            // Rows written before Milestone 3e (no Subject) hold the full integration event and are
            // re-mapped to the minimized notification first.
            var notification = message.Subject is null
                ? EventGridEventTypeRegistry.FromLegacyRow(message)
                : new EventGridNotification(message.EventId, message.EventType, message.Subject, message.OccurredAtUtc, message.PayloadJson);

            using var publish = StartPublishActivity(message, configuration["EventGrid:TopicName"] ?? "eventgrid");
            try
            {
                // The publish span's own id, so a subscriber's span is its child; without a
                // listener there is no span, and the row's captured context is passed on as is.
                var traceParent = publish is { IdFormat: ActivityIdFormat.W3C } ? publish.Id : message.TraceParent;
                await senderClient.SendAsync(ToCloudEvent(notification, traceParent), cancellationToken);
                message.DispatchedAtUtc = DateTimeOffset.UtcNow;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                publish?.SetStatus(ActivityStatusCode.Error, ex.GetType().Name);
                logger.LogWarning(ex, "Failed to dispatch Event Grid outbox message {EventId}; will retry.", message.EventId);
                // DispatchedAtUtc stays null -- the next poll cycle retries this row.
            }
        }

        await db.SaveChangesAsync(cancellationToken);
    }
}
