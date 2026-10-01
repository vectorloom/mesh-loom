using BuildingBlocks.Messaging.Workers;
using FakeShippingCarrier.Contracts;
using Integration.EventBus.Commands;
using MassTransit;
using Shipping.Contracts;
using Workers.Shipping.Clients;

namespace Workers.Shipping.Consumers;

/// <summary>
/// The shipping step of the Milestone 3 chain: create the shipment in Shipping.Api, book it with
/// the carrier, record the carrier's tracking number on the shipment, and mark the order
/// Shipped.
/// <para>
/// Every step is safe to repeat, because Service Bus is at-least-once. The shipment is
/// idempotent by OrderId. The carrier booking's Idempotency-Key is the ShipmentId that
/// Shipping.Api returned (stable across redeliveries, unlike anything generated here), so a
/// redelivery reuses the same carrier shipment. Recording the same carrier details is a no-op,
/// as is a same-status update. A 422 from the status update means the order already moved on,
/// so the message is acknowledged.
/// </para>
/// This worker sends nothing, so there's no outbox concern of its own.
/// </summary>
public sealed class ArrangeShipmentConsumer(
    ShippingApiClient shippingApi,
    ShippingCarrierClient carrier,
    OrdersApiClient ordersApi,
    ILogger<ArrangeShipmentConsumer> logger) : IConsumer<ArrangeShipment>
{
    public async Task Consume(ConsumeContext<ArrangeShipment> context)
    {
        var command = context.Message;
        var cancellationToken = context.CancellationToken;

        using var scope = logger.BeginScope(new Dictionary<string, object?>
        {
            ["OrderId"] = command.OrderId,
            ["CorrelationId"] = context.CorrelationId,
        });

        var shipment = await shippingApi.CreateShipmentAsync(
            new CreateShipmentRequest(command.OrderId, command.RecipientName, command.ShippingAddress),
            cancellationToken);

        string trackingNumber;
        DateOnly estimatedDeliveryDate;
        if (shipment is { TrackingNumber: { } recordedTracking, EstimatedDeliveryDate: { } recordedEta })
        {
            // A redelivery after the carrier details were already recorded: don't book again.
            trackingNumber = recordedTracking;
            estimatedDeliveryDate = recordedEta;
        }
        else
        {
            var booking = await carrier.CreateShipmentAsync(
                new CreateCarrierShipmentRequest(shipment.Id, command.RecipientName, command.ShippingAddress),
                idempotencyKey: shipment.Id.ToString(),
                cancellationToken);

            trackingNumber = booking.TrackingNumber;
            estimatedDeliveryDate = booking.EstimatedDeliveryDate;
            await shippingApi.RecordCarrierDetailsAsync(
                shipment.Id,
                new RecordCarrierDetailsRequest(trackingNumber, estimatedDeliveryDate),
                cancellationToken);
        }

        // Stop at Shipped. Completed is the Milestone 4 saga's final step, once it orchestrates
        // the whole chain; nothing in Milestone 3 moves an order past Shipped.
        var outcome = await ordersApi.UpdateStatusAsync(command.OrderId, OrdersApiClient.Shipped, reason: null, cancellationToken);
        if (outcome == StatusUpdateOutcome.IllegalTransition)
        {
            logger.LogInformation(
                MessagingLogEvents.StepAlreadyDone,
                "Order {OrderId} has already moved past the shipping step (setting {Status} was an illegal transition); treating this delivery as already done.",
                command.OrderId,
                OrdersApiClient.Shipped);
            return;
        }

        logger.LogInformation(
            "Shipped order {OrderId}: shipment {ShipmentId}, tracking number {TrackingNumber}, estimated delivery {EstimatedDeliveryDate}.",
            command.OrderId,
            shipment.Id,
            trackingNumber,
            estimatedDeliveryDate);
    }
}
