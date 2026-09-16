namespace FakeShippingCarrier.Contracts;

public record CreateCarrierShipmentRequest(Guid ShipmentId, string RecipientName, string Address);
