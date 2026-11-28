using FakeShippingCarrier.Contracts;
using Integration.EventBus.Commands;
using Integration.EventBus.Replies;
using MassTransit;
using Shipping.Contracts;
using Workers.Shipping.Clients;

namespace Workers.Shipping.Consumers;

/// <summary>
/// The saga's shipping step (Milestone 4): create the shipment in Shipping.Api, book it with the
/// carrier, record the carrier's tracking number on the shipment, and answer
/// <see cref="ShipmentArranged"/> on fulfillment-replies. A pure task executor: it no longer marks
/// the order Shipped (the saga owns the order's status).
/// <para>
/// A carrier rejection (422) is a business outcome, so it is a <see cref="ShipmentFailed"/>
/// reply, not an exception; only technical failures go through the retries, delayed redelivery
/// and the dead-letter queue. The shipment record stays in Shipping.Api without carrier details.
/// </para>
/// <para>
/// Every step is safe to repeat, because Service Bus is at-least-once. The shipment is
/// idempotent by OrderId. The carrier booking's Idempotency-Key is the ShipmentId that
/// Shipping.Api returned (stable across redeliveries, unlike anything generated here), so a
/// redelivery reuses the same carrier shipment, and a shipment that already has its tracking
/// number isn't booked again. Recording the same carrier details is a no-op. The reply goes
/// through the endpoint's in-memory outbox, so it only leaves if this method completes.
/// </para>
/// </summary>
public sealed class ArrangeShipmentConsumer(
    ShippingApiClient shippingApi,
    ShippingCarrierClient carrier,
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

        if (shipment.Status == CancelledStatus)
        {
            // The saga already compensated this order: Shipping.Api returned the cancellation (or
            // its tombstone) instead of creating a shipment (Milestone 4b).
            await ReplyAlreadyCompensatedAsync(context, $"shipment {shipment.Id} is cancelled");
            return;
        }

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
            var outcome = await carrier.CreateShipmentAsync(
                new CreateCarrierShipmentRequest(shipment.Id, command.RecipientName, command.ShippingAddress, OrderReference: command.OrderId.ToString()),
                idempotencyKey: shipment.Id.ToString(),
                cancellationToken);

            if (outcome.Booking is { Status: CarrierShipmentStatus.Cancelled })
            {
                // Cancelled at the carrier (or tombstoned there) by the saga's compensation while
                // this delivery was in flight: don't record it as booked.
                await ReplyAlreadyCompensatedAsync(context, $"the carrier booking for shipment {shipment.Id} is cancelled");
                return;
            }

            if (outcome.Booking is not { } booking)
            {
                await context.SendFulfillmentReply(new ShipmentFailed(command.OrderId, command.CommandId, outcome.RejectionReason!));
                logger.LogWarning(
                    "The carrier rejected shipment {ShipmentId} for order {OrderId} ({Reason}); replied ShipmentFailed.",
                    shipment.Id,
                    command.OrderId,
                    outcome.RejectionReason);
                return;
            }

            trackingNumber = booking.TrackingNumber;
            estimatedDeliveryDate = booking.EstimatedDeliveryDate;
            await shippingApi.RecordCarrierDetailsAsync(
                shipment.Id,
                new RecordCarrierDetailsRequest(trackingNumber, estimatedDeliveryDate),
                cancellationToken);
        }

        await context.SendFulfillmentReply(new ShipmentArranged(
            command.OrderId,
            command.CommandId,
            shipment.Id,
            trackingNumber,
            estimatedDeliveryDate));

        logger.LogInformation(
            "Arranged shipment {ShipmentId} for order {OrderId}: tracking number {TrackingNumber}, estimated delivery {EstimatedDeliveryDate}; replied ShipmentArranged.",
            shipment.Id,
            command.OrderId,
            trackingNumber,
            estimatedDeliveryDate);
    }

    /// <summary>ShipmentResponse.Status of a shipment the saga's compensation cancelled.</summary>
    public const string CancelledStatus = "Cancelled";

    private async Task ReplyAlreadyCompensatedAsync(ConsumeContext<ArrangeShipment> context, string detail)
    {
        var command = context.Message;
        await context.SendFulfillmentReply(new ShipmentFailed(command.OrderId, command.CommandId, FulfillmentReplies.AlreadyCompensated));
        logger.LogWarning(
            "ArrangeShipment for order {OrderId} refused: the order was already compensated ({Detail}); replied ShipmentFailed ({Reason}).",
            command.OrderId,
            detail,
            FulfillmentReplies.AlreadyCompensated);
    }
}
