namespace Integration.EventBus.Replies;

/// <summary>Answers <see cref="Commands.ArrangeShipment"/>: Shipping.Api holds the shipment and
/// the carrier booked it.</summary>
public sealed record ShipmentArranged(
    Guid OrderId,
    Guid CommandId,
    Guid ShipmentId,
    string TrackingNumber,
    DateOnly EstimatedDeliveryDate) : IFulfillmentReply;

/// <summary>Answers <see cref="Commands.ArrangeShipment"/>: the carrier rejected the booking.</summary>
public sealed record ShipmentFailed(Guid OrderId, Guid CommandId, string Reason) : IFulfillmentReply;
