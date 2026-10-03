using FakePaymentGateway.Contracts;
using Integration.EventBus.Commands;
using Integration.EventBus.Replies;
using MassTransit;
using Workers.Payment.Clients;

namespace Workers.Payment.Consumers;

/// <summary>
/// The saga's payment compensation (Milestone 4): refund whatever was charged for the order and
/// answer <see cref="PaymentRefunded"/> on fulfillment-replies.
/// <para>
/// Keyed by OrderId: the charges are found with GET /v1/charges?orderId=, never by re-POSTing a
/// charge (that would charge an order that was never charged). Each approved charge is refunded
/// with Idempotency-Key "refund:&lt;ChargeId&gt;", so a redelivery replays the same refund; charges
/// already refunded are counted as done, and declined ones had nothing to refund. An order that
/// was never charged is a successful no-op reply with no charge ids.
/// </para>
/// </summary>
public sealed class RefundPaymentConsumer(
    PaymentGatewayClient paymentGateway,
    ILogger<RefundPaymentConsumer> logger) : IConsumer<RefundPayment>
{
    public async Task Consume(ConsumeContext<RefundPayment> context)
    {
        var command = context.Message;
        var cancellationToken = context.CancellationToken;

        using var scope = logger.BeginScope(new Dictionary<string, object?>
        {
            ["OrderId"] = command.OrderId,
            ["CorrelationId"] = context.CorrelationId,
        });

        var refunded = new List<Guid>();
        foreach (var charge in await paymentGateway.ListChargesAsync(command.OrderId, cancellationToken))
        {
            switch (charge.Status)
            {
                case ChargeStatus.Approved:
                    var refund = await paymentGateway.RefundAsync(charge.ChargeId, RefundIdempotencyKey(charge.ChargeId), cancellationToken);
                    logger.LogInformation(
                        "Refunded {Amount} of charge {ChargeId} for order {OrderId} (refund {RefundId}).",
                        refund.Amount,
                        charge.ChargeId,
                        command.OrderId,
                        refund.RefundId);
                    refunded.Add(charge.ChargeId);
                    break;

                case ChargeStatus.Refunded:
                    refunded.Add(charge.ChargeId);
                    break;
            }
        }

        await context.SendFulfillmentReply(new PaymentRefunded(command.OrderId, command.CommandId, refunded));
        logger.LogInformation(
            "Order {OrderId}: {RefundedCount} charge(s) refunded; replied PaymentRefunded.",
            command.OrderId,
            refunded.Count);
    }

    /// <summary>Per charge, so the same charge is never refunded twice, however often the command
    /// is delivered.</summary>
    public static string RefundIdempotencyKey(Guid chargeId) => $"refund:{chargeId}";
}
