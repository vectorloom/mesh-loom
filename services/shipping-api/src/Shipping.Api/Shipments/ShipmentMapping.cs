using Shipping.Contracts;
using Shipping.Domain;

namespace Shipping.Api.Shipments;

public static class ShipmentMapping
{
    public static ShipmentResponse ToResponse(this Shipment shipment) => new(
        shipment.Id,
        shipment.OrderId,
        shipment.RecipientName,
        shipment.Address,
        shipment.Status.ToString(),
        shipment.CreatedAt,
        shipment.TrackingNumber,
        shipment.EstimatedDeliveryDate);
}
