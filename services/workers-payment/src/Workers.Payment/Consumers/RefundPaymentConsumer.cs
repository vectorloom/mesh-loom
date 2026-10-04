using Integration.EventBus.Commands;
using Integration.EventBus.Replies;
using MassTransit;
using Workers.Payment.Clients;

namespace Workers.Payment.Consumers;

/// <summary>
/// The saga's payment compensation: refund whatever was charged for the order and answer
/// <see cref="PaymentRefunded"/> on fulfillment-replies.
/// <para>
/// Keyed by OrderId, in one call (POST /v1/charges/by-order/{orderId}/refund, Milestone 4b) with
/// Idempotency-Key "refund:&lt;OrderId&gt;". An order that was never charged gets a Voided tombstone,
/// so a ChargePayment that arrives later (stuck, redelivered or resubmitted from the DLQ) is
/// refused instead of charging a compensated order. Never re-POSTs a charge to discover one.
/// </para>
/// </summary>
public sealed class RefundPaymentConsumer(
    PaymentGatewayClient paymentGateway,
    ILogger<RefundPaymentConsumer> logger) : IConsumer<RefundPayment>
{
    public async Task Consume(ConsumeContext<RefundPayment> context)
    {
        var command = context.Message;

        using var scope = logger.BeginScope(new Dictionary<string, object?>
        {
            ["OrderId"] = command.OrderId,
            ["CorrelationId"] = context.CorrelationId,
        });

        var result = await paymentGateway.RefundByOrderAsync(command.OrderId, RefundIdempotencyKey(command.OrderId), context.CancellationToken);

        await context.SendFulfillmentReply(new PaymentRefunded(command.OrderId, command.CommandId, result.RefundedChargeIds));
        logger.LogInformation(
            "Order {OrderId}: {RefundedCount} charge(s) refunded{Voided}; replied PaymentRefunded.",
            command.OrderId,
            result.RefundedChargeIds.Count,
            result.Voided ? ", never charged, so the order was voided" : string.Empty);
    }

    /// <summary>Per order: every delivery of the command makes the same refund call.</summary>
    public static string RefundIdempotencyKey(Guid orderId) => $"refund:{orderId}";
}
