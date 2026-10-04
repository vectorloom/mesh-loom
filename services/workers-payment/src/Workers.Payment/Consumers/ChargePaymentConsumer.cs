using BuildingBlocks.Messaging.Workers;
using FakePaymentGateway.Contracts;
using Integration.EventBus.Commands;
using Integration.EventBus.Events;
using Integration.EventBus.Replies;
using MassTransit;
using Workers.Payment.Clients;

namespace Workers.Payment.Consumers;

/// <summary>
/// The saga's charge step (Milestone 4): charge the order through the payment gateway and answer
/// <see cref="PaymentCharged"/> or <see cref="PaymentDeclined"/> on fulfillment-replies. A pure
/// task executor: it no longer updates the order's status or sends ArrangeShipment (the saga owns
/// both since Milestone 4).
/// <para>
/// A decline is a business outcome, so it is a reply, not an exception; only technical failures
/// go through the retries, delayed redelivery and the dead-letter queue. The charge is idempotent
/// (Idempotency-Key = OrderId), so a redelivery replays the original approval or decline instead
/// of charging twice, and sends the same reply again. The reply goes through the endpoint's
/// in-memory outbox, so it only leaves if this method completes.
/// </para>
/// The payment token is sensitive: every log line uses <see cref="PaymentMethodTokenMasking"/>.
/// </summary>
public sealed class ChargePaymentConsumer(
    PaymentGatewayClient paymentGateway,
    ILogger<ChargePaymentConsumer> logger) : IConsumer<ChargePayment>
{
    public async Task Consume(ConsumeContext<ChargePayment> context)
    {
        var command = context.Message;
        var maskedToken = PaymentMethodTokenMasking.Mask(command.PaymentMethodToken);

        using var scope = logger.BeginScope(new Dictionary<string, object?>
        {
            ["OrderId"] = command.OrderId,
            ["CorrelationId"] = context.CorrelationId,
        });

        var charge = await paymentGateway.ChargeAsync(
            new ChargeRequest(command.OrderId, command.Amount, command.PaymentMethodToken),
            idempotencyKey: command.OrderId.ToString(),
            context.CancellationToken);

        switch (charge.Status)
        {
            case ChargeStatus.Approved:
                await context.SendFulfillmentReply(new PaymentCharged(command.OrderId, command.CommandId, charge.ChargeId));
                logger.LogInformation(
                    "Charged {Amount} for order {OrderId} to card {MaskedCardToken} (charge {ChargeId}); replied PaymentCharged.",
                    charge.Amount,
                    command.OrderId,
                    maskedToken,
                    charge.ChargeId);
                break;

            case ChargeStatus.Declined:
                var reason = charge.DeclineReason ?? "Declined by the payment gateway.";
                await context.SendFulfillmentReply(new PaymentDeclined(command.OrderId, command.CommandId, reason));
                logger.LogWarning(
                    "Payment for order {OrderId} with card {MaskedCardToken} was declined ({DeclineReason}); replied PaymentDeclined.",
                    command.OrderId,
                    maskedToken,
                    reason);
                break;

            case ChargeStatus.Voided or ChargeStatus.Refunded:
                // The order was already compensated: the gateway refused this (stale) charge with
                // the refund's tombstone, or replayed a charge that has since been refunded
                // (Milestone 4b). Nothing new is charged.
                await context.SendFulfillmentReply(new PaymentDeclined(command.OrderId, command.CommandId, FulfillmentReplies.AlreadyCompensated));
                logger.LogWarning(
                    "Charge for order {OrderId} with card {MaskedCardToken} refused: the order was already compensated ({ChargeStatus}); replied PaymentDeclined ({Reason}).",
                    command.OrderId,
                    maskedToken,
                    charge.Status,
                    FulfillmentReplies.AlreadyCompensated);
                break;

            default:
                throw new NonTransientDownstreamException(
                    $"FakePaymentGateway returned charge status {charge.Status} for a charge request.");
        }
    }
}
