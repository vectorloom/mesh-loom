namespace Integration.EventBus.Replies;

/// <summary>Answers <see cref="Commands.ArrangeShipment"/>: Shipping.Api holds the shipment and
/// the carrier booked it.</summary>
public sealed record ShipmentArranged(
    Guid OrderId,
    Guid CommandId,
    Guid ShipmentId,
    string TrackingNumber,
    DateOnly EstimatedDeliveryDate) : IFulfillmentReply;

/// <summary>Answers <see cref="Commands.ArrangeShipment"/>: the carrier rejected the booking, or
/// (reason <see cref="FulfillmentReplies.AlreadyCompensated"/>) the order was already
/// compensated.</summary>
public sealed record ShipmentFailed(Guid OrderId, Guid CommandId, string Reason) : IFulfillmentReply;

/// <summary>
/// Answers <see cref="Commands.CancelShipment"/> (Milestone 4b). Always a success:
/// <paramref name="ShipmentId"/> is null when the order had no shipment (a tombstone was recorded),
/// and <paramref name="CarrierCancelled"/> says whether a carrier booking was cancelled too.
/// </summary>
public sealed record ShipmentCancelled(Guid OrderId, Guid CommandId, Guid? ShipmentId, bool CarrierCancelled) : IFulfillmentReply;
