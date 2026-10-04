namespace FakeShippingCarrier.Contracts;

/// <param name="Status">Added in Milestone 4b (additive): Booked, or Cancelled once the saga's
/// compensation cancelled the booking. A cancellation for a shipment the carrier never booked is
/// recorded as a Cancelled tombstone (empty tracking number), and a later booking for that shipment
/// returns it instead of booking.</param>
public record CarrierShipmentResult(
    Guid CarrierShipmentId,
    Guid ShipmentId,
    string TrackingNumber,
    DateOnly EstimatedDeliveryDate,
    CarrierShipmentStatus Status = CarrierShipmentStatus.Booked);

public enum CarrierShipmentStatus
{
    Booked,
    Cancelled,
}
