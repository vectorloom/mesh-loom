using System.Text.Json;
using Integration.EventBus.EventGrid;
using Integration.EventBus.Events;

namespace Orders.Infrastructure.Outbox;

/// <summary>
/// Only for EventGridOutboxMessages rows written before Milestone 3e, which stored the CLR event
/// name ("OrderPlaced") and the full integration event, payment token and address included. A row
/// still undispatched when Orders.Api is upgraded is re-mapped here to its data-minimized
/// notification, so it is published exactly like a new row and never in its old shape. New rows
/// already hold the notification (EventGridOutboxDbWriter).
/// </summary>
public static class EventGridEventTypeRegistry
{
    private static readonly IReadOnlyDictionary<string, Type> TypesByName = new Dictionary<string, Type>
    {
        [nameof(OrderPlaced)] = typeof(OrderPlaced),
        [nameof(OrderCancelled)] = typeof(OrderCancelled),
    };

    public static EventGridNotification FromLegacyRow(EventGridOutboxMessage message)
    {
        if (!TypesByName.TryGetValue(message.EventType, out var type))
        {
            throw new NotSupportedException($"Unknown pre-Milestone 3e Event Grid outbox event type '{message.EventType}'.");
        }

        // Pre-3e rows were written with JsonSerializer's defaults (PascalCase).
        var @event = (Integration.EventBus.IIntegrationEvent?)JsonSerializer.Deserialize(message.PayloadJson, type)
            ?? throw new InvalidOperationException($"Could not deserialize Event Grid outbox message {message.EventId} as {message.EventType}.");
        return EventGridNotifications.From(@event);
    }
}
