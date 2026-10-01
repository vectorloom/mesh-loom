using Integration.EventBus.Events;

namespace Integration.EventBus.Notifications;

/// <summary>The data of the "MeshLoom.Orders.OrderCancelled.v1" CloudEvent. Nothing raises
/// <see cref="OrderCancelled"/> yet; this exists so the Event Grid leg can carry it once
/// something does, under the same rules as <see cref="OrderPlacedNotificationV1"/>.</summary>
public sealed record OrderCancelledNotificationV1(Guid OrderId, string Reason, DateTimeOffset OccurredAtUtc)
{
    public const string CloudEventType = "MeshLoom.Orders.OrderCancelled.v1";

    public static OrderCancelledNotificationV1 From(OrderCancelled orderCancelled) =>
        new(orderCancelled.OrderId, orderCancelled.Reason, orderCancelled.OccurredAtUtc);
}
