using Integration.EventBus.Commands;
using Integration.EventBus.Replies;
using MassTransit;
using Workers.Shipping.Clients;

namespace Workers.Shipping.Consumers;

/// <summary>
/// The saga's shipping compensation (Milestone 4b): cancel the order's shipment and answer
/// <see cref="ShipmentCancelled"/> on fulfillment-replies.
/// <para>
/// Keyed by OrderId: POST /v1/shipments/by-order/{orderId}/cancel marks an existing shipment
/// Cancelled, or records a Cancelled tombstone when the order has none, so an ArrangeShipment that
/// arrives later (stuck, redelivered or resubmitted from the DLQ) gets the tombstone back instead
/// of shipping a compensated order. When a real shipment existed, its carrier booking is cancelled
/// too (idempotent at the carrier, and a tombstone there if it was never booked, which also stops
/// a booking still in flight). Safe to repeat.
/// </para>
/// </summary>
public sealed class CancelShipmentConsumer(
    ShippingApiClient shippingApi,
    ShippingCarrierClient carrier,
    ILogger<CancelShipmentConsumer> logger) : IConsumer<CancelShipment>
{
    public async Task Consume(ConsumeContext<CancelShipment> context)
    {
        var command = context.Message;
        var cancellationToken = context.CancellationToken;

        using var scope = logger.BeginScope(new Dictionary<string, object?>
        {
            ["OrderId"] = command.OrderId,
            ["CorrelationId"] = context.CorrelationId,
        });

        var cancellation = await shippingApi.CancelByOrderAsync(command.OrderId, cancellationToken);
        if (!cancellation.ShipmentExisted)
        {
            await context.SendFulfillmentReply(new ShipmentCancelled(command.OrderId, command.CommandId, ShipmentId: null, CarrierCancelled: false));
            logger.LogInformation(
                "Order {OrderId} had no shipment; recorded a cancellation tombstone. Replied ShipmentCancelled.",
                command.OrderId);
            return;
        }

        var booking = await carrier.CancelAsync(cancellation.Shipment.Id, cancellationToken);
        await context.SendFulfillmentReply(new ShipmentCancelled(command.OrderId, command.CommandId, cancellation.Shipment.Id, CarrierCancelled: true));
        logger.LogInformation(
            "Cancelled shipment {ShipmentId} for order {OrderId} and its carrier booking {CarrierShipmentId} (tracking {TrackingNumber}); replied ShipmentCancelled.",
            cancellation.Shipment.Id,
            command.OrderId,
            booking.CarrierShipmentId,
            booking.TrackingNumber);
    }
}
