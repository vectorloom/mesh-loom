using Integration.EventBus.Events;

namespace Integration.EventBus.Commands;

/// <summary>
/// Tells the payment worker (Milestone 3d) to charge an order. Sent by Workers.Inventory to the
/// single named queue "payment-queue" once stock is reserved and the order is InventoryReserved
/// -- a command to one processor, not a published event (see <see cref="IIntegrationCommand"/>).
/// The sender sets MassTransit's CorrelationId to <see cref="OrderId"/>.
/// <para>
/// Deliberately "fat": it carries the order data the rest of the chain needs rather than just
/// the OrderId, because the payment worker can't fetch the token back -- Orders.Api's
/// OrderResponse never exposes it. Additive-only versioning, like events.
/// </para>
/// </summary>
/// <param name="PaymentMethodToken">A payment-gateway reference, never raw card data, but still
/// sensitive: ToString() prints only the masked form (last 4), and so must any log line.</param>
/// <param name="RecipientName">Carried on for the shipping step after payment.</param>
/// <param name="ShippingAddress">Carried on for the shipping step after payment.</param>
public sealed record ChargePayment(
    Guid CommandId,
    Guid OrderId,
    decimal Amount,
    string PaymentMethodToken,
    string RecipientName,
    string ShippingAddress) : IIntegrationCommand
{
    public const string QueueName = "payment-queue";

    // The compiler-generated record printer would include the full token.
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append($"CommandId = {CommandId}, OrderId = {OrderId}, Amount = {Amount}, ");
        builder.Append($"PaymentMethodToken = {PaymentMethodTokenMasking.Mask(PaymentMethodToken)}, ");
        builder.Append($"RecipientName = {RecipientName}, ShippingAddress = {ShippingAddress}");
        return true;
    }
}
