using Integration.EventBus.Events;

namespace Integration.EventBus.Commands;

/// <summary>
/// Tells the payment worker to charge an order. Sent by the Order Fulfillment saga (Milestone 4;
/// by Workers.Inventory in Milestone 3) to the single named queue "payment-queue" once stock is
/// reserved -- a command to one processor, not a published event (see
/// <see cref="IIntegrationCommand"/>). The worker answers <see cref="Replies.PaymentCharged"/> or
/// <see cref="Replies.PaymentDeclined"/> on fulfillment-replies. The sender sets CorrelationId =
/// <see cref="OrderId"/> and <see cref="CommandId"/> = <see cref="CommandIds.For{TCommand}"/>.
/// <para>
/// Deliberately "fat": it carries the order data the charge needs rather than just the OrderId,
/// because the payment worker can't fetch the token back -- Orders.Api's
/// OrderResponse never exposes it. Additive-only versioning, like events.
/// </para>
/// </summary>
/// <param name="PaymentMethodToken">Optional since Milestone 4b (additive): the saga no longer sets
/// it, so the token stays out of its history, and Workers.Payment fetches it from Orders.Api just in
/// time. A command that still carries one (sent before 4b) is charged with it.
/// A payment-gateway reference, never raw card data, but still
/// sensitive: ToString() prints only the masked form (last 4), and so must any log line.</param>
/// <param name="RecipientName">Carried on for the shipping step in Milestone 3. Unused by the
/// payment worker since the saga sends ArrangeShipment itself; kept, since contracts only change
/// additively.</param>
/// <param name="ShippingAddress">As <paramref name="RecipientName"/>.</param>
public sealed record ChargePayment(
    Guid CommandId,
    Guid OrderId,
    decimal Amount,
    string? PaymentMethodToken,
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
