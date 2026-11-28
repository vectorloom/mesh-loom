namespace FakeShippingCarrier.Contracts;

/// <param name="OrderReference">Milestone 6, optional (additive): the shipper's own reference for
/// the booking, as real carrier APIs accept one. Workers.Shipping sends the OrderId, so the
/// carrier's log lines can be found by it.</param>
public record CreateCarrierShipmentRequest(Guid ShipmentId, string RecipientName, string Address, string? OrderReference = null);
