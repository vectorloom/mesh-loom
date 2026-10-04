namespace Integration.EventBus.Commands;

/// <summary>
/// Compensation (Milestone 4b): cancel whatever shipment exists for an order, at Shipping.Api and,
/// if it was booked, at the carrier. Keyed by OrderId alone; an order with no shipment gets a
/// cancellation tombstone, so a stale ArrangeShipment arriving later can't ship it. Sent by the
/// saga to "shipping-queue" after a shipping failure or timeout; the worker answers with
/// <see cref="Replies.ShipmentCancelled"/>.
/// </summary>
public sealed record CancelShipment(Guid CommandId, Guid OrderId) : IIntegrationCommand
{
    public const string QueueName = ArrangeShipment.QueueName;
}
