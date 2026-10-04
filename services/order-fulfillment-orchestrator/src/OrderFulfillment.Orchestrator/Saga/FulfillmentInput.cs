using Integration.EventBus.Events;

namespace OrderFulfillment.Orchestrator.Saga;

/// <summary>
/// The saga's input, built from <see cref="OrderPlaced"/> by the starter. Everything the commands
/// need travels in it, because the orchestrator does no I/O of its own and the payment token can't
/// be fetched back from Orders.Api.
/// <para>
/// The token is therefore in the orchestration's input and in the ChargePayment activity's input,
/// both stored in the task hub's history (Azurite tables and blobs locally, the storage account in
/// Azure). The extension's traceInputsAndOutputs stays false, so it isn't logged; reading an
/// instance's history through the status endpoint needs the system key (docs/architecture.md
/// section 2c). The same exposure Orders.Api's MassTransit outbox rows have.
/// </para>
/// </summary>
public sealed record FulfillmentInput(
    Guid OrderId,
    string CustomerId,
    decimal TotalAmount,
    IReadOnlyList<FulfillmentLine> Lines,
    string? PaymentMethodToken,
    string? RecipientName,
    string? ShippingAddress,
    SagaTimeouts Timeouts)
{
    /// <summary>False only for an OrderPlaced produced before Milestone 3a added these fields.</summary>
    public bool HasPaymentAndShippingDetails =>
        !string.IsNullOrEmpty(PaymentMethodToken) && !string.IsNullOrEmpty(RecipientName) && !string.IsNullOrEmpty(ShippingAddress);

    public static FulfillmentInput From(OrderPlaced order, SagaTimeouts timeouts) => new(
        order.OrderId,
        order.CustomerId,
        order.TotalAmount,
        order.Items.Select(item => new FulfillmentLine(item.ProductId, item.Quantity)).ToList(),
        order.PaymentMethodToken,
        order.RecipientName,
        order.ShippingAddress,
        timeouts);

    // The compiler-generated record printer would include the full token.
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append($"OrderId = {OrderId}, CustomerId = {CustomerId}, TotalAmount = {TotalAmount}, Lines = {Lines.Count}, ");
        builder.Append($"PaymentMethodToken = {PaymentMethodTokenMasking.Mask(PaymentMethodToken)}, Timeouts = {Timeouts}");
        return true;
    }
}

public sealed record FulfillmentLine(Guid ProductId, int Quantity);

/// <summary>
/// How long the saga waits for each reply. Part of the input, not read from configuration inside
/// the orchestrator, so a replay always sees the values the instance started with (an
/// orchestrator must be deterministic). The starter fills them from <see cref="FulfillmentOptions"/>.
/// </summary>
/// <param name="Step">For ReserveInventory, ChargePayment and ArrangeShipment, unless overridden.</param>
/// <param name="Compensation">For ReleaseInventory, RefundPayment and CancelShipment.</param>
/// <param name="Inventory">Added in Milestone 4b: ReserveInventory's own timeout, if set.</param>
/// <param name="Payment">Added in Milestone 4b: ChargePayment's own timeout, if set.</param>
/// <param name="Shipment">Added in Milestone 4b: ArrangeShipment's own timeout, if set.</param>
/// <remarks>
/// A step's timeout is also its forward command's message time-to-live (Milestone 4b), so a
/// command the saga has stopped waiting for expires instead of being acted on. The per-step values
/// are nullable so the input of an instance started before they existed still deserializes.
/// </remarks>
public sealed record SagaTimeouts(
    TimeSpan Step,
    TimeSpan Compensation,
    TimeSpan? Inventory = null,
    TimeSpan? Payment = null,
    TimeSpan? Shipment = null)
{
    public TimeSpan ForInventory => Inventory ?? Step;

    public TimeSpan ForPayment => Payment ?? Step;

    public TimeSpan ForShipment => Shipment ?? Step;
}

/// <summary>What the orchestration returns (its output in the task hub).</summary>
/// <param name="Status">The order status the saga ended on: Completed, Compensated or Failed.</param>
public sealed record FulfillmentOutcome(string Status, string? Reason, string? TrackingNumber = null, bool CompensationFailed = false);
