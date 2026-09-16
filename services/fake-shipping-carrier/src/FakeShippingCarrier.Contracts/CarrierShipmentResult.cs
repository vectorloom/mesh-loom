namespace FakeShippingCarrier.Contracts;

public record CarrierShipmentResult(
    Guid CarrierShipmentId,
    Guid ShipmentId,
    string TrackingNumber,
    DateOnly EstimatedDeliveryDate);
