using Integration.EventBus.Events;

namespace Integration.EventBus.Notifications;

/// <summary>
/// What the Event Grid fan-out (notifications, analytics) learns about a placed order: the data of
/// the "MeshLoom.Orders.OrderPlaced.v1" CloudEvent. Deliberately not <see cref="OrderPlaced"/>
/// itself. That record carries the payment-method token and the shipping address for the
/// Service Bus workers, and neither subscriber here needs them, so they never leave Orders.Api on
/// this leg (data minimization; docs/architecture.md section 2). Versioned by name and by
/// CloudEvent type: fields are only ever added (optional), a breaking change is a new V2 type
/// (docs/coding-standards.md, "Event schema versioning").
/// </summary>
/// <param name="ItemCount">Number of order lines, not units.</param>
/// <param name="RequiresReview">The fraud check held the order as PendingReview, so the
/// customer is told it's under review rather than that it's on its way.</param>
public sealed record OrderPlacedNotificationV1(
    Guid OrderId,
    string CustomerId,
    decimal TotalAmount,
    int ItemCount,
    bool RequiresReview,
    DateTimeOffset OccurredAtUtc)
{
    public const string CloudEventType = "MeshLoom.Orders.OrderPlaced.v1";

    public static OrderPlacedNotificationV1 From(OrderPlaced orderPlaced) =>
        new(
            orderPlaced.OrderId,
            orderPlaced.CustomerId,
            orderPlaced.TotalAmount,
            orderPlaced.Items.Count,
            orderPlaced.RequiresReview,
            orderPlaced.OccurredAtUtc);
}
