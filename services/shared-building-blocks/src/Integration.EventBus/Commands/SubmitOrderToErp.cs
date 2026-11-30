namespace Integration.EventBus.Commands;

/// <summary>
/// Milestone 7b: record a completed order in the ERP. Sent by the Order Fulfillment saga to the
/// named queue "erp-queue" once it has set the order Completed, and never for a Failed or
/// Compensated order. Fire-and-forget: there is no reply, and the saga doesn't wait. Workers.Erp,
/// the anti-corruption layer, maps it to the legacy ERP's record (docs/adr/0030). The sender sets
/// CorrelationId = OrderId and <see cref="CommandId"/> = <see cref="CommandIds.For{TCommand}"/>, so
/// a re-sent copy is identical, and sends it without a per-message time-to-live: it must not
/// expire with a saga step's timeout. Additive-only versioning, like every command.
/// <para>
/// Our own clean shape, in our own terms; nothing of the ERP's naming or formats. Data-minimized
/// the way the Event Grid notification is: no payment token and no shipping address, because the
/// ERP's record has no use for either. The customer's name is the recipient name the order was
/// placed with, the only name an order carries.
/// </para>
/// </summary>
/// <param name="CustomerName">The order's recipient name. Personal data: <see cref="object.ToString"/>
/// leaves it out.</param>
/// <param name="TotalAmount">The order's total in the system's one currency (there is no currency
/// field anywhere in the order model; FakePaymentGateway charges in USD).</param>
/// <param name="OrderedAtUtc">When the order was placed (Orders.Api's CreatedAt).</param>
/// <param name="CompletedAtUtc">When the saga set the order Completed.</param>
public sealed record SubmitOrderToErp(
    Guid CommandId,
    Guid OrderId,
    string CustomerId,
    string CustomerName,
    decimal TotalAmount,
    DateTimeOffset OrderedAtUtc,
    DateTimeOffset CompletedAtUtc,
    IReadOnlyList<SubmitOrderToErpLine> Lines) : IIntegrationCommand
{
    public const string QueueName = "erp-queue";

    // The compiler-generated printer would include the customer's name.
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append($"CommandId = {CommandId}, OrderId = {OrderId}, CustomerId = {CustomerId}, ");
        builder.Append($"TotalAmount = {TotalAmount}, OrderedAtUtc = {OrderedAtUtc:O}, CompletedAtUtc = {CompletedAtUtc:O}, ");
        builder.Append($"Lines = {Lines.Count} line(s)");
        return true;
    }
}

/// <param name="UnitPrice">Null only for an order whose saga started before Milestone 7b, whose
/// input didn't carry unit prices yet.</param>
public sealed record SubmitOrderToErpLine(Guid ProductId, int Quantity, decimal? UnitPrice);
