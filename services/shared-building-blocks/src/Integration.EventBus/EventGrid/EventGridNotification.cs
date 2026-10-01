using System.Text.Json;
using Integration.EventBus.Events;
using Integration.EventBus.Notifications;

namespace Integration.EventBus.EventGrid;

/// <summary>
/// One CloudEvent for the Event Grid namespace topic, minus what the publisher adds itself
/// (source, datacontenttype). <paramref name="EventId"/> becomes the CloudEvent id: it's the
/// integration event's own id, so subscribers can deduplicate redeliveries. <paramref name="DataJson"/>
/// is the already-serialized, data-minimized notification contract.
/// </summary>
public sealed record EventGridNotification(
    Guid EventId,
    string Type,
    string Subject,
    DateTimeOffset OccurredAtUtc,
    string DataJson);

public static class EventGridNotifications
{
    /// <summary>The wire format of every notification contract's data (camelCase JSON).
    /// Subscribers deserialize with the same options.</summary>
    public static JsonSerializerOptions SerializerOptions { get; } = JsonSerializerOptions.Web;

    /// <summary>
    /// Maps an integration event to the notification published for it on the Event Grid leg. Only
    /// the notification contract is serialized, never the integration event, so fields that exist
    /// for the Service Bus workers (the payment token, the shipping address) can't reach Event
    /// Grid by accident.
    /// </summary>
    public static EventGridNotification From(IIntegrationEvent @event) => @event switch
    {
        OrderPlaced orderPlaced => Create(
            orderPlaced,
            OrderPlacedNotificationV1.CloudEventType,
            orderPlaced.OrderId,
            OrderPlacedNotificationV1.From(orderPlaced)),
        OrderCancelled orderCancelled => Create(
            orderCancelled,
            OrderCancelledNotificationV1.CloudEventType,
            orderCancelled.OrderId,
            OrderCancelledNotificationV1.From(orderCancelled)),
        _ => throw new NotSupportedException(
            $"{@event.GetType().Name} has no Event Grid notification contract. Add one to Integration.EventBus.Notifications."),
    };

    private static EventGridNotification Create<TData>(IIntegrationEvent @event, string type, Guid orderId, TData data) =>
        new(@event.EventId, type, $"orders/{orderId}", @event.OccurredAtUtc, JsonSerializer.Serialize(data, SerializerOptions));
}
