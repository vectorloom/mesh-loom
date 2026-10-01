namespace Shipping.Contracts;

/// <summary>
/// Body of PUT /v1/shipments/{id}/carrier-details, called by the shipping worker once the carrier
/// has booked the shipment. Idempotent: the same details again change nothing.
/// </summary>
public record RecordCarrierDetailsRequest(string TrackingNumber, DateOnly EstimatedDeliveryDate);
