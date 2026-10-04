namespace Shipping.Contracts;

/// <summary>
/// Result of POST /v1/shipments/by-order/{orderId}/cancel (Milestone 4b).
/// </summary>
/// <param name="Shipment">The cancelled shipment, or the tombstone recorded for an order that had
/// none.</param>
/// <param name="ShipmentExisted">True when a real shipment existed (so a carrier booking may
/// exist too and must be cancelled at the carrier); false for a tombstone.</param>
public record CancelShipmentResponse(ShipmentResponse Shipment, bool ShipmentExisted);
