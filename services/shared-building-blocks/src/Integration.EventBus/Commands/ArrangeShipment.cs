namespace Integration.EventBus.Commands;

/// <summary>
/// Tells the shipping worker to ship an order. Sent by the Order Fulfillment saga (Milestone 4;
/// by Workers.Payment in Milestone 3) to the single named queue "shipping-queue" once the payment
/// is charged. It's a command to one processor, sent and never published (see
/// <see cref="IIntegrationCommand"/>). The worker answers <see cref="Replies.ShipmentArranged"/> or
/// <see cref="Replies.ShipmentFailed"/> on fulfillment-replies. The sender sets CorrelationId =
/// <see cref="OrderId"/> and <see cref="CommandId"/> = <see cref="CommandIds.For{TCommand}"/>, so a
/// re-sent copy is identical. Additive-only versioning, like events.
/// </summary>
/// <param name="RecipientName">From the order, because the shipping step can't fetch it back
/// from Orders.Api.</param>
/// <param name="ShippingAddress">From the order.</param>
public sealed record ArrangeShipment(
    Guid CommandId,
    Guid OrderId,
    string RecipientName,
    string ShippingAddress) : IIntegrationCommand
{
    public const string QueueName = "shipping-queue";
}
