namespace Integration.EventBus.Commands;

/// <summary>
/// Compensation: refund whatever was charged for an order. Keyed by OrderId alone; refunding an
/// order that was never charged (or was declined, or is already refunded) is a successful no-op.
/// Sent to "payment-queue"; the worker answers with <see cref="Replies.PaymentRefunded"/>.
/// </summary>
public sealed record RefundPayment(Guid CommandId, Guid OrderId) : IIntegrationCommand
{
    public const string QueueName = ChargePayment.QueueName;
}
