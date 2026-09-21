namespace Integration.EventBus.Events;

/// <summary>
/// Published once an order is durably persisted as Pending. Two independent legs subscribe to
/// this: Service Bus (the saga's start signal plus the payment/inventory/shipping command
/// queues) and Event Grid (notifications/analytics fan-out) — see docs/architecture.md section 2.
/// Per docs/coding-standards.md ("Event schema versioning"), only add new optional fields here;
/// a breaking change ships as OrderPlacedV2 instead of mutating this record in place.
/// </summary>
public sealed record OrderPlaced(
    Guid EventId,
    DateTimeOffset OccurredAtUtc,
    Guid OrderId,
    string CustomerId,
    decimal TotalAmount,
    IReadOnlyList<OrderPlacedLineItem> Items) : IIntegrationEvent;

public sealed record OrderPlacedLineItem(Guid ProductId, int Quantity, decimal UnitPrice);
