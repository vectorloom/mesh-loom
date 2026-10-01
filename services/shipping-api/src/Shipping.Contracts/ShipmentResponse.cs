namespace Shipping.Contracts;

/// <param name="TrackingNumber">Added in Milestone 3d (additive): the carrier's tracking number,
/// null until the shipping worker has booked the carrier.</param>
/// <param name="EstimatedDeliveryDate">Added in Milestone 3d, recorded with the tracking number.</param>
public record ShipmentResponse(
    Guid Id,
    Guid OrderId,
    string RecipientName,
    string Address,
    string Status,
    DateTimeOffset CreatedAt,
    string? TrackingNumber = null,
    DateOnly? EstimatedDeliveryDate = null);
