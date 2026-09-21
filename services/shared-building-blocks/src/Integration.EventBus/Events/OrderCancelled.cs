namespace Integration.EventBus.Events;

/// <summary>
/// Published when a placed order is cancelled. Not yet raised by any handler in this milestone
/// (Orders.Api only ever publishes OrderPlaced) — declared now so the shared contract exists
/// once a cancellation flow needs it, per the same reasoning as OrderPlaced.
/// </summary>
public sealed record OrderCancelled(
    Guid EventId,
    DateTimeOffset OccurredAtUtc,
    Guid OrderId,
    string Reason) : IIntegrationEvent;
