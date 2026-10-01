using System.Security.Cryptography;
using System.Text;
using BuildingBlocks.Messaging.Workers;
using FakePaymentGateway.Contracts;
using Integration.EventBus.Commands;
using Integration.EventBus.Events;
using MassTransit;
using Workers.Payment.Clients;

namespace Workers.Payment.Consumers;

/// <summary>
/// The payment step of the Milestone 3 chain: charge the order through the payment gateway,
/// record the outcome on the order, and on approval hand the order to the shipping step with an
/// <see cref="ArrangeShipment"/> command on shipping-queue.
/// <para>
/// Every step is safe to repeat, because Service Bus is at-least-once. The charge is idempotent
/// (Idempotency-Key = OrderId, so a redelivery replays the original approval or decline instead
/// of charging twice), a same-status update is a no-op, and a 422 from the status update means a
/// later step already moved the order on, so the message is acknowledged without re-sending
/// anything. Sends go through the endpoint's in-memory outbox, so ArrangeShipment only leaves if
/// this method completes.
/// </para>
/// The payment token is sensitive: every log line uses <see cref="PaymentMethodTokenMasking"/>.
/// </summary>
public sealed class ChargePaymentConsumer(
    PaymentGatewayClient paymentGateway,
    OrdersApiClient ordersApi,
    ILogger<ChargePaymentConsumer> logger) : IConsumer<ChargePayment>
{
    public async Task Consume(ConsumeContext<ChargePayment> context)
    {
        var command = context.Message;
        var cancellationToken = context.CancellationToken;
        var maskedToken = PaymentMethodTokenMasking.Mask(command.PaymentMethodToken);

        using var scope = logger.BeginScope(new Dictionary<string, object?>
        {
            ["OrderId"] = command.OrderId,
            ["CorrelationId"] = context.CorrelationId,
        });

        var charge = await paymentGateway.ChargeAsync(
            new ChargeRequest(command.OrderId, command.Amount, command.PaymentMethodToken),
            idempotencyKey: command.OrderId.ToString(),
            cancellationToken);

        switch (charge.Status)
        {
            case ChargeStatus.Approved:
                if (!await UpdateStatusAsync(command.OrderId, OrdersApiClient.PaymentCharged, reason: null, cancellationToken))
                {
                    return;
                }

                var shippingQueue = await context.GetSendEndpoint(new Uri($"queue:{ArrangeShipment.QueueName}"));
                await shippingQueue.Send(
                    new ArrangeShipment(
                        ArrangeShipmentCommandId(command.OrderId),
                        command.OrderId,
                        command.RecipientName,
                        command.ShippingAddress),
                    send => send.CorrelationId = command.OrderId,
                    cancellationToken);

                logger.LogInformation(
                    "Charged {Amount} for order {OrderId} to card {MaskedCardToken} (charge {ChargeId}); sent ArrangeShipment to {Queue}.",
                    charge.Amount,
                    command.OrderId,
                    maskedToken,
                    charge.ChargeId,
                    ArrangeShipment.QueueName);
                break;

            case ChargeStatus.Declined:
                // TODO(Milestone 4): no compensation yet. The order fails here, but its stock
                // reservation stays held. The Milestone 4 saga releases it (POST
                // /v1/reservations/{id}/release) as the compensating step for a declined payment.
                if (await UpdateStatusAsync(command.OrderId, OrdersApiClient.Failed, charge.DeclineReason, cancellationToken))
                {
                    logger.LogWarning(
                        "Payment for order {OrderId} with card {MaskedCardToken} was declined ({DeclineReason}); the order is Failed and its stock reservation stays held until Milestone 4 compensation.",
                        command.OrderId,
                        maskedToken,
                        charge.DeclineReason);
                }

                break;

            default:
                throw new NonTransientDownstreamException(
                    $"FakePaymentGateway returned unexpected charge status {charge.Status} for a new charge.");
        }
    }

    /// <summary>
    /// Returns false when the order has already moved past this step (422): logged at
    /// Information as "already done" and acknowledged, not retried, nothing re-sent.
    /// </summary>
    private async Task<bool> UpdateStatusAsync(Guid orderId, string status, string? reason, CancellationToken cancellationToken)
    {
        var outcome = await ordersApi.UpdateStatusAsync(orderId, status, reason, cancellationToken);
        if (outcome == StatusUpdateOutcome.IllegalTransition)
        {
            logger.LogInformation(
                MessagingLogEvents.StepAlreadyDone,
                "Order {OrderId} has already moved past the payment step (setting {Status} was an illegal transition); treating this delivery as already done.",
                orderId,
                status);
            return false;
        }

        return true;
    }

    /// <summary>
    /// Deterministic per order (same approach as Workers.Inventory's ChargePayment CommandId), so
    /// a redelivery that re-sends ArrangeShipment (the order is still PaymentCharged, so the
    /// status update is a same-status no-op) sends the same CommandId, and the shipping step can
    /// recognize the duplicate.
    /// </summary>
    public static Guid ArrangeShipmentCommandId(Guid orderId) =>
        new(MD5.HashData(Encoding.UTF8.GetBytes($"{nameof(ArrangeShipment)}:{orderId:N}")));
}
