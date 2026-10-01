namespace Integration.EventBus.Commands;

/// <summary>
/// Tells the shipping worker to ship an order. Sent by Workers.Payment to the single named queue
/// "shipping-queue" once the payment is approved and the order is PaymentCharged. It's a command
/// to one processor, sent and never published (see <see cref="IIntegrationCommand"/>). The
/// sender sets MassTransit's CorrelationId to <see cref="OrderId"/>, and derives
/// <see cref="CommandId"/> deterministically from the OrderId (as with
/// <see cref="ChargePayment"/>), so a redelivery that re-sends it produces an identical copy.
/// Additive-only versioning, like events.
/// </summary>
/// <param name="RecipientName">Carried over from <see cref="ChargePayment"/>, because the
/// shipping step can't fetch it back from Orders.Api.</param>
/// <param name="ShippingAddress">Carried over from <see cref="ChargePayment"/>.</param>
public sealed record ArrangeShipment(
    Guid CommandId,
    Guid OrderId,
    string RecipientName,
    string ShippingAddress) : IIntegrationCommand
{
    public const string QueueName = "shipping-queue";
}
