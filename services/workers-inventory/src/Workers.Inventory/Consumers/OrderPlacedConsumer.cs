using System.Security.Cryptography;
using System.Text;
using Integration.EventBus.Commands;
using Integration.EventBus.Events;
using Inventory.Contracts;
using BuildingBlocks.Messaging.Workers;
using MassTransit;
using Workers.Inventory.Clients;

namespace Workers.Inventory.Consumers;

/// <summary>
/// The inventory step of the Milestone 3 chain: reserve stock for a newly placed order, record
/// the outcome on the order, and on success hand the order to the payment step with a
/// <see cref="ChargePayment"/> command on payment-queue.
/// <para>
/// TODO(Milestone 4): TEMPORARY STAND-IN. This consumer listens on order-placed-trigger only
/// because nothing orchestrates the chain yet. The Milestone 4 saga takes over that queue and
/// drives inventory as one of its steps; this consumer then moves to a command queue of its own
/// (or is replaced by the saga activity).
/// </para>
/// Every step is safe to repeat, because Service Bus is at-least-once: the reservation is
/// idempotent by OrderId, a same-status update is a no-op, and a 422 from the status update
/// means a later step already moved the order on, so the message is acknowledged without
/// re-sending anything. Sends go through the endpoint's in-memory outbox, so ChargePayment only
/// leaves if this method completes.
/// </summary>
public sealed class OrderPlacedConsumer(
    InventoryApiClient inventoryApi,
    OrdersApiClient ordersApi,
    ILogger<OrderPlacedConsumer> logger) : IConsumer<OrderPlaced>
{
    public async Task Consume(ConsumeContext<OrderPlaced> context)
    {
        var order = context.Message;
        var cancellationToken = context.CancellationToken;

        using var scope = logger.BeginScope(new Dictionary<string, object?>
        {
            ["OrderId"] = order.OrderId,
            ["CorrelationId"] = context.CorrelationId,
        });

        if (order.RequiresReview)
        {
            // Defense in depth: since Milestone 3b the router sends flagged orders nowhere, so
            // this should never happen.
            logger.LogWarning(
                WorkerLogEvents.OrderSkippedPendingReview,
                "Order {OrderId} requires review and must not start fulfillment; acknowledging without reserving stock.",
                order.OrderId);
            return;
        }

        if (string.IsNullOrEmpty(order.PaymentMethodToken)
            || string.IsNullOrEmpty(order.RecipientName)
            || string.IsNullOrEmpty(order.ShippingAddress))
        {
            // Only possible for an OrderPlaced produced before Milestone 3a added these fields.
            // Without them the order can never be charged or shipped, so fail it rather than
            // reserve stock it will never use.
            await UpdateStatusAsync(order.OrderId, OrdersApiClient.Failed, "Order is missing payment or shipping details.", cancellationToken);
            return;
        }

        var reservation = await inventoryApi.ReserveAsync(
            new ReserveStockRequest(
                order.OrderId,
                order.Items.Select(item => new ReservationLineRequest(item.ProductId, item.Quantity)).ToList()),
            cancellationToken);

        switch (reservation.Outcome)
        {
            case ReservationOutcome.Reserved:
                if (!await UpdateStatusAsync(order.OrderId, OrdersApiClient.InventoryReserved, reason: null, cancellationToken))
                {
                    return;
                }

                var paymentQueue = await context.GetSendEndpoint(new Uri($"queue:{ChargePayment.QueueName}"));
                await paymentQueue.Send(
                    new ChargePayment(
                        ChargePaymentCommandId(order.OrderId),
                        order.OrderId,
                        order.TotalAmount,
                        order.PaymentMethodToken,
                        order.RecipientName,
                        order.ShippingAddress),
                    send => send.CorrelationId = order.OrderId,
                    cancellationToken);

                logger.LogInformation(
                    "Reserved stock for order {OrderId} (reservation {ReservationId}); sent ChargePayment for {Amount} to {Queue}.",
                    order.OrderId,
                    reservation.ReservationId,
                    order.TotalAmount,
                    ChargePayment.QueueName);
                break;

            case ReservationOutcome.InsufficientStock:
                if (await UpdateStatusAsync(order.OrderId, OrdersApiClient.Failed, reservation.Message, cancellationToken))
                {
                    logger.LogWarning(
                        "Order {OrderId} failed: insufficient stock ({Reason}).",
                        order.OrderId,
                        reservation.Message);
                }

                break;

            default:
                throw new NonTransientDownstreamException(
                    $"Inventory.Api returned unexpected reservation outcome {reservation.Outcome} for a new reservation.");
        }
    }

    /// <summary>
    /// Returns false when the order has already moved past this step (422): logged at
    /// Information as "already done" and acknowledged -- not retried, nothing re-sent.
    /// </summary>
    private async Task<bool> UpdateStatusAsync(Guid orderId, string status, string? reason, CancellationToken cancellationToken)
    {
        var outcome = await ordersApi.UpdateStatusAsync(orderId, status, reason, cancellationToken);
        if (outcome == StatusUpdateOutcome.IllegalTransition)
        {
            logger.LogInformation(
                WorkerLogEvents.StepAlreadyDone,
                "Order {OrderId} has already moved past the inventory step (setting {Status} was an illegal transition); treating this delivery as already done.",
                orderId,
                status);
            return false;
        }

        return true;
    }

    /// <summary>
    /// Deterministic per order, so a redelivery that re-sends ChargePayment (the order is still
    /// InventoryReserved, so the status update is a same-status no-op) sends the same CommandId
    /// and the payment step can recognize the duplicate.
    /// </summary>
    public static Guid ChargePaymentCommandId(Guid orderId) =>
        new(MD5.HashData(Encoding.UTF8.GetBytes($"{nameof(ChargePayment)}:{orderId:N}")));
}
